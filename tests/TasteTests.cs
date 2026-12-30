using System.Text.Json;
using Microsoft.Data.Sqlite;
using TrackMatch;

static class TasteTests
{
    static readonly AudioProfile Fast=new(156,.9,.7,.8,.02,.03,.08);
    static readonly AudioProfile Slow=new(90,.2,.2,.1,.9,.8,.04);

    static void Feedback(Action<bool,string> check)
    {
        var like=new Recommendation{Artist="Up",Title="First",Audio=Fast,
            Sources=["good","both","both"],Tags=["bright","shared","shared"]};
        var dislike=new Recommendation{Artist="Down",Title="Second",Audio=Slow,
            Sources=["bad","both"],Tags=["dark","shared"]};
        var ignored=new Recommendation{Artist="Other",Title="Third",Audio=Fast,Sources=["unused"],Tags=["unused"]};
        var negative=new Vote(dislike,-1,2);
        var taste=new TasteProfile([], [new(like,1,1),negative,new(ignored,2,3),new(ignored,0,4),new(ignored,-2,5)]);
        check(taste.Artists.Count==2 && taste.Artists["up"]==1 && taste.Artists["down"]==-1 &&
            taste.Sources.Count==3 && taste.Sources["good"]>0 && taste.Sources["bad"]<0 && taste.Sources["both"]==0 &&
            taste.Tags.Count==3 && taste.Tags["bright"]>0 && taste.Tags["dark"]<0 && taste.Tags["shared"]==0,
            "taste: only explicit ratings count and duplicate tags or sources vote once");
        var near=taste.Sound(Fast with {Tempo=158});
        check(taste.SoundRatings==2 && near.Points>0 && near.Favorite==like &&
            taste.Sound(Slow) is (<0,null) && taste.Sound(null)==(0,null),
            "taste: similar sound identifies the favorite; dislikes and missing audio give no positive explanation");
        var conflict=new TasteProfile([], [new(like,1,1),new(ignored,-1,2),new(new Recommendation{Artist="Old",Title="Bare"},1,3)]);
        check(conflict.SoundRatings==2 && conflict.Sound(Fast)==(0,null) &&
            new TasteProfile([], [new(like,1,1)]).Sound(Slow)==(0,null),
            "taste: conflicting examples cancel, missing and distant examples add no sound preference");
        SoundFilters.Describe(dislike);
        foreach(var reason in Discovery.Feedback)
        {
            var specific=negative with {Reasons=[reason]};
            var profile=new TasteProfile([], [specific]);
            check(profile.SoundRatings==0 && profile.Sound(Slow)==(0,null) && Discovery.ReasonPenalty(dislike,[specific])>0,
                "taste: targeted penalty without learning a second sound penalty for "+reason);
        }
    }

    static void Familiarity(Action<bool,string> check)
    {
        Song[] songs=[new(){Artist="Local!",Title="Saved",Lists={["List"]=1}},
            new(){Artist="Played",Title="Heard",Plays=1},new(){Artist="Skipped",Title="Skip",Skips=8},
            new(){Artist="Unknown",Title="Missing",Plays=5,Unidentified=true}];
        static IEnumerable<Vote> Group(string artist,int likes,int total)=>Enumerable.Range(0,total)
            .Select(i=>new Vote(new Recommendation{Artist=artist,Title="Track "+i},i<likes?1:-1,i));
        var equal=new TasteProfile(songs, [..Group("Local",6,12),..Group("New",2,4)]);
        var sparse=new TasteProfile(songs, [..Group("Local",3,3),..Group("New",0,4)]);
        check(equal.Familiarity("local",.4)==0 && sparse.Familiarity("local",.4)==0,
            "taste: equal like rates with unequal exposure and sparse evidence give no familiarity bonus");
        var preferKnown=new TasteProfile(songs, [..Group("Local",3,4),..Group("New",1,4)]);
        var reverse=new TasteProfile(songs, [..Group("Local",1,4),..Group("New",3,4)]);
        var bonus=preferKnown.Familiarity("local",.4);
        check(bonus>0 && Math.Abs(reverse.Familiarity("local",.4)+bonus)<1e-9 &&
            preferKnown.Familiarity("played",.4)==bonus && preferKnown.Familiarity("new",.4)==0 &&
            preferKnown.Familiarity("skipped",.4)==0 && preferKnown.Familiarity("unknown",.4)==0,
            "taste: reversing preferences reverses the adjustment for saved or played artists only");
        var neutral=new TasteProfile(songs, [..Group("Local",3,4),..Group("New",1,4),
            ..Group("Local",0,30).Select(v=>v with {Value=2})]);
        check(neutral.Familiarity("local",.4)==bonus && preferKnown.Familiarity("local",.8)>0 &&
            preferKnown.Familiarity("local",.8)<bonus && preferKnown.Familiarity("local",1)==0,
            "taste: already-known marks are neutral and maximum variety suppresses familiarity");
    }

