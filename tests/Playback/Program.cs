using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using TrackMatch;

// Exercise the shipping WebView, real HTMLAudioElement and SQLite bridge without
// fetching music, opening a browser, or using the Windows user's music profile.
static class PlaybackCheck
{
    [STAThread]
    static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
        var root=Path.Combine(Path.GetTempPath(),"tm-playback-"+Guid.NewGuid());
        var store=new Store(root);
        try
        {
            store.Import(i=>i.Text("Local — Test","Fixture"),default);
            var rows=Enumerable.Range(1,20).Select(i=>new Recommendation {
                Title=i==3?"Первый вариант":i==13?"Новый вариант":"Трек "+i,
                Artist=i==3?"Север":i==13?"Юг":"Группа "+i,
                Score=i<=12?95-i:62,Tags=["инди"],Spotify=i.ToString("D22")
            }).ToArray();
            store.Save(false,new Result(rows[..12],12,12,12,rows.Length,"Проверка замены",Format.Now)
                {Alternates=rows[12..]},new Options{Count=12});
            var shots=args is ["--screenshots",var dir]?Directory.CreateDirectory(dir).FullName:null;
            Run(root,shots,false);
            Run(root,shots,true);
            if(store.GetRun(false)!.Replaced.Length!=6||store.History(false).Count!=1)throw new Exception("Unexpected saved history");
            Console.WriteLine("OK: 6 alternatives, one saved run");
            return 0;
        }
        catch(Exception error){Console.Error.WriteLine(error);return 1;}
        finally
        {
            try{Directory.Delete(root,true);}
            catch(Exception e) when(e is IOException or UnauthorizedAccessException){Console.WriteLine("WebView is still releasing the temporary profile: "+root);}
        }
    }
    static byte[] Silence()
    {
        using var bytes=new MemoryStream();
        using var writer=new BinaryWriter(bytes);
        const int size=8000*2*30;
        writer.Write("RIFF"u8);writer.Write(36+size);writer.Write("WAVEfmt "u8);writer.Write(16);
        writer.Write((short)1);writer.Write((short)1);writer.Write(8000);writer.Write(16000);
        writer.Write((short)2);writer.Write((short)16);writer.Write("data"u8);writer.Write(size);
        writer.Write(new byte[size]);
        return bytes.ToArray();
    }
    sealed class TestReleases : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if(request.RequestUri!.AbsoluteUri!="https://api.github.com/repos/lReykani/TrackMatch/releases/latest")
                throw new Exception("Wrong update endpoint");
            Calls++;
            return Task.FromResult(new HttpResponseMessage {Content=new StringContent("""
                {"tag_name":"v2.10.0","draft":false,"prerelease":false,"assets":[
                  {"name":"TrackMatch-2.10.0-Windows-x64.zip","size":1000,"state":"uploaded",
                   "browser_download_url":"https://github.com/lReykani/TrackMatch/releases/download/v2.10.0/TrackMatch-2.10.0-Windows-x64.zip"}
                ]}
                """)});
        }
    }
    static void Run(string root,string? shots,bool resume)
    {
        var type=typeof(Store).Assembly.GetType("TrackMatch.MainWindow",true)!;
        var releases=new TestReleases();
        using var client=new HttpClient(releases);
        using var form=(Form)Activator.CreateInstance(type,root,false,client)!;
        form.ShowInTaskbar=false;
        form.StartPosition=FormStartPosition.Manual;
        form.WindowState=FormWindowState.Normal;
        form.Location=new Point(-6000,20);
        form.Size=resume?new Size(850,580):new Size(1260,880);
        var view=form.Controls.OfType<WebView2>().Single();
        Process? browser=null;
        var silence=Silence();
        var mockEmbed=Encoding.UTF8.GetBytes("""
            <script>
              window.addEventListener('message',e=>parent.postMessage({received:e.data.command},e.origin));
              parent.postMessage({type:'ready'},'https://app.trackmatch.invalid');
            </script>
            """);
        view.CoreWebView2InitializationCompleted+=(_,e)=>{
            if(!e.IsSuccess)return;
            var web=view.CoreWebView2;
            browser=Process.GetProcessById((int)web.BrowserProcessId);
            web.AddWebResourceRequestedFilter("*",CoreWebView2WebResourceContext.All,CoreWebView2WebResourceRequestSourceKinds.All);
            web.WebResourceRequested+=(_,req)=>{
                string url=req.Request.Uri;
                if(url.StartsWith("https://app.trackmatch.invalid/"))return;
                bool audio=url=="https://fixture.deezer.com/clip.wav",frame=url.StartsWith("https://open.spotify.com/embed/");
                byte[] payload=audio?silence:frame?mockEmbed:[];
                string headers="Content-Type: "+(audio?"audio/wav":"text/html")+"\r\nCache-Control: no-store\r\nContent-Length: "+payload.Length;
                bool range=audio&&req.Request.Headers.Contains("Range");
                if(range)headers+=$"\r\nAccept-Ranges: bytes\r\nContent-Range: bytes 0-{payload.Length-1}/{payload.Length}";
                req.Response=web.Environment.CreateWebResourceResponse(new MemoryStream(payload),range?206:audio||frame?200:404,range?"Partial Content":"OK",headers);
            };
        };
        Exception? failure=new Exception("WebView closed before the check completed");
        form.Shown+=async (_,_)=>{
            try
            {
                var clock=Stopwatch.StartNew();
                while(view.CoreWebView2==null || await view.CoreWebView2.ExecuteScriptAsync("!!document.querySelector('.song-row')")!="true"){
                    if(clock.Elapsed.TotalSeconds>20)throw new Exception("Could not load test songs");
                    await Task.Delay(50);
                }
                var web=view.CoreWebView2;
                async Task Script(string expression)
                {
                    var json=await web.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
                        new{expression,awaitPromise=true,returnByValue=true,userGesture=true}.AsJson()).WaitAsync(TimeSpan.FromSeconds(30));
                    var response=json.Decode<JsonElement>();
                    if(response.TryGetProperty("exceptionDetails",out var error))throw new Exception(error.ToString());
                    Console.WriteLine(response.Get("result").Text("value"));
                }
                async Task Capture(string name)
                {
                    if(shots==null)return;
                    using var output=File.Create(Path.Combine(shots,name+".png"));
                    await web.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png,output);
                }
                await Script(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"playback.js")));
                async Task CheckSearch()
                {
                    await Script("checkSearchStats()");
                    await Capture(resume?"search-info-compact":"search-info");
                    await Script("closeDialog()");
                    await Script("chooseOneArtist()");
                    await Capture(resume?"solo-compact":"solo");
                    await Script("submitOneArtist()");
                    await Script("chooseLikes()");
                    await Capture(resume?"likes-compact":"likes");
                    await Script("configureLikes()");
                    await Capture(resume?"likes-options-compact":"likes-options");
                    await Script("submitLikes()");
                }
                if(resume){
                    await Script("checkOptOut()");
                    await Capture("updates-compact");
                    await Script("checkManual()");
                    await CheckSearch();
                    await Script("afterRestart()");
                    await web.CallDevToolsProtocolMethodAsync("Emulation.setEmulatedMedia","""
                        {"features":[{"name":"prefers-reduced-motion","value":"reduce"}]}
                        """);
                    await Script("checkReducedMotion()");
                    await Capture("compact");
                }else{
                    await Script("checkNotification()");
                    await Capture("updates");
                    await Script("disableUpdates()");
                    await CheckSearch();
                    await Script("checkPlayer()");
                    await Script("checkSwap()");
                    await Capture("arrival");
                    await Script("checkUndo()");
                    await Capture("history");
                }
                await Script(File.ReadAllText(Path.Combine(AppContext.BaseDirectory,"updates-test.js")));
                await Script("checkUpdateInstall()");
                if(releases.Calls!=1 || new Store(root).AutoUpdates)throw new Exception("Update check count or opt-out failed");
                if(shots!=null)
                {
                    await Script("""
                        stopPlayer();hideToast();closeDialog();go('settings');
                        state.autoUpdates=true;state.autoInstall=false;
                        updateResult={available:true,latest:'2.10.0',installable:true,cached:true};
                        paintUpdates();
                        """);
                    await Capture(resume?"installation-compact":"installation");
                }
                failure=null;
            }
            catch(Exception error){failure=error;}
            finally{form.Close();}
        };
        Application.Run(form);
        using(browser)browser?.WaitForExit(4000);
        if(failure!=null)throw failure;
    }
}
