using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace TrackMatch;

// Public packages contain only the Community build. A personal installation
// keeps its edition and its original offline example locally, bound to the
// Windows user and the absolute installation path. No profile path is supplied
// by a release, a command-line argument or the WebView.
internal static class Edition
{
    sealed record Example(List<Song> Songs,Result Run);
    static Example? example;
    public static bool Personal=>example!=null;
    public static string Name=>Personal?"TrackMatch":"TrackMatch Community";
    public static string Folder=>Personal?"TrackMatch":"TrackMatch-Community";
    static byte[] Binding(string exe)=>Encoding.UTF8.GetBytes("TrackMatch/edition/v1:"+Path.GetFullPath(exe).ToUpperInvariant());
    public static void Load(string exe)
    {
        string path=exe+".personal";
        if(!File.Exists(path))return;
        try
        {
            var bytes=ProtectedData.Unprotect(File.ReadAllBytes(path),Binding(exe),DataProtectionScope.CurrentUser);
            example=Encoding.UTF8.GetString(bytes).Decode<Example>()??throw new InvalidDataException();
            Store.LocalDemo=()=>example.Songs.AsJson().Decode<List<Song>>();
        }
        catch(Exception ex) when(ex is CryptographicException or IOException or System.Text.Json.JsonException or UnauthorizedAccessException)
        {
            throw new UserMessage("Не удалось открыть данные личной сборки. Запусти её из прежней папки под той же учётной записью Windows.");
        }
    }
    public static Result DemoRun()
    {
        return example!.Run.AsJson().Decode<Result>();
    }
    public static void Preserve(string exe,string work)
    {
    }
}

// No external scripts, shell, service or elevated permissions. ReplaceFile
// switches the image on the same volume; Windows keeps the old process alive
// while it waits for the new UI to acknowledge a successful launch.
internal sealed class Installation : IDisposable
{
    static string EventName(Guid id)=>@"Local\TrackMatch-ready-"+id.ToString("N");
    static EventWaitHandle? startup;
    public static string Notice { get; private set; }="";
    public static void Startup(string[] args)
    {
        if(args is ["--trackmatch-updated",var text] && Guid.TryParseExact(text,"N",out var id) &&
            EventWaitHandle.TryOpenExisting(EventName(id),out startup))
            Notice=$"TrackMatch обновлён до версии {UpdateChecker.Installed}.";
        else if(args is ["--trackmatch-restored"])
            Notice=$"Обновление не запустилось. Восстановлена версия {UpdateChecker.Installed}. Автоустановка отключена.";
    }
    public static void Ready()
    {
        startup?.Set();
        startup?.Dispose();
        startup=null;
        Notice="";
    }