    static void Sources(Action<bool,string> check)
    {
        var options=new Options{RussianShare=25};
        var pool=Enumerable.Range(0,1000).Select(i=>new Seed(new Song{Artist="Band "+i,
            Title=(i%2==0?"Песня ":"Song ")+i,Info=new([],[],Fast)},1)).ToList();
        var slow=new Seed(new Song{Artist="Quiet",Title="Calm",Info=new([],[],Slow)},1);
        var bare=new Seed(new Song{Artist="Bare",Title="Legacy"},1);
        pool.AddRange([slow,bare]);
        var profile=new MusicProfile(pool,options);
        var single=new MusicProfile([slow],options);
        check(single.SoundPoints(.5,true)>0 && single.SoundPoints(.05,true)<0 &&
            single.SoundPoints(.5,true)>profile.SoundPoints(.5,false) && single.SoundPoints(1,true)<=18,
            "sound: a good single-track match beats missing metadata, a poor match does not");
        var global=profile.SoundMatch(Fast);
        var linked=profile.SoundMatch(Fast,slow,profile.Artists["band0"]);
        var station=profile.SoundMatch(Fast,station:profile.Artists["quiet"]);
        check(global.Fit>.99 && linked.Fit<profile.SoundMatch(Fast,pool[0]).Fit &&
            station.Fit<profile.SoundMatch(Fast,station:profile.Artists["band0"]).Fit &&
            linked.Closest==global.Closest && profile.SoundMatch(Fast,bare).Fit==global.Fit,
            "sound: a large pool of perfect neighbors cannot hide a mismatch to the linked song or station");

        // Pick successful sources outside the control draw, one in each language.
        var baseline=profile.LookupTracks(options,new Random(7),40);
        var proven=pool.Except(baseline).GroupBy(s=>MusicProfile.Russian(s.Song)).Select(g=>g.First()).ToArray();
        var rated=new Recommendation{Artist="Result",Title="Success",Sources=[..proven.Select(s=>s.Song.Key),"outside"]};
        var taste=new TasteProfile([], [new(rated,1,1)]);
        var sample=profile.LookupTracks(options,new Random(7),40,taste.Sources);
        check(proven.Length==2 && proven.All(sample.Contains) && sample.Distinct().Count()==40 && sample.Length==40 &&
            !sample.Except(pool).Any() && sample.Count(s=>MusicProfile.Russian(s.Song))==10,
            "taste: successful sources enter a representative sample within the selected pool and Cyrillic quota");
        var negative=new TasteProfile([], [new(rated,-1,1)]);
        check(profile.LookupTracks(options,new Random(7),40,negative.Sources).SequenceEqual(baseline),
            "taste: unsuccessful sources receive no reserved places");
    }

    static string Spotify(int n)=>n.ToString("D22");
    static string Mbid(int n)=>$"00000000-0000-0000-0000-{n:D12}";

