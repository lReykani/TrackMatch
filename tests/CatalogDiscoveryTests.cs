using System.Collections.Concurrent;
using System.Text.Json;
using TrackMatch;

static class CatalogDiscoveryTests
{
    const string SongId="d1d72105-cd0e-4e84-a6c6-e9e0a5d17edd";
    const string OtherId="4c06818e-35b0-40d7-b3f0-9dddf4947842";
    const string Isrc="USAAA2600123";
    static readonly DateOnly Today=DateOnly.FromDateTime(DateTime.Today);

    public static async Task CheckAll(Store store,Action<bool,string> check)
    {
        var fake=new Metadata();
        using var http=new HttpClient(fake);
        var catalog=new Catalog(store,http);
        var ct=CancellationToken.None;
        var radio=await catalog.ArtistRadio("Skyline",ct,focused:true);
        check(fake.Calls.Count==2 && radio.Count==11 && radio[0].Track.Fans==1234 &&
            radio[0].Track.Release==Today && radio[0].Track.Credits.SequenceEqual(["Guest"]) &&
            radio[1].Track.Fans==null,"catalog: station metadata, exact artist fan count and unchanged default requests");
        var expanded=await catalog.ArtistRadio("Skyline",ct,focused:true,expand:true);
        check(expanded.Count>radio.Count && expanded.All(n=>n.Radio && n.Origin=="Skyline") &&
            expanded.Skip(radio.Count).All(n=>n.Track.Fans==77) && expanded.DistinctBy(n=>n.Track.Key).Count()==expanded.Count &&
            fake.Calls.Count<=8,"catalog: bounded related artists even for an already varied station");
        var before=fake.Calls.Count;
        await catalog.ArtistRadio("Skyline",ct,focused:true,expand:true);
        check(fake.Calls.Count==before,"catalog: expanded station cached");
        await CheckArtistCredits(store,check);

        var week=await catalog.Discography("Skyline",Isrc,7,false,ct);
        var songs=week.Select(n=>n.Track).ToArray();
        check(week.All(n=>n.Radio && n.Origin=="Skyline") && songs.Length==5 &&
            songs.Single(s=>s.Title=="Deep Cut") is { Isrc:Isrc,Album:"Rare",Duration:222 } cut &&
            cut.Tags.Contains("dream pop") && cut.Release==Today.AddDays(-2) &&
            songs.Where(s=>s.Artist=="Host").Count(s=>s.Credits.Contains("Skyline") && s.Fans==null)==3 &&
            songs.Any(t=>t.Title=="Age 6") && !fake.Calls.Any(s=>s.Contains("/album/902/")),
            "catalog: merge Apple and Deezer, include genuine title/artist/contributor features, skip unrelated tracks and old albums");
        foreach(var days in new[]{30,90})
        {
            var items=await catalog.Discography("Skyline",Isrc,days,false,ct);
            check(items.Any(n=>n.Track.Title=="Age "+(days-1)) && items.All(n=>n.Track.Release>=Today.AddDays(1-days) &&
                n.Track.Release<=Today),"catalog: inclusive "+days+"-day release window");
        }
        var all=await catalog.Discography("Skyline",Isrc,0,true,ct);
        check(all.Any(n=>n.Track.Title=="Unknown") && all.Any(n=>n.Track.Title=="Archive") &&
            all.Single(n=>n.Track.Title=="Reissue").Track.Release==Today.AddDays(-60) &&
            all.All(n=>n.Track.Title is not ("Tomorrow" or "Skyline" or "Writer" or "Wrong")),
            "catalog: all-time includes undated and older releases, excludes future dates and false credits");

        var first=new Recommendation{Artist="Newcomer",Title="Known",Tags=["rock"]};
        var second=new Recommendation{Artist="Newcomer",Title="Another",Mbid=OtherId,Release=Today};
        var unknown=new Recommendation{Artist="Unlisted",Title="Other"};
        var existing=new Recommendation{Artist="Preserved",Title="Existing",Tags=["male vocals"],Fans=50,Release=Today};
        Recommendation[] tracks=[first,second,unknown,existing];
        before=fake.Calls.Count;
        await catalog.Enrich(tracks,false,false,false,ct);
        check(before==fake.Calls.Count,"catalog: disabled enrichment performs no requests");
        await catalog.Enrich(tracks,true,true,true,ct);
        check(first.Fans==0 && second.Fans==0 && unknown.Fans==null && existing.Fans==50 &&
            fake.Calls.Count(s=>s.EndsWith("q=Newcomer"))==1,"catalog: distinguish zero fans from absent or mismatched artist data");
        check(first.Release==Today.AddDays(-3) && second.Release==Today && unknown.Release==Today.AddDays(-4) &&
            unknown.Tags.Contains("rock") && first.Mbid==SongId && second.Mbid==OtherId,"catalog: first release by MBID, exact Apple fallback and preserved metadata");
        check(first.Tags.Contains("female vocals") && first.Tags.Contains("rock") && second.Tags.Length==0 &&
            unknown.Tags.Length==1 && existing.Tags.SequenceEqual(["male vocals"]),"catalog: explicit music tags only, including low-count vocals");
        var tags=await catalog.Tags([SongId,OtherId,"seed"],ct);
        check(tags[SongId].Contains("female vocals") && tags["seed"].Contains("jazz") && fake.VocalLookups==1,
            "catalog: adding seeds to the tag query does not refetch enriched MBIDs");

        before=fake.Calls.Count;
        var many=Enumerable.Range(0,400).Select(i=>new Recommendation{Artist="Sparse"+i,Title="Single"}).ToArray();
        await catalog.Enrich(many,true,true,true,ct);
        check(fake.Calls.Count-before<=50 && many.All(t=>t.Release==null && t.Fans==null && t.Tags.Length==0),
            "catalog: bounded metadata requests for 400 artists, no guesses");
        before=fake.Calls.Count;
        var multi=new Catalog(store,http);
        var lists=await Task.WhenAll(Enumerable.Range(1,20).Select(i=>multi.Discography("Batch"+i,"",0,true,ct)));
        check(lists.All(list=>list.Count>0) && fake.Calls.Count-before<=116,
            "catalog: 20 deep discographies share a budget, every artist gets a first album");
        var limited=new Catalog(store,http);
        var left=await limited.Discography("Limited","",0,false,ct);
        var right=await limited.Discography("Limited Again","",0,false,ct);
        check(left.Count==1 && right.Count==1 && limited.Failures==1 && fake.Calls.Count(p=>p.StartsWith("/search?term=Limited"))==1,
            "catalog: honor rate limits and retain the other provider's results");
        using var cancelled=new CancellationTokenSource();
        cancelled.Cancel();
        try { await catalog.Discography("Skyline",Isrc,7,false,cancelled.Token); throw new Exception("Cache ignored cancellation"); }
        catch(OperationCanceledException) { check(true,"catalog: cancellation while using cached releases"); }
        store.Clear();
        store.Import(input=>input.Text("Skyline — Deep Cut\nRadio1 — Row","Local"),ct);
        var engine=new Engine(store,new Catalog(store,http));
        var o=new Options{Mode="artists",Artists=["Skyline"],ArtistMode="catalog",Filters=new(){Days=7},
            Deep=true,HideLibrary=false,NewArtists=true,Count=10};
        var outside=await engine.Find(false,o,_=>{},ct,new Random(51));
        check(outside.Tracks.Length==4 && outside.Tracks.All(t=>!t.InLibrary && t.Title!="Deep Cut" &&
            t.Release>=Today.AddDays(-6) && t.Release<=Today && t.RelatedArtists.SequenceEqual(["Skyline"])) &&
            outside.Tracks.Any(t=>t.Artist=="Host") && outside.Analysis is {Deep:true,HideLibrary:true},
            "engine: dated artist releases include guest appearances, always exclude owned songs");
        var discovery=o with {ArtistMode="discovery",Filters=new(),Deep=false,NewArtists=false};
        var fresh=await engine.Find(false,discovery,_=>{},ct,new Random(51));
        check(fresh.Tracks[0].Fans==77 && fresh.Tracks.All(t=>t.Artist is not ("Skyline" or "Radio1")),
            "engine: discovery promotes lesser known peers outside the library");
        var small=await engine.Find(false,discovery with {Filters=new(){Popularity=1}},_=>{},ct,new Random(51));
        check(small.Tracks.All(t=>t.Fans==77) && small.Analysis!.MissingData>0,
            "engine: strict popularity excludes missing data");
        store.Clear();
    }

