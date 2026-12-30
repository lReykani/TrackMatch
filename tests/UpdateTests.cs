using System.Net;
using TrackMatch;

static class UpdateTests
{
    sealed class GitHub : HttpMessageHandler
    {
        public int Calls;
        public string Body="";
        public HttpStatusCode Code=HttpStatusCode.OK;
        public bool Offline;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            Calls++;
            if(request.Method!=HttpMethod.Get || request.Content!=null ||
                request.RequestUri!.AbsoluteUri!="https://api.github.com/repos/lReykani/TrackMatch/releases/latest" ||
                request.Headers.UserAgent.ToString()!="TrackMatch" ||
                request.Headers.Any(header=>header.Key is not ("User-Agent" or "Accept")))
                throw new Exception("Unexpected update request or private headers");
            if(Offline)throw new HttpRequestException("Fixture is offline");
            return Task.FromResult(new HttpResponseMessage(Code){Content=new StringContent(Body)});
        }
    }
    static string Release(string tag,bool draft=false,bool prerelease=false,string state="uploaded",string? host=null,int size=1234)
    {
        var name=$"TrackMatch-{tag.TrimStart('v')}-Windows-x64.zip";
        return new {tag_name=tag,draft,prerelease,assets=new[]{new{name,state,size,
            browser_download_url=$"https://{host??"github.com"}/lReykani/TrackMatch/releases/download/{tag}/{name}"}},
            body="<script>bad()</script>",html_url="file:///never-open"}.AsJson();
    }
    public static async Task CheckAll(string root,Action<bool,string> check)
    {
        var dir=Path.Combine(root,"updates");
        var store=new Store(dir);
        var github=new GitHub{Body=Release("v10.0.1")};
        using var http=new HttpClient(github);
        var updates=new UpdateChecker(store,http);
        Task<UpdateResult?> Auto()=>updates.Check(false,default);
        Task<UpdateResult?> Manual()=>updates.Check(true,default);
        check(store.AutoUpdates && !store.AutoInstall && UpdateChecker.ReleasePage=="https://github.com/lReykani/TrackMatch/releases/latest",
            "updates: notifications by default, installation requires opt-in, fixed publisher and release page");
        var found=await Auto();
        check(found is {Available:true,Latest:"10.0.1",Cached:false,CheckedAt:>0} && !found.AsJson().Contains("script") &&
            !found.AsJson().Contains("file:") && github.Calls==1,"updates: valid uploaded ZIP, sanitized response, no profile or credentials in GET");
        check(await new UpdateChecker(new Store(dir),http).Check(false,default) is {Available:true,Cached:true} && github.Calls==1,
            "updates: restart reuses the daily result and does not hit GitHub");
        store.AutoInstall=true;
        check(new Store(dir).AutoInstall && !new Store(Path.Combine(root,"another")).AutoInstall,
            "updates: installation consent survives restart, profiles stay separate");
        store.AutoUpdates=false;
        store.AutoInstall=true;
        check(await Auto()==null && !new Store(dir).AutoUpdates && !store.AutoInstall && github.Calls==1,
            "updates: disabling suppresses both cached notifications and requests");
        github.Body=Release("v"+UpdateChecker.Installed);
        check(await Manual() is {Available:false,Error:""} && github.Calls==2 && !store.AutoUpdates,
            "updates: manual check works while disabled, ignores cache, equal version up to date");
        github.Body=Release("0.9.0");
        check(await Manual() is {Available:false,Latest:"0.9.0",Error:""},"updates: no downgrade, bare tag supported");
        github.Body=Release("10.1.2");
        check(await Manual() is {Available:true,Latest:"10.1.2"},"updates: numeric comparison for multi-digit versions");
        foreach(var bad in new[]{Release("v10.1.3",draft:true),Release("v10.1.3",prerelease:true),Release("v10.1.3-rc1"),
            Release("v10.1.3.2"),Release("x10.1.3"),Release("v10.1.3/other"),Release("v10.1.3",size:0),
            Release("v10.1.3",state:"starter"),Release("v10.1.3",host:"github.com.example.org"),Release("v10.1.3").Replace("x64","arm64"),
            """{"tag_name":"v10.1.3","draft":false,"prerelease":false,"assets":[]}""","{}", "broken JSON"})
        {
            github.Body=bad;
            if(await Manual() is not {Available:false,Error.Length:>0})throw new Exception("Unsafe or incomplete release: "+bad);
        }
        check(true,"updates: ignore drafts, prereleases, malformed tags, wrong host, platform, missing or incomplete files");
        foreach(var code in new[]{HttpStatusCode.NotFound,HttpStatusCode.TooManyRequests,HttpStatusCode.Redirect,HttpStatusCode.BadGateway}){
            github.Code=code;
            check(await Manual() is {Available:false,Error.Length:>0},"updates: handle "+(int)code+" without false success");
        }
        github.Offline=true;
        check(await Manual() is {Available:false,Error.Length:>0},"updates: offline feedback without exceptions");
        var calls=github.Calls;
        try{await updates.Check(true,new CancellationToken(true));throw new Exception("Ignored cancellation");}
        catch(OperationCanceledException){check(github.Calls==calls,"updates: cancelled before sending");}
        store.Clear();
        check(!new Store(dir).AutoUpdates && new Store(Path.Combine(root,"separate")).AutoUpdates && await Auto()==null &&
            github.Calls==calls,"updates: opt-out survives clearing music, separate profiles");
        store.AutoUpdates=true;
        check(await Auto() is {Error.Length:>0} && await Auto() is {Cached:true,Error.Length:>0} && github.Calls==calls+1,
            "updates: failed background checks also respect the daily limit");
        github.Offline=false;github.Code=HttpStatusCode.OK;github.Body=Release("v10.12.0");
        check(await Manual() is {Available:true,Latest:"10.12.0"} && await Auto() is {Cached:true,Latest:"10.12.0"},
            "updates: successful retry replaces a cached failure");
        store.Cache("github:latest:lReykani/TrackMatch","{}",-1);
        check(await Auto() is {Cached:false,Available:true} && github.Calls==calls+3,"updates: expired cache refreshed");
        check(await Auto() is {Available:true,Installable:false,Package:null},"updates: unsigned releases never authorize installation");
        var count=github.Calls;
        async Task Rejected(string version,bool automatic=false)
        {
            try{await updates.Authorize(version,automatic,default);throw new Exception("Untrusted installation");}
            catch(UserMessage){}
        }
        await Rejected("10.12.0",true);
        check(github.Calls==count,"updates: automatic installation without consent makes no request");
        store.Cache("github:latest:lReykani/TrackMatch",new UpdateResult("10.12.0",Format.Now){Signed=true}.AsJson(),3600);
        await Rejected("10.12.0");
        check(github.Calls==count+1,"updates: cached notification cannot authorize unverified bytes");
        store.AutoInstall=true;
        github.Body=Release("v10.12.1");
        await Rejected("10.12.0",true);
        github.Body=Release("v"+UpdateChecker.Installed);
        await Rejected(UpdateChecker.Installed.ToString());
        check(github.Calls==count+3,"updates: recheck the exact offered version and reject reinstalls");
        var tag="<!-- trackmatch-update-v1:"+Convert.ToBase64String(new byte[64])+" -->";
        var hash="sha256:"+new string('a',64);
        check(UpdatePackage.Verify("10.12.0",1234,hash,tag)==null && UpdatePackage.Verify("10.12.0",1234,hash,tag+tag)==null &&
            UpdatePackage.Verify("10.12.0",1234,hash,"<!-- trackmatch-update-v1:! -->")==null &&
            UpdatePackage.Verify("10.12.0",1234,"sha256:xyz",tag)==null,"updates: reject invalid, ambiguous or malformed signatures");
        store.Clear();
        check(store.AutoInstall && store.AutoUpdates,"updates: clearing music preserves explicit updater preferences");
        store.AutoUpdates=false;
        store.AutoUpdates=true;
        check(!store.AutoInstall,"updates: re-enabling checks does not silently re-enable automatic installs");
    }
}
