using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;
using TrackMatch;

static class SimilarArtistTests
{
    const string Source="Снеголист и тени", Blocked="Звонолесье", Stranger="Чужой витраж";
    const string WrongId="Песня тёзки", WrongCredit="Чужая запись", Station="/artist/701";
    static readonly string[] Local=["Внутри облака","Пустые мосты","Вечер за рекой"];
    static readonly string[] Peers=[Blocked,"Шелест маяков","Тихолуна","Окна метели","Полночный лён",
        "Синяя отмель","Солнцепись","Город росы","Сумеречный мел","Бархатный иней"];
    static readonly string[] Words=["воды","ночи","лета","льда","луны","ветра","моря","снега","света","соли","дождя","зари"];
    static Recommendation Song(string artist,string title)=>new(){Artist=artist,Title=title};
    static readonly Recommendation[] Previous=Peers.Skip(2).SelectMany(p=>Words.Take(4).Select(w=>Song(p,"След "+w))).ToArray();
    static readonly Recommendation[] Rated=[Song(Peers[2],"До весны"),Song(Peers[3],"Переход")];
    static readonly Recommendation[] Fresh=[Song(Peers[7],"Оттепель"),Song(Peers[8],"Крыши"),Song(Peers[9],"На воде")];
    static readonly Recommendation[] Extra=[Song(Peers[5],"Тёплая пристань"),Song(Peers[6],"Вдоль берега")];
    static string Mbid(int n)=>$"ba710000-0000-4000-8000-{n:D12}";
    enum Scenario { Blend, Deep, ListenBrainz, AppleFallback, Partial, Offline, Cancel }

    static string Snapshot(Store db)=>new {
        library=db.Library(false),votes=db.Votes(false),blocked=db.Blocklist(false),seen=db.Seen(false,true).Order(),
        history=db.History(false).Select(run=>new{run,result=db.GetRun(false,run.Id)})
    }.AsJson();