    static async Task CheckArtistCredits(Store store,Action<bool,string> check)
    {
        var fake=new Credits();
        using var http=new HttpClient(fake);
        var catalog=new Catalog(store,http);
        var seeds=new[]{"Duet","Mismatch","Alias","Tie","Tie","Majority","Majority","Majority"}
            .Select((name,i)=>new Seed(new Song{Artist=name,Title="Song "+i},1)).ToArray();
        await catalog.Identify(seeds,default);
        foreach(var name in new[]{"Duet","Mismatch","Alias","Tie"})
            if((await catalog.MoreLike(name,5,false,true,_=>true,default)).Count!=0)throw new Exception("Ambiguous artist "+name);
        check(fake.Queries==0,"catalog: no artist-ID guesses from joint credits, mismatched metadata or tied namesakes");
        var rows=await catalog.MoreLike("Majority",5,false,true,_=>true,default);
        check(fake.Queries==1 && fake.Apple==1 && rows is [{Origin:"Majority",Track.Title:"Мелодия"}] &&
            rows[0].Via.Contains("ListenBrainz"),"catalog: majority artist ID, verified reference, exact Apple credit and RU fallback");
    }

    sealed class Credits : HttpMessageHandler
    {
        public int Queries,Apple;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var uri=request.RequestUri!;
            var batch=request.Content==null?[]:(await request.Content.ReadAsStringAsync(ct)).Decode<JsonElement>().Items().ToArray();
            object response;
            if(uri.AbsolutePath=="/acr-lookup/json")
            {
                response=batch.Select((r,i)=>new{index=i,recording_mbid=$"acacacac-bbbb-cccc-dddd-{i:D12}",
                    artist_credit_name=i==2?"Someone else":r.Text("artist_credit_name"),
                    recording_name=i==1?"Different song":r.Text("recording_name"),
                    artist_mbids=i==0?new[]{SongId,OtherId}:new[]{i is 4 or 7?OtherId:SongId}});
            }
            else if(uri.AbsolutePath=="/similar-artists/json" && batch.Single().Get("artist_mbids").Items().Single().ToString()==SongId)
            {
                Queries++;
                response=new[]{new{reference_mbid=SongId,artist_mbid=OtherId,name="Peer",score=20}};
            }
            else if(uri.AbsolutePath=="/recording-search/json" && batch.Single().Text("query")=="Peer")
                response=new[]{new{artist_credit_name="Peer",recording_name="Не тот",recording_mbid=SongId,artist_mbids=new[]{SongId}}};
            else if(uri.Host=="itunes.apple.com" && uri.Query.Contains("term=Peer&") && uri.Query.Contains("country=RU"))
            {
                Apple++;
                response=new{results=new[]{new{artistName="Peer",trackName="Мелодия"},new{artistName="Peer Two",trackName="Пропустить"}}};
            }
            else throw new Exception("Unexpected artist credit lookup: "+uri);
            return new(){Content=new StringContent(response.AsJson())};
        }
    }

    sealed class Metadata : HttpMessageHandler
    {
        public readonly ConcurrentQueue<string> Calls=new();
        public int VocalLookups;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            var url=request.RequestUri!;
            Calls.Enqueue(url.PathAndQuery);
            if(url.PathAndQuery.StartsWith("/search?term=Limited"))
                return new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests);
            string body=request.Content==null?"":await request.Content.ReadAsStringAsync(ct);
            object payload=url.Host switch {
                "api.deezer.com"=>Deezer(url),
                "itunes.apple.com" when url.AbsolutePath=="/search" && url.Query.Contains("entity=song")=>Apple(url),
                "api.listenbrainz.org" when url.AbsolutePath=="/1/metadata/recording/" && body.Contains(SongId)=>
                    new Dictionary<string,object>{{SongId,new{recording=new{first_release_date=Today.AddDays(-3)}}}},
                "labs.api.listenbrainz.org" when url.AbsolutePath=="/acr-lookup/json"=>body.Contains("Known")?
                    new[]{new{index=0,recording_mbid=SongId}}:Array.Empty<object>(),
                "labs.api.listenbrainz.org" when url.AbsolutePath=="/bulk-tag-lookup/json"=>Tags(body),
                "labs.api.listenbrainz.org" when url.AbsolutePath.StartsWith("/spotify-id-from-")=>Array.Empty<object>(),
                _=>throw new Exception("Unexpected metadata request: "+url)
            };
            return new HttpResponseMessage{Content=new StringContent(payload.AsJson())};
        }
        object Tags(string body)
        {
            if(body.Contains(SongId))Interlocked.Increment(ref VocalLookups);
            return body.Decode<JsonElement>().Items().SelectMany(row=>{
                string recording_mbid=row.Text("recording_mbid");
                string[] tags=recording_mbid switch {
                    SongId=>["rock","pop","soul","indie","blues","alternative","punk","female vocals"],
                    OtherId=>["female"],_=>["jazz"]};
                return tags.Select((tag,i)=>new{tag,tag_count=8-i,source="artist",recording_mbid});
            });
        }
        static object Apple(Uri url)
        {
            object Row(string artistName,string trackName,int days)=>new{artistName,trackName,
                releaseDate=Today.AddDays(-days).ToString("yyyy-MM-dd")+"T00:00:00Z",primaryGenreName="Dream Pop"};
            if(url.Query.StartsWith("?term=Skyline&"))return new{results=new object[]{
                Row("Skyline","Deep Cut",2),Row("Host & Skyline","Duo",1),Row("Host","Mix [feat. Skyline]",3),
                Row("Skyline Two","Wrong",0),Row("Someone","Skyline",0),Row("Skyline","Tomorrow",-1),
                new{artistName="Skyline",trackName="Unknown",releaseDate="2020"},
                Row("Skyline","Reissue",60),Row("Skyline","Reissue",1)
            }.Concat(new[]{6,7,29,30,89,90}.Select(i=>Row("Skyline","Age "+i,i)))};
            if(url.Query.Contains("Unlisted"))return new{results=new object[]{Row("Wrong","Other",1),
                new{artistName="Unlisted",trackName="Other",releaseDate=Today.AddDays(-4),primaryGenreName="Rock"}}};
            return new{results=Array.Empty<object>()};
        }
        static object Deezer(Uri url)
        {
            var artist=new{name="Skyline",id=781,nb_fan=1234};
            if(url.AbsolutePath=="/search/artist" && url.Query.Contains("q=Batch"))
            {
                var name=url.Query.Split("q=").Last();
                return new{data=new[]{new{name,id=2000+int.Parse(name[5..])}}};
            }
            if(url.AbsolutePath=="/search/artist" && url.Query.Contains("q=Limited"))
            {
                var name=Uri.UnescapeDataString(url.Query.Split("q=").Last());
                return new{data=new[]{new{name,id=name=="Limited"?3001:3002}}};
            }
            int.TryParse(url.Segments[2].Trim('/'),out int id);
            if(url.AbsolutePath.EndsWith("/albums") && id>=2000)
                return new{data=Enumerable.Range(1,id>3000?1:9).Select(i=>new{id=id*10+i,release_date=Today})};
            if(url.AbsolutePath.EndsWith("/tracks") && id>=20000)
            {
                string name=(id/10) switch {3001=>"Limited",3002=>"Limited Again",var source=>"Batch"+(source-2000)};
                return new{data=new[]{new{artist=new{name},title="Track "+id}}};
            }
            if(url.PathAndQuery.StartsWith("/search/artist?limit=8&q="))
                return new{data=new object[]{new{name="Skyline Duo",id=780,nb_fan=77777},artist,new{name="Newcomer",nb_fan=0}}};
            if(url.AbsolutePath=="/track/isrc:"+Isrc)return new{artist};
            if(url.PathAndQuery=="/artist/781/radio?limit=40")return new{data=new object[]{
                new{artist=new{name="Skyline"},title="Opening (feat. Guest)",release_date=Today}
            }.Concat(Enumerable.Range(1,10).Select(i=>new{artist=new{name="Radio"+i},title="Row",rank=999}))};
            if(url.AbsolutePath=="/artist/781/related")return new{data=Enumerable.Range(1,12).Select(i=>new{id=810+i,name="Peer"+i,nb_fan=77})};
            if(url.AbsolutePath=="/search/track")return new{data=Array.Empty<object>()};
            if(url.AbsolutePath.EndsWith("/top"))return new{data=Enumerable.Range(1,12).Select(i=>new{
                artist=new{name="Peer"+(int.Parse(url.Segments[2].Trim('/'))-810)},title="Top "+i%8})};
            if(url.PathAndQuery=="/artist/781/albums?limit=100")return new{data=new[]{
                new{id=901,release_date=Today.AddDays(-2),title="Rare"},new{id=902,release_date=Today.AddDays(-100),title="Old"}}};
            if(url.AbsolutePath=="/album/901/tracks")return new{data=new object[]{
                new{artist,title="Deep Cut",isrc=Isrc,duration=222},
                new{artist=new{name="Host"},title="Together",contributors=new[]{new{name="Skyline",role="Featured"}}},
                new{artist=new{name="Host"},title="Writer",contributors=new[]{new{name="Skyline",role="Composer"}}}}};
            if(url.AbsolutePath=="/album/902/tracks")return new{data=new[]{new{artist,title="Archive"}}};
            throw new Exception("Unexpected Deezer request: "+url);
        }
    }
}