    public static async Task CheckAll(string root,Action<bool,string> check)
    {
        Feedback(check);
        Familiarity(check);
        Sources(check);
        var folder=Path.Combine(root,"likes");
        var db=new Store(folder);
        var fake=new LikesHandler();
        using var http=new HttpClient(fake);
        var radio=new Catalog(db,http);
        var alias=new Recommendation{Artist="Source",Title="Other edition",Mbid=Mbid(32),Spotify=Spotify(32)};
        var unrelated=new Recommendation{Artist="Another",Title="Unrelated",Mbid=Mbid(33),Spotify=Spotify(33)};
        var features=new Dictionary<string,AudioProfile>{{Spotify(34),Slow}};
        await radio.OtherEditions([alias,unrelated],new(){{Mbid(32),[Spotify(35)]}},features,default);
        check(features[Spotify(32)]==Fast && !features.ContainsKey(Spotify(33)) && alias.Spotify==Spotify(32),
            "sound: an alternate release of the same recording fills missing features without changing the link");
        var duplicate=new Recommendation{Artist="Source",Title="Reissue",Spotify=Spotify(30),Isrc="AA1112223344"};
        var originalEdition=new Recommendation{Artist="Source",Title="Original",Spotify=Spotify(31),Isrc="aa1112223344"};
        check(Strategy.Basis([],new Options{Mode="likes"},[new(duplicate,1,20),new(originalEdition,1,19)]).Pool.Count==1,
            "likes: deduplicate by ISRC even with different Spotify releases");
        check(new RecordingIndex([alias]).Contains(new Recommendation{Artist="Band",Title="Alternate title",Mbid=Mbid(32)}),
            "likes: a voted recording cannot reappear under a different name with the same MBID");
        var exact=new Recommendation{Artist="A",Title="Saved",Spotify=Spotify(6)};
        var conflict=new Recommendation{Artist="A",Title="Saved",Isrc="AA1112223344"};
        var ambiguous=new Recommendation{Artist="A",Title="Different"};
        var byIsrc=new Recommendation{Artist="Alt",Title="Name",Isrc="gb0121234567"};
        var live=new Recommendation{Artist="A",Title="Saved (Live)"};
        TasteProfile.MatchLocal([new(){Artist="A",Title="saved",Spotify=Spotify(8),Isrc="GB0121234567",Info=new([],[],Fast)},
            new(){Artist="A",Title="Different",Info=new([],[],Fast)},new(){Artist="A",Title="Different",Info=new([],[],Slow)}],
            [exact,conflict,ambiguous,byIsrc,live],null);
        check(exact.Audio==Fast && byIsrc.Audio==Fast && conflict.Audio==null && ambiguous.Audio==null && live.Audio==null,
            "likes: local legacy features require precise IDs or unambiguous artist and title without a conflicting ISRC");
        fake.Calls=0;
        Task<Result> Find(Options o)=>new Engine(db,new Catalog(db,http)).Find(false,o,_=>{},default,new Random(31),
            exclude:[new Track{Artist="Omit",Title="Excluded"}]);
        var removed=new Recommendation{Artist="Removed",Title="Former"};
        db.Rate(false,removed,1);
        db.Preset(false,"Rotation",new Options{Mode="likes",Count=5,Variety=0,Selected=[removed.Key],Reference=removed});
        db.Rate(false,removed,0);
        db.Rate(true,removed,1);
        db.Rate(false,new Recommendation{Artist="Down",Title="Rejected",Spotify=Spotify(20),Mbid=Mbid(20)},-1,["voice"]);
        db.Rate(false,new Recommendation{Artist="Known",Title="Familiar",Spotify=Spotify(21)},2);
        db.Rate(false,new Recommendation{Artist="Missing",Title="Incomplete",Unidentified=true},1);
        db.Rate(false,new Recommendation{Artist="Muted",Title="Blocked"},1);
        db.Rate(false,new Recommendation{Artist="Pair",Title="Duet",Credits=["Muted"]},1);
        db.Block(false,"MUTED",true);
        try { db.Rate(false,removed,3); throw new Exception("Accepted an invalid vote"); }
        catch(UserMessage) {}
        try { await Find(db.Presets(false).Single().Options); throw new Exception("Searched without eligible likes"); }
        catch(UserMessage e)
        {
            check(fake.Calls==0 && e.Message.Contains("избранное",StringComparison.OrdinalIgnoreCase) &&
                db.Votes(false).All(v=>v.Track.Key!=removed.Key),
                "likes: reject empty selection locally after unrating, excluding demo, dislikes, known, incomplete and blocked credits");
        }

        // Old rows lack audio, dislike reasons, alternate tracks and the sound rating count.
        var oldVote=new {track=new {artist="Anchor",title="First",mbid=Mbid(1),spotify=Spotify(1),
            credits=new[]{"Guest"}},value=1,time=11}.AsJson();
        const string history="""
            {"tracks":[{"artist":"Past","title":"Seen","score":71}],"basis":1,"used":1,"found":1,
             "pool":1,"label":"Old","time":10,"analysis":{"artists":1,"ratings":0}}
            """;
        var anchor=oldVote.Decode<Vote>().Track;
        using(var connection=new SqliteConnection(new SqliteConnectionStringBuilder{
            DataSource=Path.Combine(folder,"library.db"),Pooling=false}.ToString()))
        {
            connection.Open();
            connection.Exec("INSERT INTO votes VALUES (0,$0,11,$1)",anchor.Key,oldVote);
            connection.Exec("INSERT INTO runs(demo,time,label,count,json) VALUES (0,10,'Old',1,$0)",history);
        }
        db=new Store(folder);
        var bare=new Recommendation{Artist="Archive",Title="Bare",Spotify=Spotify(2),Tags=["rock"]};
        db.Rate(false,bare,1);
        var options=db.Presets(false).Single().Options;
        var votes=db.Votes(false);
        var original=votes.AsJson();
        var basis=Strategy.Basis([],options,votes,db.Blocklist(false).Select(Catalog.SoundKey).ToHashSet()).Pool;
        check(options is {Mode:"likes",Selected.Length:0,Reference:null} && basis.Count==2 &&
            basis.Single(s=>s.Song.Key==anchor.Key).Mbid==Mbid(1) && basis.Any(s=>s.Song.Key==bare.Key) &&
            basis.All(s=>s.Song.Info?.Audio==null) && db.GetRun(false) is {Analysis.SoundRatings:null,Alternates.Length:0},
            "likes: a saved preset uses current positive votes and reads legacy history without sound fields");
        var result=await Find(options);
        var near=result.Tracks.Single(t=>t.Title=="Near");
        check(result is {Basis:2,Used:2,Found:2,Analysis:{WithAudio:1,WithGenres:1,SoundRatings:1,FinalAudio:3}} &&
            near.Audio==Fast && near.Sources.SequenceEqual([bare.Key,anchor.Key]),
            "likes: reuse a saved MBID, match partial audio by Spotify ID and retain a source with no audio");
        check(result.Tracks.Select(t=>t.Title).Order(StringComparer.Ordinal).SequenceEqual(["Near","Open","Return","Solo","With (feat. Archive)"]) &&
            result.Alternates.Length==0,
            "likes: exclude votes, blocked artists and guests, history, explicit omissions and reissues resolved by ID");
        var fresh=await Find(options with {NewArtists=true});
        check(fresh.Tracks.Select(t=>t.Title).Order(StringComparer.Ordinal).SequenceEqual(["Near","Open"]) && fresh.Alternates.Length==0,
            "likes: new artists excludes main and guest performers of favorites, including features on candidates");

        // Same source and no genre advantage for either song. Only Solo resembles the rejection.
        var rejection=new Recommendation{Artist="Unrelated",Title="Different",Audio=Slow};
        db.Rate(false,rejection,-1);
        var adjusted=await Find(options);
        static int Position(Result r,string title)=>Array.FindIndex(r.Tracks,t=>t.Title==title);
        static IEnumerable<(string,int)> Scores(Result r)=>r.Tracks.OrderBy(t=>t.Key).Select(t=>(t.Key,t.Score));
        const string duet="With (feat. Archive)";
        check(Scores(result).SequenceEqual(Scores(adjusted)) && adjusted.Analysis!.SoundRatings==2,
            "likes: adding an unrelated sound rating preserves displayed similarity percentages");
        check(Position(result,"Solo")<Position(result,duet) && Position(adjusted,"Solo")>Position(adjusted,duet),
            "likes: a dislike moves the similar-sounding song below a close competitor");
        db.Rate(false,rejection,0);
        check((await Find(options)).Tracks.AsJson()==result.Tracks.AsJson(),
            "likes: removing a dislike restores the original order and explanations");
        check(db.IsEmpty() && db.Votes(false).AsJson()==original && db.LatestForEdit(false,db.History(false).Single().Id).Raw==history,
            "likes: discovery and audio enrichment leave the library, stored ratings and original history unchanged");
    }

