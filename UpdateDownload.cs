using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;

namespace TrackMatch;

internal static class UpdateDownload
{
    const long MaxZip = 128L*1024*1024;
    const long MaxUnpacked = 256L*1024*1024;
    const int MaxRedirects = 3;
    const string SizeError = "Размер файла обновления не совпадает с ожидаемым.";
    const string AddressError = "GitHub вернул недопустимый адрес для скачивания обновления.";
    static readonly HttpClient Shared = new(new HttpClientHandler {
        AllowAutoRedirect=false, UseCookies=false, UseDefaultCredentials=false
    }) { Timeout=TimeSpan.FromSeconds(30) };

    // Keep in sync with tools/publish-community.ps1. Never use these names as extraction paths.
    static readonly string[] Files = [
        "TrackMatch.exe", "README.txt", "licenses/Apache-2.0.txt", "licenses/Data.Sqlite.txt",
        "licenses/Desktop.txt", "licenses/DotNet-ThirdParty.txt", "licenses/DotNet.txt",
        "licenses/WebView2-Notice.txt", "licenses/WebView2.txt", "licenses/OFL.txt"
    ];

    public static async Task<string> Prepare(string version,long size,string sha256,string workDirectory,
        Action<string> status,CancellationToken ct,HttpClient? client=null)
    {
        ct.ThrowIfCancellationRequested();
        if(!Version.TryParse(version,out var v) || v.Build<0 || v.Revision>=0 || v.ToString()!=version ||
           size is <=0 or >MaxZip || sha256 is not {Length:64} || !sha256.All(char.IsAsciiHexDigit))
            throw new UserMessage("Неверные данные о версии, размере или контрольной сумме обновления.");
        // Inject only an anonymous test transport; HttpClient would forward default headers to the CDN.
        if(client!=null && client.DefaultRequestHeaders.Any())
            throw new UserMessage("Для скачивания обновления нужен отдельный клиент без дополнительных заголовков.");

        var package=$"TrackMatch-{version}-Windows-x64";
        var url=new Uri($"https://github.com/lReykani/TrackMatch/releases/download/v{version}/{package}.zip");
        var dir=new DirectoryInfo(workDirectory);
        var exe=Path.Combine(dir.FullName,"TrackMatch.exe");
        bool removeExe=false;
        try
        {
            if(!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || dir.EnumerateFileSystemInfos().Any())
                throw new UserMessage("Для обновления нужна отдельная пустая папка.");

            // Keep the verified ZIP on the same exclusive handle until extraction finishes.
            await using(var file=new FileStream(Path.Combine(dir.FullName,"TrackMatch.zip"),FileMode.CreateNew,
                FileAccess.ReadWrite,FileShare.None,4096,FileOptions.Asynchronous|FileOptions.DeleteOnClose))
            {
                await Download(client??Shared,url,file,size,Convert.FromHexString(sha256),status,ct)
                    .ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                file.Position=0;
                using var archive=new ZipArchive(file,ZipArchiveMode.Read,leaveOpen:true);
                var entry=Executable(archive,package);
                using var input=entry.Open();
                await using var output=new FileStream(exe,FileMode.CreateNew,FileAccess.Write,FileShare.None,4096,true);
                removeExe=true;
                await CopyExact(input,output,entry.Length,ct).ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            var product=FileVersionInfo.GetVersionInfo(exe);
            if(product.ProductName!="TrackMatch Community" || product.ProductVersion!=version)
                throw new UserMessage("Файл обновления не соответствует ожидаемой версии TrackMatch Community.");
            ct.ThrowIfCancellationRequested();
            removeExe=false;
            return exe;
        }
        catch(Exception ex) when(ex is OperationCanceledException or TimeoutException)
        {
            ct.ThrowIfCancellationRequested();
            throw new UserMessage("Время скачивания обновления истекло. Попробуй ещё раз.");
        }
        catch(InvalidDataException)
        {
            throw new UserMessage("Архив обновления повреждён или имеет неожиданный состав.");
        }
        catch(Exception ex) when(ex is HttpRequestException or IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception or UriFormatException)
        {
            ct.ThrowIfCancellationRequested();
            throw new UserMessage("Не удалось скачать или сохранить обновление. Проверь подключение и доступ к папке.");
        }
        finally
        {
            if(removeExe)
            {
                try { File.Delete(exe); }
                catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    static async Task Download(HttpClient client,Uri url,Stream file,long size,byte[] expectedHash,
        Action<string> status,CancellationToken cancel)
    {
        // ResponseHeadersRead limits HttpClient.Timeout to the headers. Bound the body and redirects too.
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct=deadline.Token;
        status("Скачиваю обновление: 0%");
        for(int redirects=0;;redirects++)
        {
            ct.ThrowIfCancellationRequested();
            if(redirects>MaxRedirects || !url.IsAbsoluteUri || url.Scheme!=Uri.UriSchemeHttps ||
               !url.IsDefaultPort || url.UserInfo!="" || url.Fragment!="" ||
               url.Host is not ("github.com" or "release-assets.githubusercontent.com"))
                throw new UserMessage(AddressError);

            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.UserAgent.ParseAdd("TrackMatch");
            using var response=await client.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if(response.RequestMessage?.RequestUri is { } actual &&
                (!actual.IsAbsoluteUri || actual.AbsoluteUri!=url.AbsoluteUri))
                throw new UserMessage(AddressError);
            if(response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                url=response.Headers.Location ?? throw new UserMessage(AddressError);
                continue;
            }
            if(response.StatusCode!=HttpStatusCode.OK)
                throw new UserMessage("Не удалось скачать обновление с GitHub. Попробуй позже.");

            var headers=response.Content.Headers;
            var length=headers.ContentLength;
            if((length.HasValue && length!=size) ||
               (headers.NonValidated.TryGetValues("Content-Length",out var values) && (length==null || values.Count!=1)))
                throw new UserMessage(SizeError);
            using var input=await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await CopyExact(input,file,size,ct,hash,status).ConfigureAwait(false);
            if(!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(),expectedHash))
                throw new UserMessage("Контрольная сумма SHA-256 архива обновления не совпала.");
            status("Скачиваю обновление: 100%");
            return;
        }
    }

    static async Task CopyExact(Stream input,Stream output,long size,CancellationToken ct,
        IncrementalHash? hash=null,Action<string>? status=null)
    {
        byte[] buffer=new byte[64*1024];
        long total=0;
        int reported=0;
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            int limit=(int)Math.Min(buffer.Length,size-total+1);
            int count=await input.ReadAsync(buffer.AsMemory(0,limit),ct).ConfigureAwait(false);
            if(count==0)break;
            total+=count;
            if(total>size)throw new UserMessage(SizeError);
            hash?.AppendData(buffer,0,count);
            await output.WriteAsync(buffer.AsMemory(0,count),ct).ConfigureAwait(false);
            int percent=(int)(total*100/size);
            if(status!=null && percent<100 && percent>=reported+5)
            {
                reported=percent;
                status($"Скачиваю обновление: {percent}%");
            }
        }
        ct.ThrowIfCancellationRequested();
        if(total!=size)throw new UserMessage(SizeError);
    }

    static ZipArchiveEntry Executable(ZipArchive archive,string package)
    {
        var entries=archive.Entries;
        if(entries.Count!=Files.Length)throw new InvalidDataException();
        // Windows PowerShell 5.1's ZipFile writes backslashes; modern .NET writes forward slashes.
        char separator=entries[0].FullName.Contains('\\')?'\\':'/';
        var prefix=package+separator;
        var expected=Files.Select(file=>prefix+file.Replace('/',separator)).ToHashSet(StringComparer.Ordinal);
        long remaining=MaxUnpacked;
        foreach(var entry in entries)
        {
            int unixType=(entry.ExternalAttributes>>16)&0xf000;
            if(!expected.Remove(entry.FullName) || entry.IsEncrypted || entry.Length<=0 || entry.Length>remaining ||
               unixType is not (0 or 0x8000) ||
               (entry.ExternalAttributes & (int)(FileAttributes.Directory|FileAttributes.ReparsePoint))!=0)
                throw new InvalidDataException();
            remaining-=entry.Length;
        }
        return archive.GetEntry(prefix+"TrackMatch.exe") ?? throw new InvalidDataException();
    }
}