    public static async Task CheckAll(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"similar-artists-"+Guid.NewGuid());
        foreach(var scenario in Enum.GetValues<Scenario>())
        {
            var label=$"similar artists ({scenario}): ";
            var opt=new Options{Mode="artists",ArtistMode="blend",Artists=[Source],Deep=scenario!=Scenario.Blend,
                Count=20,NeverRepeat=true,HidePrevious=false,HideLibrary=true,RussianShare=100};
            var db=new Store(Path.Combine(folder,scenario.ToString()));
            db.Import(i=>i.Text(string.Join("\n",Local.Select(t=>Source+" — "+t)),"Облака"),default);
            db.Save(false,new Result(Previous,3,3,0,Previous.Length,"Прошлая подборка",100),opt);
            db.Rate(false,Rated[0],1);
            db.Rate(false,Rated[1],-1);
            db.Block(false,Blocked,true);
            using var stop=new CancellationTokenSource();
            var mock=new Handler(scenario,stop);
            using var http=new HttpClient(mock);
            async Task<Result> Find(Options options)
            {
                var before=Snapshot(db);
                try
                {
                    var engine=new Engine(db,new Catalog(db,http));
                    return await engine.Find(false,options,_=>{},stop.Token,new Random(43));
                }
                finally { check(Snapshot(db)==before,label+"Find preserves imports, votes, blocks and history"); }
            }
            void Verify(Result run)
            {
                var rows=run.Tracks.Concat(run.Alternates).ToArray();
                var known=db.Seen(false,true);
                known.UnionWith(db.Library(false).Select(t=>t.Key));
                known.UnionWith(db.Votes(false).Select(v=>v.Track.Key));
                check(run.Tracks.Length>0 && rows.DistinctBy(t=>t.Key).Count()==rows.Length &&
                    rows.All(t=>!known.Contains(t.Key) && !t.InLibrary && t.Artist!=Blocked && Peers.Contains(t.Artist)),
                    label+"unique unseen tracks outside the library, ratings and blacklist, including replacements");
                check(rows.All(t=>t.Title is not (WrongId or WrongCredit) && t.Title.Length>0 &&
                    t.Title.All(c=>c is >= 'А' and <= 'я' or 'Ё' or 'ё' or ' ')),
                    label+"reject namesakes with a different Deezer ID, wrong credits and non-Cyrillic titles");
                check(rows.All(t=>t.RelatedArtists.SequenceEqual([Source])) &&
                    run.Analysis is {ArtistSources:[{Name:Source,LocalTracks:3} source],Target:20} analysis &&
                    source.Recommendations==run.Tracks.Length && analysis.Returned==run.Tracks.Length && analysis.Deep==opt.Deep,
                    label+"preserve the selected artist as the sole source");
            }
            void Full(Result run)
            {
                Verify(run);
                check(run.Tracks.Length==20 && run.Tracks.Select(t=>t.Artist).Distinct().Count()>=4,
                    label+$"fill all 20 slots with varied peers (got {run.Tracks.Length})");
            }

            if(scenario==Scenario.Offline)
            {
                try { await Find(opt); throw new Exception("Accepted a search with all catalogs down"); }
                catch(UserMessage e)
                {
                    check(e.Message.Contains("каталог",StringComparison.OrdinalIgnoreCase),label+"report unavailable catalogs");
                }
                continue;
            }
            if(scenario==Scenario.Cancel)
            {
                try { await Find(opt); throw new Exception("Ignored cancellation during peer lookup"); }
                catch(OperationCanceledException) when(stop.IsCancellationRequested)
                {
                    check(mock.Count("/search/track")>0,label+"propagate cancellation during expansion");
                }
                continue;
            }
            if(scenario is Scenario.Blend or Scenario.Deep)
            {
                // Warm the ordinary station before the permanent exclusions leave only three tracks.
                await Find(opt with {Deep=false,NeverRepeat=false,Count=5});
                check(mock.Count(Station+"/radio","40")==1 && mock.Count("/search/track")==0,
                    label+"a plentiful unfiltered station needs no peer search");
                var first=await Find(opt);
                Full(first);
                check(first.Analysis is {FilteredLibrary:3,FilteredHistory:32,FilteredRatings:2,ExpandedPool:int added} &&
                    first.Pool-added==3,label+"only three of the 40 cached tracks survive before expansion");
                check(first.Tracks.Any(t=>t.Title.StartsWith("Грани ")) && mock.Count("/search/track","50")>0,
                    label+"use exact-ID Deezer search results when peer tops are empty");
                db.Save(false,first,opt);
                var next=await Find(opt);
                Full(next);
                check(!next.Tracks.Select(t=>t.Key).Intersect(first.Tracks.Select(t=>t.Key)).Any() &&
                    mock.Count(Station+"/radio","40")==1 && mock.Count(Station+"/radio","100")==1 &&
                    mock.Count(Station+"/related","12")==1 && mock.Calls.Where(u=>u.AbsolutePath=="/search/track")
                        .GroupBy(u=>HttpUtility.ParseQueryString(u.Query)["q"]).All(g=>g.Count()==1),
                    label+"Save excludes the first mix while new Catalog instances reuse both stations and peer searches");
                continue;
            }
            var result=await Find(opt);
            if(scenario==Scenario.Partial)
            {
                Verify(result);
                var expected=Fresh.Concat(Extra).Append(Song(Peers[1],"Грани "+Words[0])).Select(t=>t.Key).ToHashSet();
                check(expected.SetEquals(result.Tracks.Select(t=>t.Key)) && result.Notice.Contains("20") &&
                    result.Notice.Contains("каталог",StringComparison.OrdinalIgnoreCase),
                    label+"keep exactly the usable radio and peer tracks when other lookups fail");
                continue;
            }
            check(mock.Count("/search/artist")>0 && mock.Count("/acr-lookup/json")>0 && mock.Count("/similar-artists/json")>0 &&
                mock.Count("/recording-search/json")>0,label+"resolve the artist and search ListenBrainz when Deezer fails");
            Full(result);
            if(scenario==Scenario.AppleFallback)
            {
                check(result.Tracks.All(t=>t.Title.StartsWith("Цвет ")) && mock.Calls.Any(u=>u.Host=="itunes.apple.com" &&
                    Peers.Contains(HttpUtility.ParseQueryString(u.Query)["term"])),label+"Apple supplies missing peer recordings");
                continue;
            }
            check(result.Tracks.All(t=>t.Album=="Небосвод" && Guid.TryParse(t.Mbid,out _)),
                label+"keep recording MBIDs and release names from ListenBrainz alone");
            int requests=mock.Calls.Count(u=>u.Host=="labs.api.listenbrainz.org");
            Full(await Find(opt));
            check(mock.Calls.Count(u=>u.Host=="labs.api.listenbrainz.org")==requests,
                label+"cache successful Labs requests independently of Deezer failures");
        }
    }

    sealed class Handler(Scenario scenario,CancellationTokenSource stop) : HttpMessageHandler
    {
        public readonly ConcurrentQueue<Uri> Calls=new();
        public int Count(string path,string? limit=null)=>Calls.Count(u=>u.AbsolutePath==path &&
            (limit==null || HttpUtility.ParseQueryString(u.Query)["limit"]==limit));
        static HttpResponseMessage Reply(object data)=>new(){Content=new StringContent(data.AsJson(),System.Text.Encoding.UTF8,"application/json")};
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var url=request.RequestUri!;
            Calls.Enqueue(url);
            if(request.Headers.Contains("Authorization") || url.UserInfo!="")throw new Exception("Expected public catalog requests");
            bool labs=scenario is Scenario.ListenBrainz or Scenario.AppleFallback;
            if(scenario==Scenario.Offline || labs && url.Host=="api.deezer.com" ||
                scenario==Scenario.Partial && (url.Host=="itunes.apple.com" || url.AbsolutePath=="/acr-lookup/json"))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            var args=HttpUtility.ParseQueryString(url.Query);
            if(args["q"]==Blocked || args["term"]==Blocked)throw new Exception("Queried a blocked artist");
            switch(url.Host)
            {
                case "api.deezer.com":
                    if(request.Method!=HttpMethod.Get)throw new Exception("Expected a public Deezer GET");
                    return Reply(new{data=Deezer(url.AbsolutePath,args["q"]??"",args["limit"],ct)});
                case "itunes.apple.com":
                    var name=args["term"]??"";
                    var results=(!labs || scenario==Scenario.AppleFallback) && Peers.Contains(name) && args["entity"]=="song"
                        ? Words.Select(w=>new{artistName=name,trackName="Цвет "+w,collectionName="Палитра",kind="song"}).ToArray()
                        : [];
                    return Reply(new{resultCount=results.Length,results});
                case "labs.api.listenbrainz.org":
                    if(!labs || url.AbsolutePath is not ("/acr-lookup/json" or "/similar-artists/json" or "/recording-search/json"))
                        return Reply(Array.Empty<object>());
                    if(request.Method!=HttpMethod.Post || request.Content==null || url.Query!="")
                        throw new Exception("Expected a public Labs JSON POST: "+url.AbsolutePath);
                    var rows=(await request.Content.ReadAsStringAsync(ct)).Decode<JsonElement>().Items().ToArray();
                    if(rows.Length==0)throw new Exception("Expected a nonempty Labs query array");
                    return Reply(Labs(url.AbsolutePath,rows));
                case "api.listenbrainz.org": return Reply(new{});
                case "api.reccobeats.com": return Reply(new{content=Array.Empty<object>()});
                default: throw new Exception("Unexpected catalog: "+url.Host);
            }
        }

        static int Id(string name)=>name==Source?701:800+Array.IndexOf(Peers,name);
        static object TrackRow(Recommendation t,int? id=null)=>new{artist=new{name=t.Artist,id=id??Id(t.Artist)},
            title=t.Title,album=new{title="Отражения"}};
        object Deezer(string path,string q,string? limit,CancellationToken ct)
        {
            if(path=="/search/artist" && (q==Source || Peers.Contains(q)))return new[]{new{name=q,id=Id(q)}};
            if(path==Station+"/radio" && limit is "40" or "100")
            {
                var radio=Local.Select(t=>Song(Source,t)).Concat(Previous).Concat(Rated).Concat(Fresh);
                if(limit=="100")radio=radio.Concat(Extra).Append(Song(Blocked,"Ледоход")).Append(Song(Peers[1],"Mist"));
                return radio.Select(t=>TrackRow(t));
            }
            if(path==Station+"/related" && limit=="12")
                return (scenario==Scenario.Partial ? new[]{Peers[1],Peers[2]} : Peers).Select(name=>new{name,id=Id(name)});
            if(path!="/search/track")return Array.Empty<object>(); // Including every /top.
            if(limit!="50" || !Peers.Contains(q))throw new Exception("Expected a decoded peer name in q and limit=50");
            if(scenario==Scenario.Cancel)
            {
                stop.Cancel();
                ct.ThrowIfCancellationRequested();
            }
            var namesake=TrackRow(Song(q,WrongId),9999);
            if(scenario==Scenario.Partial && q==Peers[2])return new[]{namesake};
            var songs=Words.Take(scenario==Scenario.Partial?1:Words.Length).Select(w=>TrackRow(Song(q,"Грани "+w)));
            return songs.Prepend(TrackRow(Song(q,"Haze"))).Prepend(namesake);
        }

        object Labs(string path,JsonElement[] rows)
        {
            if(path=="/acr-lookup/json")
                return rows.Select((row,index)=>{
                    int song=Array.IndexOf(Local,row.Text("recording_name"));
                    if(row.Text("artist_credit_name")!=Source || song<0)throw new Exception("Expected imported seed metadata");
                    // Only the last recording has both the right credit and a single artist.
                    return new{index,recording_mbid=Mbid(20+song),artist_credit_name=song==0?Stranger:Source,
                        artist_mbids=song switch {0=>new[]{Mbid(2)},1=>new[]{Mbid(3),Mbid(4)},_=>new[]{Mbid(1)}}};
                }).Prepend(new{index=rows.Length,recording_mbid=Mbid(50),artist_credit_name=Source,artist_mbids=new[]{Mbid(5)}});
            if(path=="/similar-artists/json")
            {
                if(rows is not [var row] || string.IsNullOrWhiteSpace(row.Text("algorithm")) ||
                    !row.Get("artist_mbids").Items().Select(v=>v.GetString()).SequenceEqual([Mbid(1)]))
                    throw new Exception("Expected only the unambiguous artist MBID and a similarity algorithm");
                return Peers.Select((name,i)=>new{reference_mbid=Mbid(1),artist_mbid=Mbid(100+i),name,score=100-i})
                    .Prepend(new{reference_mbid=Mbid(2),artist_mbid=Mbid(99),name=Stranger,score=999});
            }
            if(rows.Any(r=>r.Text("query")==Blocked || !Peers.Contains(r.Text("query")) || r.EnumerateObject().Count()!=1))
                throw new Exception("Search only unblocked names from the requested reference artist");
            if(scenario==Scenario.AppleFallback)return Array.Empty<object>();
            return rows.SelectMany(r=>{
                string name=r.Text("query");
                int start=1000+Array.IndexOf(Peers,name)*100;
                return Words.Select((word,i)=>new{artist_credit_name=name,recording_name="Шёпот "+word,
                    recording_mbid=Mbid(start+i),release_name="Небосвод"})
                    .Prepend(new{artist_credit_name=Stranger,recording_name=WrongCredit,recording_mbid=Mbid(start+50),release_name="Небосвод"});
            });
        }
    }
}
