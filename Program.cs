using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace TrackMatch;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var test = false;
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(local)) throw new IOException("Папка локальных данных Windows недоступна.");
            Installation.Startup(args);
            Edition.Load(Environment.ProcessPath!);
            string folder=Path.Combine(local,Edition.Folder);
            SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
            Installation? pending;
            using(var form = new MainWindow(folder,test))
            {
                Application.Run(form);
                pending=form.PendingInstall;
                if(pending==null)return form.ExitStatus;
            }
            using(pending)return pending.Relaunch();
        }
        catch (Exception ex)
        {
            if (!test && Installation.Notice=="") MessageBox.Show("Не получилось запустить TrackMatch.\n"+ex.Message,"TrackMatch",MessageBoxButtons.OK,MessageBoxIcon.Error);
            return 1;
        }
    }
}

sealed class MainWindow : Form
{
    public int ExitStatus { get; private set; }
    internal Installation? PendingInstall {get;private set;}
    const string Origin = "https://app.trackmatch.invalid/";
    readonly WebView2 view = new() { Dock=DockStyle.Fill, AllowExternalDrop=true, DefaultBackgroundColor=Color.FromArgb(15,15,20) };
    readonly Store db;
    readonly UpdateChecker updates;
    CancellationTokenSource? autoCheck;
    readonly string root;
    readonly bool test;
    readonly CancellationTokenSource lifetime = new();
    CancellationTokenSource? preview;
    CancellationTokenSource? operation;
    CancellationTokenSource? artistLookup;
    bool installing,closeAfterCancel;
    bool demo = false;
    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    static Stream Resource(string name) => Assembly.GetExecutingAssembly().GetManifestResourceStream("ui/"+name) ?? throw new FileNotFoundException(name);

