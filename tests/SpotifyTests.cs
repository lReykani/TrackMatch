using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using TrackMatch;

static class SpotifyTests
{
    const string ClientId="0123456789abcdef0123456789abcdef";
    const string PlaylistId="1234567890abCDefghijKL";
    const string Code="fake+/=code";
    const string Access="test-access-token";
    const string Scope="playlist-modify-private";

    record Request(string Url,string? Authorization,string? Type,string Body);
    sealed class FakeSpotify : HttpMessageHandler
    {
        public readonly List<Request> Calls=[];
        public Func<int,HttpResponseMessage?>? Override;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            if(request.Method!=HttpMethod.Post) throw new Exception("Unexpected Spotify request method");
            Calls.Add(new(request.RequestUri!.AbsoluteUri,request.Headers.Authorization?.ToString(),
                request.Content!.Headers.ContentType?.MediaType,await request.Content.ReadAsStringAsync(ct)));
            return Override?.Invoke(Calls.Count) ?? Calls.Count switch {
                1 => Reply(new { access_token=Access, token_type="Bearer", refresh_token="fake-refresh", scope=Scope }.AsJson(),HttpStatusCode.OK),
                2 => Reply(new { id=PlaylistId,@public=false }.AsJson()),
                _ => Reply("""{"snapshot_id":"confirmed"}""")
            };
        }
    }
    static HttpResponseMessage Reply(string text,HttpStatusCode code=HttpStatusCode.Created) => new(code){ Content=new StringContent(text) };
    static async Task<string> Failure(Task task)
    {
        try { await task; throw new Exception("Expected Spotify export failure"); }
        catch(UserMessage e) { return e.Message; }
    }

    public static async Task CheckAll(Action<bool,string> check)
    {
        var redirect=new Uri(SpotifyPlaylist.Redirect);
        check(redirect.Scheme=="http" && redirect.Host=="127.0.0.1" && redirect.Port>1024,"spotify: fixed loopback redirect");
        string? Callback(string query,string state="expected",string? host=null,string? path=null) =>
            SpotifyPlaylist.ParseCallback($"GET {path??redirect.AbsolutePath}?{query} HTTP/1.1\r\nHost: {host??redirect.Authority}",state);
        check(Callback("code=a")==null && Callback("state=other&code=a")==null &&
            Callback("state=expected&state=other&code=a")==null && Callback("state=expected&code=a&code=b")==null &&
            Callback("state=expected&code=a",host:"example.org")==null && Callback("state=expected&code=a",path:"/other")==null &&
            Callback("state=other&error=access_denied")==null,"spotify: reject wrong address, missing, wrong or repeated state, repeated code");

        var fake=new FakeSpotify();
        using var http=new HttpClient(fake);
        var launches=new List<string>();
        var statuses=new List<string>();
        bool deny=false;
        var spotify=new SpotifyPlaylist(http,(launch,state,ct)=>{
            launch();
            string result=deny?"error=access_denied":"code="+Uri.EscapeDataString(Code);
            return Task.FromResult(Callback($"state={state}&{result}",state)!);
        });
        var ids=Enumerable.Range(1,200).Select(i=>i.ToString("D22")).Append("0000000000000000000001").ToArray();
        Task<SpotifyPlaylistResult> Run(Func<int,HttpResponseMessage?>? response=null,CancellationToken ct=default)
        {
            fake.Calls.Clear();
            fake.Override=response;
            return spotify.Create(ClientId,"  Подборка №1 ",ids,statuses.Add,launches.Add,ct);
        }
        foreach(var (client,name,tracks) in new[]{
            ("invalid","ok",ids), (new string('g',32),"ok",ids), (ClientId,"  ",ids),
            (ClientId,"bad\nname",ids), (ClientId,new string('я',101),ids), (ClientId,"ok",Array.Empty<string>()),
            (ClientId,"ok",new[]{ids[0],"../invalid"}), (ClientId,"ok",new[]{new string('я',22)}),
            (ClientId,"ok",Enumerable.Repeat(ids[0],10001).ToArray())
        }) await Failure(spotify.Create(client,name,tracks,statuses.Add,launches.Add,default));
        try { await Run(ct:new CancellationToken(true)); throw new Exception("Ignored cancellation"); }
        catch(OperationCanceledException) { }
        check(launches.Count==0 && fake.Calls.Count==0,"spotify: invalid input or prior cancellation never opens a browser");
        deny=true;
        await Failure(Run());
        check(launches.Count==1 && fake.Calls.Count==0,"spotify: consent denied, no token exchange or writes");
        deny=false;
        var result=await Run();
        var calls=fake.Calls;
        var login=new Uri(launches.Last());
        var query=HttpUtility.ParseQueryString(login.Query);
        var form=HttpUtility.ParseQueryString(calls[0].Body);
        var verifier=form["code_verifier"]!;
        string challenge=Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('/','_').Replace('+','-');
        var previous=HttpUtility.ParseQueryString(new Uri(launches[0]).Query);
        check(login.GetLeftPart(UriPartial.Path)=="https://accounts.spotify.com/authorize" && query["response_type"]=="code" &&
            query["scope"]==Scope && query["client_id"]==ClientId && query["redirect_uri"]==SpotifyPlaylist.Redirect &&
            query["state"]?.Length>=43 && query["state"]!=previous["state"] && query["code_challenge"]!=previous["code_challenge"] &&
            query["show_dialog"]=="true" && query["code_challenge_method"]=="S256" && query["code_challenge"]==challenge &&
            verifier.Length is >=43 and <=128 && !login.Query.Contains(verifier),"spotify: fresh state, private scope, consent and S256 PKCE");
        check(calls[0] is { Url:"https://accounts.spotify.com/api/token", Authorization:null, Type:"application/x-www-form-urlencoded" } &&
            form.Count==5 && form["code"]==Code && form["client_id"]==ClientId && form["redirect_uri"]==SpotifyPlaylist.Redirect &&
            form["grant_type"]=="authorization_code","spotify: form exchange without client secret");
        var playlist=calls[1].Body.Decode<JsonElement>();
        check(calls[1].Url=="https://api.spotify.com/v1/me/playlists" && playlist.Get("public").ValueKind==JsonValueKind.False &&
            playlist.Get("name").GetString()=="Подборка №1" && calls.Skip(1).All(r=>r.Authorization=="Bearer "+Access && r.Type=="application/json"),
            "spotify: private creation, bearer only on API requests");
        var batches=calls.Skip(2).Select(r=>r.Body.Decode<JsonElement>().Get("uris").Items().Select(x=>x.GetString()).ToArray()).ToArray();
        check(result==new SpotifyPlaylistResult(PlaylistId,201) && calls.Skip(2).All(r=>r.Url==$"https://api.spotify.com/v1/playlists/{PlaylistId}/items") &&
            batches.Select(b=>b.Length).SequenceEqual([100,100,1]) && batches.SelectMany(b=>b).SequenceEqual(ids.Select(id=>"spotify:track:"+id)),
            "spotify: ordered batches of 100, preserving duplicates");
        string visible=new { statuses,launches,result }.AsJson();
        check(!new[]{Access,"fake-refresh",verifier,Code}.Any(visible.Contains),"spotify: no credentials in progress, browser URL or result");

        string error=await Failure(Run(n=>n==1?Reply(Access,HttpStatusCode.BadRequest):null));
        check(calls.Count==1 && !error.Contains(Access),"spotify: suppress remote error body");
        await Failure(Run(n=>n==1?Reply(new{access_token=Access,token_type="Bearer",scope="other"}.AsJson()):null));
        check(calls.Count==1,"spotify: missing permission blocks creation");
        error=await Failure(Run(n=>n==2?Reply("""{"id":"../bad"}"""):null));
        check(calls.Count==2 && error.Contains("проверь"),"spotify: malformed ID stops writes and warns about possible creation");
        var unsafeList=await Run(n=>n==2?Reply(new{id=PlaylistId,@public=true}.AsJson()):null);
        check(calls.Count==2 && unsafeList.Added==0 && unsafeList.Warning!="","spotify: never send tracks to an unconfirmed private playlist");
        var partial=await Run(n=>n==4?Reply(Access,HttpStatusCode.TooManyRequests):null);
        check(calls.Count==4 && partial is { Id:PlaylistId,Added:100 } && partial.Warning!="" && !partial.Warning.Contains(Access),
            "spotify: rate limit stops at the last confirmed batch, no replay");
        var missing=await Run(n=>n==3?Reply("{}"):null);
        check(calls.Count==3 && missing.Added==0 && missing.Warning!="","spotify: no snapshot means unconfirmed");
        var broken=await Run(n=>n==3?Reply("""{"snapshot_id":"\ud800"}"""):null);
        check(calls.Count==3 && broken.Added==0 && broken.Warning!="","spotify: malformed response retains playlist");
        var timedOut=await Run(n=>n==4?throw new TaskCanceledException(Access):null);
        check(calls.Count==4 && timedOut.Added==100 && timedOut.Warning!="" && !timedOut.Warning.Contains(Access),
            "spotify: timed-out writes stay unconfirmed and are not retried");
        using var cancel=new CancellationTokenSource();
        var stopped=await Run(n=>{if(n!=4)return null;cancel.Cancel();throw new OperationCanceledException(cancel.Token);},cancel.Token);
        check(calls.Count==4 && stopped is { Id:PlaylistId,Added:100 } && stopped.Warning!="","spotify: cancellation preserves playlist and confirmed count");
    }
}