    sealed class LikesHandler : HttpMessageHandler
    {
        public int Calls;
        static HttpResponseMessage Reply(object data)=>new(){Content=new StringContent(data.AsJson())};
        static object Audio(int id,AudioProfile a)=>new{href="https://open.spotify.com/track/"+Spotify(id),
            a.Tempo,a.Energy,a.Danceability,a.Valence,a.Acousticness,a.Instrumentalness,a.Speechiness};
        static object Row(int n,string artist,string title,int source=1)=>new{reference_mbid=Mbid(source),
            artist_credit_name=artist,recording_name=title,recording_mbid=Mbid(n),score=100-n};

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var url=req.RequestUri!;
            if(url.Scheme!="https" || req.Headers.Any())throw new Exception("Unexpected catalog headers");
            if(req.Method==HttpMethod.Get && req.Content==null)
            {
                if(url.Host=="api.reccobeats.com" && url.AbsolutePath=="/v1/audio-features")
                {
                    if(url.Query=="?ids="+Spotify(35))return Reply(new{content=new[]{Audio(33,Slow),Audio(35,Fast)}});
                    if(url.Query==$"?ids={Spotify(1)},{Spotify(2)}")return Reply(new{content=new[]{Audio(4,Slow),Audio(1,Fast)}});
                    if(url.Query=="?ids="+Spotify(2))return Reply(new{content=Array.Empty<object>()});
                    if(url.Query==$"?ids={Spotify(1)},{Spotify(3)}")return Reply(new{content=new[]{Audio(3,Fast)}});
                    if(url.Query==$"?ids={Spotify(1)},{Spotify(3)},{Spotify(6)},{Spotify(7)}")
                        return Reply(new{content=new[]{Audio(7,Slow with {Speechiness=.9}),Audio(6,Slow),Audio(3,Fast)}});
                }
                foreach(var artist in new[]{"Anchor","Archive","Guest"})
                {
                    if(url.AbsoluteUri=="https://api.deezer.com/search/artist?limit=8&q="+artist)return Reply(new{data=Array.Empty<object>()});
                    if(url.AbsoluteUri==$"https://itunes.apple.com/search?term={artist}&entity=song&limit=50&country=US")
                        return Reply(new{results=Array.Empty<object>()});
                }
            }
            // Whitelist the payloads as well as the URLs. No private rating, reason or rejected recording is a lookup.
            if(req.Method==HttpMethod.Post && url.Host=="labs.api.listenbrainz.org" && url.Query=="" && req.Content!=null)
            {
                var body=await req.Content.ReadAsStringAsync(ct);
                if(url.AbsolutePath=="/acr-lookup/json" && body=="""[{"artist_credit_name":"Archive","recording_name":"Bare"}]""")
                    return Reply(new[]{new{index=0,recording_mbid=Mbid(2)}});
                var rows=body.Decode<JsonElement>().Items().ToArray();
                if(url.AbsolutePath=="/similar-recordings/json" && rows is [var query] && query.EnumerateObject().Count()==2 &&
                    query.Text("algorithm").StartsWith("session_based_days_") &&
                    query.Get("recording_mbids").Items().Select(x=>x.GetString()).Order().SequenceEqual([Mbid(1),Mbid(2)]))
                    return Reply(new[]{
                        Row(3,"Fresh","Near",2),Row(4,"Peer","Open"),Row(5,"Anchor","Return"),Row(6,"Guest","Solo"),
                        Row(7,"Host","With (feat. Archive)"),Row(8,"Alias","Reissue"),Row(9,"Anchor","First"),
                        Row(10,"Muted","Blocked candidate"),Row(11,"Joint","Song (feat. Muted)"),Row(12,"Past","Seen"),
                        Row(13,"Omit","Excluded"),Row(20,"Down","Rejected"),Row(21,"Known","Familiar")
                    });
                if(rows.Length>0 && rows.All(r=>r.EnumerateObject().Count()==1 &&
                    Enumerable.Range(1,8).Select(Mbid).Contains(r.Text("recording_mbid"))))
                {
                    if(url.AbsolutePath=="/bulk-tag-lookup/json")return Reply(Array.Empty<object>());
                    if(url.AbsolutePath=="/spotify-id-from-mbid/json")
                        return Reply(new[]{3,6,7,8}.Where(n=>rows.Any(r=>r.Text("recording_mbid")==Mbid(n)))
                            .Select(n=>new{recording_mbid=Mbid(n),spotify_track_ids=new[]{Spotify(n==8?1:n)}}));
                }
            }
            throw new Exception("Unexpected lookup or private data in catalog request");
        }
    }
}
