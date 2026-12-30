using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using TrackMatch;

static class UpdateDownloadTests
{
    const string Version="1.5.3";
    const string Package="TrackMatch-1.5.3-Windows-x64";
    const string Release="https://github.com/lReykani/TrackMatch/releases/download/v1.5.3/"+Package+".zip";
    const string Asset="https://release-assets.githubusercontent.com/example?sig=SECRET";

    sealed class GitHub : HttpMessageHandler
    {
        public int Calls;
        public Func<int,HttpResponseMessage> Reply = _=>throw new Exception("Unexpected download");
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if(request.Method!=HttpMethod.Get || request.RequestUri?.AbsoluteUri!=(Calls==0?Release:Asset) ||
               request.Content!=null || request.Headers.UserAgent.ToString()!="TrackMatch" ||
               request.Headers.Any(h=>h.Key!="User-Agent") || !ct.CanBeCanceled)
                throw new Exception("Unexpected download URL, headers or cancellation token");
            return Task.FromResult(Reply(++Calls));
        }
    }

    // StreamContent cannot infer Content-Length, and progress must be throttled even for tiny reads.
    sealed class Chunks(byte[] bytes) : MemoryStream(bytes,writable:false)
    {
        public int Reads;
        public override bool CanSeek=>false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken ct=default)
        {
            Reads++;
            return base.ReadAsync(buffer[..Math.Min(7,buffer.Length)],ct);
        }
    }

    static HttpResponseMessage Redirect(string? url)
    {
        var response=new HttpResponseMessage(HttpStatusCode.Found);
        if(url!=null)response.Headers.Location=new Uri(url,UriKind.RelativeOrAbsolute);
        return response;
    }
    static HttpResponseMessage Streamed(Chunks stream,long? length=null)
    {
        var content=new StreamContent(stream);
        if(length.HasValue)content.Headers.ContentLength=length;
        return new(HttpStatusCode.OK){Content=content};
    }

    static byte[] Zip(Action<List<string>>? edit=null,int attributes=0)
    {
        string[] files=["TrackMatch.exe","README.txt","licenses/Apache-2.0.txt","licenses/Data.Sqlite.txt",
            "licenses/Desktop.txt","licenses/DotNet-ThirdParty.txt","licenses/DotNet.txt",
            "licenses/WebView2-Notice.txt","licenses/WebView2.txt","licenses/OFL.txt"];
        var paths=files.Select(file=>Package+"/"+file).ToList();
        edit?.Invoke(paths);
        using var bytes=new MemoryStream();
        using(var zip=new ZipArchive(bytes,ZipArchiveMode.Create,leaveOpen:true))
        {
            foreach(var path in paths)
            {
                var entry=zip.CreateEntry(path,CompressionLevel.NoCompression);
                entry.ExternalAttributes=attributes;
                using var writer=entry.Open();
                writer.Write("synthetic data, no executable"u8);
            }
        }
        return bytes.ToArray();
    }

    public static async Task CheckAll(string root,Action<bool,string> check)
    {
        var work=Directory.CreateDirectory(Path.Combine(root,"update-download")).FullName;
        bool Empty()=>!Directory.EnumerateFileSystemEntries(work).Any();
        var mock=new GitHub();
        using var http=new HttpClient(mock){MaxResponseContentBufferSize=1};
        var zip=Zip();
        static string Hash(byte[] data)=>Convert.ToHexString(SHA256.HashData(data));
        async Task Reject(string test,string reason,byte[]? data=null,Func<int,HttpResponseMessage>? reply=null,
            int calls=1,string version=Version,long? size=null,string? hash=null,Action<string>? status=null)
        {
            data??=zip;
            mock.Calls=0;
            mock.Reply=reply??(_=>new(HttpStatusCode.OK){Content=new ByteArrayContent(data)});
            try
            {
                await UpdateDownload.Prepare(version,size??data.Length,hash??Hash(data),work,status??(_=>{}),default,http);
                throw new Exception("Accepted bad update: "+test);
            }
            catch(UserMessage e)
            {
                check(e.Message.Contains(reason) && !e.Message.Contains("SECRET") && !e.Message.Contains("://") &&
                    mock.Calls==calls && Empty(),"download: "+test+"; no leaked URL or leftover files");
            }
        }

        foreach(var v in new[]{"v1.5.3","1.5","1.5.3.0","01.5.3","1.5.3-rc1","1.5.3/other","1.5.3 "})
            await Reject("invalid version "+v,"Неверные",calls:0,version:v);
        foreach(long size in new[]{0L,-1,128L*1024*1024+1})
            await Reject("invalid signed size "+size,"Неверные",calls:0,size:size);
        foreach(var bad in new[]{new string('0',63),new string('g',64),Hash(zip)+" "})
            await Reject("invalid SHA-256 encoding","Неверные",calls:0,hash:bad);

        http.DefaultRequestHeaders.Add("Cookie","session=SECRET");
        await Reject("refuse client with credentials","заголовков",calls:0);
        http.DefaultRequestHeaders.Clear();
        foreach(var url in new[]{null,"/relative","http://github.com/file","https://github.com.example.org/file",
            "https://release-assets.githubusercontent.com.example.org/file","https://SECRET@github.com/file",
            "https://github.com:8443/file","file:///never-open"})
            await Reject("unsafe or missing Location","адрес",reply:_=>Redirect(url));
        await Reject("unsafe second redirect","адрес",reply:n=>Redirect(n==1?Asset:"https://example.org"),calls:2);
        await Reject("redirect loop","адрес",reply:_=>Redirect(Asset),calls:4);
        foreach(var code in new[]{HttpStatusCode.PartialContent,HttpStatusCode.Forbidden,HttpStatusCode.BadGateway})
            await Reject("status "+(int)code,"GitHub",reply:_=>new(code){Content=new StringContent(Asset)});
        await Reject("network error","подключение",reply:_=>throw new HttpRequestException(Asset));
        await Reject("timeout","истекло",reply:_=>throw new TaskCanceledException(Asset));

        var oversized=new Chunks(zip);
        await Reject("Content-Length differs","Размер",reply:_=>Streamed(oversized,zip.Length+1));
        check(oversized.Reads==0,"download: mismatched header rejected before reading");
        await Reject("invalid Content-Length","Размер",reply:_=>{
            var response=Streamed(new(zip));
            response.Content.Headers.TryAddWithoutValidation("Content-Length","invalid");
            return response;
        });
        await Reject("short body despite header","Размер",reply:_=>Streamed(new(zip[..^1]),zip.Length));
        await Reject("extra bytes without header","Размер",reply:_=>Streamed(new([..zip,0])));
        await Reject("wrong hash before ZIP parsing","SHA-256",data:[1,2,3],hash:Hash(zip));
        await Reject("corrupt ZIP with matching hash","Архив",data:[1,2,3]);

        const string product="TrackMatch Community";
        var body=new Chunks(zip);
        var progress=new List<string>();
        await Reject("302, streamed ZIP, lowercase hash, fake EXE rejected by product metadata",product,
            reply:n=>n==1?Redirect(Asset):Streamed(body),calls:2,hash:Hash(zip).ToLowerInvariant(),status:progress.Add);
        var percentages=progress.Select(s=>int.Parse(s.Split(' ')[^1].TrimEnd('%'))).ToArray();
        check(body.Reads>100 && progress.Count is >2 and <=21 &&
            progress.All(s=>s.StartsWith("Скачиваю") && s.EndsWith('%')) &&
            percentages[0]==0 && percentages[^1]==100 && percentages.SequenceEqual(percentages.Distinct().Order()),
            "download: bounded, increasing percentage from 0 to 100");
        await Reject("PowerShell ZIP reaches product check",product,
            Zip(paths=>{for(int i=0;i<paths.Count;i++)paths[i]=paths[i].Replace('/','\\');}));

        await Reject("duplicate executable","Архив",Zip(paths=>paths[1]=paths[0]));
        await Reject("duplicate text file","Архив",Zip(paths=>paths[3]=paths[2]));
        await Reject("missing executable","Архив",Zip(paths=>paths.RemoveAt(0)));
        await Reject("extra file","Архив",Zip(paths=>paths.Add(Package+"/other.dll")));
        foreach(var path in new[]{"TrackMatch.exe","../escape","/TrackMatch.exe",Package+"/../escape",
            Package+"/TrackMatch.exe:ads",Package+"/trackmatch.exe",Package+"\\TrackMatch.exe",
            Package+"/other.dll","TrackMatch-1.5.4-Windows-x64/TrackMatch.exe"})
            await Reject("unexpected path "+path,"Архив",Zip(paths=>paths[0]=path));
        await Reject("symlink","Архив",Zip(attributes:unchecked((int)0xa0000000)));
        await Reject("reparse point","Архив",Zip(attributes:(int)FileAttributes.ReparsePoint));
        var bomb=Zip();
        int central=bomb.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(central+24),256*1024*1024+1);
        await Reject("oversized declared uncompressed length","Архив",bomb);
        BinaryPrimitives.WriteUInt32LittleEndian(bomb.AsSpan(central+24),1);
        await Reject("stored EXE larger than declared","Размер",bomb);

        foreach(int at in new[]{0,5,100})
        {
            using var cancel=new CancellationTokenSource();
            if(at==0)cancel.Cancel();
            mock.Calls=0;
            mock.Reply=_=>Streamed(new(zip));
            try
            {
                await UpdateDownload.Prepare(Version,zip.Length,Hash(zip),work,
                    s=>{if(s.EndsWith($" {at}%"))cancel.Cancel();},cancel.Token,http);
                throw new Exception("Ignored cancellation");
            }
            catch(OperationCanceledException)
            {
                check(mock.Calls==(at==0?0:1) && Empty(),$"download: cancellation at {at}% leaves no partial files");
            }
        }
        var existing=Path.Combine(work,"TrackMatch.exe");
        foreach(bool late in new[]{false,true})
        {
            if(!late)File.WriteAllText(existing,"keep");
            mock.Calls=0;
            try
            {
                await UpdateDownload.Prepare(Version,zip.Length,Hash(zip),work,
                    s=>{if(late && s.EndsWith(" 100%"))File.WriteAllText(existing,"keep");},default,http);
                throw new Exception("Overwrote existing executable");
            }
            catch(UserMessage)
            {
                check(mock.Calls==(late?1:0) && File.ReadAllText(existing)=="keep",
                    "download: preserve file created "+(late?"before extraction":"before download"));
            }
            finally { File.Delete(existing); }
        }
        Directory.Delete(work);
    }
}