    readonly string exe,work,backup;
    readonly FileStream gate;
    readonly Guid token=Guid.NewGuid();
    readonly EventWaitHandle ready;
    readonly Store store;
    Installation(string path,Store db)
    {
        store=db;
        exe=path;
        work=Path.Combine(Path.GetDirectoryName(exe)!,".trackmatch-"+token.ToString("N"));
        backup=exe+".previous";
        gate=new FileStream(exe+".update.lock",FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
        try { ready=new EventWaitHandle(false,EventResetMode.ManualReset,EventName(token)); }
        catch { gate.Dispose();throw; }
    }
    static bool IsApp(string path)
    {
        var info=FileVersionInfo.GetVersionInfo(path);
        return info.ProductName is "TrackMatch" or "TrackMatch Community" && Version.TryParse(info.ProductVersion,out _);
    }
    static void CheckRunning(string exe)
    {
        foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
            using(p)
            {
                if(p.Id==Environment.ProcessId)continue;
                try
                {
                    if(string.Equals(p.MainModule?.FileName,exe,StringComparison.OrdinalIgnoreCase))
                        throw new UserMessage("Закрой другие окна TrackMatch и повтори установку.");
                }
                catch(Exception ex) when(ex is InvalidOperationException or Win32Exception){ }
            }
    }
    public static async Task<Installation> Install(UpdateChecker updates,Store db,string version,bool automatic,
        Action<string> status,CancellationToken ct)
    {
        var package=await updates.Authorize(version,automatic,ct);
        string? exe=Environment.ProcessPath;
        // A development apphost has a separate assembly on disk. Only
        // published single-file builds can replace themselves.
#pragma warning disable IL3000
        if(exe==null || typeof(Installation).Assembly.Location.Length!=0 || !IsApp(exe) ||
            FileVersionInfo.GetVersionInfo(exe).ProductVersion!=UpdateChecker.Installed.ToString())
            throw new UserMessage("Обновление доступно в установленной версии TrackMatch.exe.");
#pragma warning restore IL3000
        Installation? install=null;
        try
        {
            CheckRunning(exe);
            install=new Installation(exe,db);
            Directory.CreateDirectory(install.work);
            var next=await UpdateDownload.Prepare(package.Version,package.Size,package.Digest,install.work,status,ct);
            ct.ThrowIfCancellationRequested();
            if(automatic && !db.AutoInstall)throw new UserMessage("Автоустановка отключена.");
            CheckRunning(exe);
            if(File.Exists(install.backup) && !IsApp(install.backup))
                throw new UserMessage("Файл резервной копии занят. Проверь папку TrackMatch.");
            status("Сохраняю предыдущую версию и перезапускаю TrackMatch…");
            Edition.Preserve(exe,install.work);
            ct.ThrowIfCancellationRequested();
            try { File.Replace(next,exe,install.backup); }
            catch(IOException) when(!File.Exists(exe) && File.Exists(install.backup))
            {
                // ReplaceFile can report a partial failure after moving the
                // running image to the backup name. Restore its original path.
                File.Copy(install.backup,exe);
                throw;
            }
            return install;
        }
        catch(Exception ex)
        {
            install?.Dispose();
            if(ex is UnauthorizedAccessException or IOException or Win32Exception)
                throw new UserMessage("Не удалось заменить TrackMatch.exe. Проверь свободное место, доступ к папке и закрой другие окна TrackMatch.");
            throw;
        }
    }

    Process Launch(params string[] args)
    {
        var info=new ProcessStartInfo(exe){UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(exe)!};
        foreach(string arg in args)info.ArgumentList.Add(arg);
        return Process.Start(info)??throw new IOException("Не удалось перезапустить TrackMatch.");
    }
    sealed class ExitHandle : WaitHandle
    {
        public ExitHandle(Process process)=>SafeWaitHandle=new(process.Handle,ownsHandle:false);
    }
    public int Relaunch()
    {
        try
        {
            using var child=Launch("--trackmatch-updated",token.ToString("N"));
            using var exited=new ExitHandle(child);
            int outcome=WaitHandle.WaitAny([ready,exited],TimeSpan.FromSeconds(60));
            if(outcome==0)return 0;
            if(!child.HasExited)
            {
                // Only the newly launched instance is eligible for rollback.
                child.CloseMainWindow();
                if(!child.WaitForExit(5000))
                    throw new UserMessage("Новое окно не ответило. Закрой его. Прежняя версия сохранена в "+backup);
            }
        }
        catch(Exception ex) when(ex is Win32Exception or IOException or InvalidOperationException){ }
        // The running process still maps the backup. Restore through a copy
        // instead of asking Windows to replace it while it is in use.
        string restore=Path.Combine(work,"restore.exe");
        File.Copy(backup,restore);
        File.Replace(restore,exe,null);
        store.AutoInstall=false;
        using var old=Launch("--trackmatch-restored");
        return 1;
    }
    public void Dispose()
    {
        gate.Dispose();
        ready.Dispose();
        try { if(Directory.Exists(work))Directory.Delete(work,true); }
        catch(Exception ex) when(ex is UnauthorizedAccessException or IOException){ }
    }
}