    public MainWindow(string folder, bool testing) : this(folder,testing,null) { }
    public MainWindow(string folder, bool testing, HttpClient? updateClient)
    {
        root = folder;
        test = testing;
        db = new Store(folder);
        updates = new UpdateChecker(db,updateClient);
        demo = Edition.Personal && db.IsEmpty();
        Text = Edition.Name;
        BackColor = view.DefaultBackgroundColor;
        Icon = new Icon(Resource("app.ico"));
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(850,580);
        var area = Screen.PrimaryScreen!.WorkingArea;
        Size = new Size(Math.Min(area.Width-30,1400),Math.Min(area.Height-36,925));
        if (area.Width<1380 || area.Height<870) WindowState = FormWindowState.Maximized;
        Controls.Add(view);
        if (test)
        {
            ShowInTaskbar=false;
            StartPosition=FormStartPosition.Manual;
            Location=new Point(-6000,20);
        }
        Shown += async (_,_) => await Start();
        FormClosing += (_,e)=>{
            // Let the downloader close its files and remove its working
            // directory before shutting down the UI thread.
            if(installing && e.CloseReason==CloseReason.UserClosing)
            {
                e.Cancel=closeAfterCancel=true;
                operation?.Cancel();
                return;
            }
            lifetime.Cancel();
        };
    }
    async Task Start()
    {
        try
        {
            var enable=1;
            DwmSetWindowAttribute(Handle,20,ref enable,sizeof(int));
            var webFolder=Path.Combine(root,"WebView");
            var env = await CoreWebView2Environment.CreateAsync(null,webFolder);
            if(!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(env.UserDataFolder)),webFolder,StringComparison.OrdinalIgnoreCase))
                throw new IOException("WebView2 использует другую папку данных. Проверь настройку WEBVIEW2_USER_DATA_FOLDER.");
            await view.EnsureCoreWebView2Async(env);
            var web=view.CoreWebView2;
            web.Settings.AreDefaultContextMenusEnabled=false;
            web.Settings.AreDevToolsEnabled=false;
            web.Settings.IsStatusBarEnabled=false;
            web.Settings.IsZoomControlEnabled=false;
            web.Settings.AreBrowserAcceleratorKeysEnabled=false;
            web.Settings.IsSwipeNavigationEnabled=false;
            web.Settings.IsPasswordAutosaveEnabled=false;
            web.Settings.IsGeneralAutofillEnabled=false;
            web.NavigationStarting+=(_,e)=>e.Cancel=e.Uri!=Origin;
            web.NewWindowRequested+=(_,e)=>e.Handled=true;
            web.PermissionRequested+=(_,e)=>e.State=CoreWebView2PermissionState.Deny;
            web.AddWebResourceRequestedFilter(Origin+"*",CoreWebView2WebResourceContext.All,CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested+=(_,e)=>
            {
                if(!e.Request.Uri.StartsWith(Origin,StringComparison.Ordinal))return;
                var file=new Uri(e.Request.Uri).AbsolutePath.TrimStart('/');
                if (file=="") file="index.html";
                var type=Path.GetExtension(file) switch { ".js"=>"text/javascript", ".html"=>"text/html", ".css"=>"text/css", ".ttf"=>"font/ttf",
                    ".ico"=>"image/x-icon", ".webp"=>"image/webp", ".json"=>"application/json", _=>"text/plain" };
                try { e.Response=env.CreateWebResourceResponse(Resource(file),200,"OK",$"Content-Type: {type}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\n"); }
                catch(FileNotFoundException) { e.Response=env.CreateWebResourceResponse(null,404,"Not Found",""); }
            };
            web.WebMessageReceived+=Message;
            web.Navigate(Origin);
        }
        catch(Exception ex)
        {
            ExitStatus=1;
            if(Installation.Notice=="")MessageBox.Show(this,ex is WebView2RuntimeNotFoundException ? "Установи Microsoft Edge WebView2 Runtime с сайта Microsoft и запусти TrackMatch снова." : ex.Message,"TrackMatch");
            Close();
        }
    }
    object State()
    {
        var songs = db.Library(demo);
        var current = db.GetRun(demo);
        if (current==null && demo)current=Edition.DemoRun();
        return new { demo, songs, current=PublicResult(current), votes=db.Votes(demo), history=db.History(demo), settings=db.Settings(demo),
            presets=db.Presets(demo), blockedArtists=db.Blocklist(demo), voiceHints=db.VoiceHints(demo),
            spotifyClientId=db.SpotifyClientId,spotifyRedirect=SpotifyPlaylist.Redirect,
            profile=Edition.Folder, appName=Edition.Name, version=UpdateChecker.Installed.ToString(),
            autoUpdates=!test && db.AutoUpdates, autoInstall=!test && db.AutoInstall,
            updateNotice=Installation.Notice,artistLimit=ArtistSearch.Limit };
    }
    static Result? PublicResult(Result? result)=>result==null?null:result with {Alternates=[]};
    void Send(object message)
    {
        if (lifetime.IsCancellationRequested || IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(()=>Send(message)); return; }
        view.CoreWebView2.PostWebMessageAsJson(message.AsJson());
    }
    void Status(string text)=>Send(new{status=text});
    static void Open(string url)
    {
        Process.Start(new ProcessStartInfo(url){UseShellExecute=true});
    }
    LinkSelection ReadClipboard()
    {
        try
        {
            var text=Clipboard.GetText(TextDataFormat.UnicodeText);
            try {return SpotifyLinks.Parse(text);}
            catch (UserMessage) when (Clipboard.ContainsText(TextDataFormat.Html))
            {
                // Some source applications put visible labels in text/plain and the URLs in CF_HTML.
                // Only extract track references. Never render clipboard HTML in the webview.
                return SpotifyLinks.Parse(Clipboard.GetText(TextDataFormat.Html));
            }
        }
        catch (ExternalException) { throw new UserMessage("Буфер обмена занят. Повтори вставку с помощью Ctrl+V."); }
    }
    async void Message(object? sender,CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source!=Origin) return;
        int id=0;
        try
        {
            var req=e.WebMessageAsJson.Decode<JsonElement>();
            id=req.Get("id").GetInt32();
            var action=req.Text("action");
            var data=req.Get("data");
            if (action=="cancel") { operation?.Cancel(); Send(new{id,ok=true}); return; }
            bool exclusive=action is "import" or "drop" or "paste" or "importLinks" or "find" or "clear" or "replace" or "restore" or "createPlaylist" or "installUpdate";
            if (exclusive && operation!=null) throw new UserMessage("Дождись завершения текущей операции.");
            if (exclusive) operation=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            if(action=="installUpdate")installing=true;
            try
            {
                var dropped=action=="drop" ? e.AdditionalObjects.OfType<CoreWebView2File>().Select(f=>f.Path).ToArray() : [];
                var reply=await Dispatch(action,data,dropped,exclusive?operation!.Token:lifetime.Token);
                Send(new{id,ok=true,reply});
            }
            finally
            {
                if (exclusive) {operation!.Dispose(); operation=null;}
                if(action=="installUpdate")
                {
                    installing=false;
                    if((PendingInstall!=null || closeAfterCancel) && !IsDisposed)BeginInvoke(Close);
                }
            }
        }
        catch (OperationCanceledException) { Send(new{id,ok=false,error="Отменено"}); }
        catch (Exception ex)
        {
            string error = ex switch {
                UserMessage => ex.Message, InvalidDataException => "Не удалось прочитать архив. Проверь ZIP-файл.",
                JsonException => "Проверь формат данных JSON.", IOException or UnauthorizedAccessException => "Не удалось открыть файл. Проверь доступ к нему.",
                _=>"Не удалось выполнить действие: "+ex.Message };
            Send(new{id,ok=false,error});
        }
    }
    async Task<object?> Dispatch(string action,JsonElement data,string[] dropped,CancellationToken ct)
    {
        switch(action)
        {
            case "state": return await Task.Run(State,ct);
            case "updateReady": Installation.Ready();return null;
            case "setAutoInstall":
                db.AutoInstall=data.Get("enabled").GetBoolean();
                return db.AutoInstall;
            case "installUpdate":
                if(test || PendingInstall!=null)throw new UserMessage("Установка сейчас недоступна.");
                PendingInstall=await Installation.Install(updates,db,data.Text("version"),data.Get("automatic").GetBoolean(),Status,ct);
                return true;
            case "setAutoUpdates":
                db.AutoUpdates=data.Get("enabled").GetBoolean();
                if(!db.AutoUpdates)autoCheck?.Cancel();
                return db.AutoUpdates;
            case "checkUpdates":
            {
                if(data.Get("manual").GetBoolean())return await updates.Check(true,ct);
                if(test || autoCheck!=null)return null;
                using var request=CancellationTokenSource.CreateLinkedTokenSource(ct);
                autoCheck=request;
                try { return await updates.Check(false,request.Token); }
                finally { autoCheck=null; }
            }
            case "openRelease": Open(UpdateChecker.ReleasePage);return null;
            case "searchArtists":
            {
                artistLookup?.Cancel();
                using var request=CancellationTokenSource.CreateLinkedTokenSource(ct);
                artistLookup=request;
                try { return await new Catalog(db).SearchArtists(data.Text("query"),request.Token); }
                finally { if(artistLookup==request)artistLookup=null; }
            }
            case "exportify": Open("https://exportify.net/"); return null;
            case "inspectLinks":
            {
                // No background reading of the clipboard. Only a deliberate button press or paste gesture.
                return data.Text("clipboard")=="True" ? ReadClipboard() : SpotifyLinks.Parse(data.Text("text"));
            }
            case "importLinks":
            {
                string label=data.Text("label");
                var ids=data.Get("ids").Deserialize<string[]>(Format.Json)??[];
                var links=await Task.Run(()=>new SpotifyLinks(db).Resolve(ids,Status,ct),ct);
                var report=await Task.Run(()=>db.Import(i=>i.Copied(links.Tracks,label),ct),ct);
                demo=false;
                return new{report,state=await Task.Run(State),links.Missing,links.Interrupted};
            }
            case "drop": case "import": case "paste":
            {
                string[] files=dropped;
                if (action=="drop" && (files.Length==0 || files.Any(p=>!File.Exists(p) ||
                    Path.GetExtension(p).ToLowerInvariant() is not (".zip" or ".json" or ".csv" or ".txt" or ".tsv"))))
                    throw new UserMessage("Перетащи один или несколько файлов CSV, ZIP, JSON, TXT или TSV.");
                if (action=="import")
                {
                    using var dialog = new OpenFileDialog { Multiselect=true,Title="Выбери архив Spotify, JSON, CSV или TXT",
                        ClientGuid=new Guid("9ff05334-3c1f-491a-ab7f-14182e60d08f"),AddToRecent=false,
                        Filter="Файлы музыки|*.zip;*.json;*.csv;*.txt;*.tsv|Архив Spotify|*.zip|Отдельные файлы|*.json;*.csv;*.tsv;*.txt" };
                    if (dialog.ShowDialog(this)!=DialogResult.OK) return null;
                    files=dialog.FileNames;
                }
                var report=await Task.Run(()=>db.Import(input=>{
                    if (action!="paste") input.Files(files,Status);
                    else input.Text(data.Text("text"),data.Text("label"));
                },ct),ct);
                demo=false;
                return new{report,state=await Task.Run(State)};
            }
            case "find":
            {
                var options=data.Deserialize<Options>(Format.Json) ?? new();
                var result=await Task.Run(()=>new Engine(db).Find(demo,options,Status,ct),ct);
                ct.ThrowIfCancellationRequested();
                db.Save(demo,result,options);
                return new{result=PublicResult(result),history=db.History(demo)};
            }
            case "run": return PublicResult(db.GetRun(demo,data.Get("run").GetInt64()));
            case "replace":
                return PublicResult(await Task.Run(()=>new Engine(db).Replace(demo,data.Get("run").GetInt64(),data.Text("key"),Status,ct),ct));
            case "restore":
                return PublicResult(await Task.Run(()=>new Engine(db).Restore(demo,data.Get("run").GetInt64(),data.Text("key"),data.Text("previous"),ct),ct));
            case "preset":
                return db.Preset(demo,data.Text("name"),data.Get("options").ValueKind==JsonValueKind.Object?
                    data.Get("options").Deserialize<Options>(Format.Json):null);
            case "blockArtist":return db.Block(demo,data.Text("artist"),data.Get("block").GetBoolean());
            case "setVoice":return db.SetVoice(demo,data.Text("artist"),data.Text("voice"));
            case "vote":
                db.Rate(demo,data.Get("track").Deserialize<Recommendation>(Format.Json)!,data.Get("value").GetInt32(),
                    data.Get("reasons").Items().Select(x=>x.ToString()).ToArray());
                return db.Votes(demo);
            case "spotifyDashboard":Open("https://developer.spotify.com/dashboard");return null;
            case "forgetSpotify":db.SpotifyClientId="";return null;
            case "openPlaylist":
            {
                var id=Format.SpotifyId(data.Text("id"));
                if(id=="")throw new UserMessage("Неверный ID плейлиста.");
                Open("https://open.spotify.com/playlist/"+id);return null;
            }
            case "createPlaylist":
            {
                var clientId=data.Text("clientId");
                var ids=data.Get("ids").Deserialize<string[]>(Format.Json)??[];
                var result=await new SpotifyPlaylist().Create(clientId,data.Text("name"),ids,Status,Open,ct);
                db.SpotifyClientId=clientId;
                return result;
            }
            case "preview":
            {
                preview?.Cancel();
                using var request=CancellationTokenSource.CreateLinkedTokenSource(ct);
                preview=request;
                try { return await new Catalog(db).Preview(data.Get("track").Deserialize<Track>(Format.Json)!,request.Token,data.Text("refresh")=="True",data.Text("skip")); }
                finally { if (preview==request) preview=null; }
            }
            case "cancelPreview": preview?.Cancel(); return null;
            case "spotify":
            {
                string spotify=Format.SpotifyId(data.Text("spotify"));
                string query=Uri.EscapeDataString(data.Text("artist")+" "+data.Text("title"));
                Open("https://open.spotify.com/"+(spotify!="" ? "track/"+spotify : "search/"+query));
                return null;
            }
            case "privacy": Open("https://www.spotify.com/account/privacy/"); return null;
            case "mediaSource":
                if (Uri.TryCreate(data.Text("url"),UriKind.Absolute,out var url) && url.Scheme=="https" && url.Host is ("www.deezer.com" or "music.apple.com" or "itunes.apple.com")) Open(url.AbsoluteUri);
                return null;
            case "export":
            {
                using var dialog=new SaveFileDialog{Title="Экспорт списка",FileName="TrackMatch.csv",Filter="Таблица CSV|*.csv"};
                dialog.ClientGuid=new Guid("8a7cf349-510c-4f47-899b-0b2d8e827149");
                dialog.AddToRecent=false;
                if(dialog.ShowDialog(this)!=DialogResult.OK) return false;
                static string Cell(string s) => "\"" + (s.Length>0 && "=+-@\t\r".Contains(s[0])?"'":"")+s.Replace("\"","\"\"")+"\"";
                using var output = new StreamWriter(dialog.FileName,false,new UTF8Encoding(true));
                output.WriteLine("Artist;Track Name;Album;Match;Spotify URL");
                foreach (var t in data.Items())
                {
                    var song=t.Deserialize<Recommendation>(Format.Json)!;
                    string address=Format.SpotifyId(song.Spotify)!="" ? "https://open.spotify.com/track/"+song.Spotify : "https://open.spotify.com/search/"+Uri.EscapeDataString(song.Artist+" "+song.Title);
                    output.WriteLine($"{Cell(song.Artist)};{Cell(song.Title)};{Cell(song.Album)};{song.Score};{Cell(address)}");
                }
                return true;
            }
            case "clear":
                autoCheck?.Cancel();
                preview?.Cancel();
                artistLookup?.Cancel();
                await Task.Run(db.Clear,ct);
                await view.CoreWebView2.Profile.ClearBrowsingDataAsync();
                demo=Edition.Personal;
                return State();
            default: throw new UserMessage("Неизвестная команда.");
        }
    }

}
