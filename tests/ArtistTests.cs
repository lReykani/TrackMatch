using TrackMatch;

static class ArtistTests
{
    public static async Task CheckAll(Store store,Action<bool,string> check)
    {
        var a=new Song{Artist="North",Title="Horizon",Isrc="USAAA2500001",Spotify="1111111111111111111111"};
        var b=new Song{Artist="North",Title="River"};
        var c=new Song{Artist="Other",Title="Duet",Info=new([],["South"],null)};
        var joint=new Song{Artist="North",Title="Together",Info=new([],["South"],null)};
        var options=new Options{ Mode="artists", Artists=["north", "South","NORTH"],Playlist="unused", Count=10 };
        var basis=Strategy.Basis([a,b,c,joint,new Song{Artist="Other",Title="Separate"}],options);
        check(basis.Pool.Count==4 && basis.Pool.Any(x=>x.Song==c) && basis.Pool.Count(x=>x.Song==joint)==1,"artists: main, guest and shared credit; ignore old playlist");
        var balanced=Strategy.Basis([a,b,c],options).Pool;
        check(balanced.Where(x=>x.Song.Artist=="North").Sum(x=>x.Weight)==balanced.Single(x=>x.Song==c).Weight,"artists: equal weight per artist");
        check(new Options().HideLibrary && """{"mode":"playlist"}""".Decode<Options>().HideLibrary,"artists: legacy settings default to hiding library");
        string[] twenty=["North","South",..Enumerable.Range(3,18).Select(i=>"Artist"+i)];
        check(new ArtistSearch([], [..twenty,"NORTH"]).Sources.Length==20,"artists: a duplicate does not exceed the 20-artist limit");
        foreach(var invalid in new[]{Array.Empty<string>(),new[]{" ","."},twenty.Append("Artist21").ToArray()})
        {
            try{Strategy.Basis([a],options with{Artists=invalid});throw new Exception("accepted invalid artist list");}
            catch(UserMessage){}
        }
        check(true,"artists: reject an empty list or 21 distinct names");
        var index=new RecordingIndex([a,c,new Song{Artist="Кино",Title="Игра"}]);
        check(index.Contains(new Track{Isrc=a.Isrc.ToLowerInvariant()}) && index.Contains(new Track{Spotify=a.Spotify}),"artists: ISRC and Spotify identity");
        check(index.Contains(new Track{Artist="Kino",Title="Игра"}) && index.Contains(new Track{Artist="North feat. Other",Title="Horizon (2026 Remaster)"})
            && index.Contains(new Track{Artist="South",Title="Duet"}) && !index.Contains(new Track{Artist="Unknown",Title="Horizon"})
            && !index.Contains(new Track{Artist="North",Title="Horizon (Live)"}),"artists: normalized credits and title, different artists and live recordings");
        var handler=new ArtistHandler();
        using var http=new HttpClient(handler);
        var catalog=new Catalog(store,http);
        var engine=new Engine(store,catalog);
        var token=CancellationToken.None;
        check((await catalog.SearchArtists("North",token)).SequenceEqual(["North"]),"artists: explicit catalog search");
        store.Import(i=>i.Text("Track URI,Artist,Track Name\nspotify:track:1111111111111111111111,North,Horizon\n,North,River\n,Other;South,Duet\n,Other,Local"),token);
        store.Rate(false,new Recommendation{Artist="Shared",Title="Skipped"},-1);
        var result=await engine.Find(false,options,_=>{},token,new Random(22));
        check(handler.Artists.SetEquals([1,2]) && result.Analysis!.ArtistSources is {Length:2} && result.Analysis.ArtistSources.All(x=>x.Recommendations>=4),
            "artists: query exactly the requested stations, balance a joint mix");
        check(result.Tracks.Length==10 && result.Tracks.All(t=>t.Title is not ("Horizon" or "Renamed" or "Local" or "Skipped") && !t.InLibrary)
            && result.Analysis!.FilteredLibrary==3,"artists: exclusions before ranking and after Spotify ID lookup");
        check(result.Tracks.Count(t=>t.Title=="Common")==1 && result.Tracks.Single(t=>t.Title=="Common").RelatedArtists.Length==2,"artists: one result can match two sources");
        var allow=options with{Artists=["North"],HideLibrary=false,Count=20};
        var visible=await engine.Find(false,allow,_=>{},token,new Random(22));
        check(visible.Tracks.Any(t=>t.InLibrary && t.Artist=="North") && visible.Tracks.All(t=>t.Title!="Skipped" && t.RelatedArtists.SequenceEqual(["North"])),"artists: allow owned songs, preserve negative feedback");
        store.Save(false,visible,allow);
        check(!store.Settings(false).HideLibrary && store.Settings(false).Artists.SequenceEqual(["North"]) &&
            store.GetRun(false)!.Analysis!.ArtistSources!.Single().Name=="North","artists: persist selected names, filter and history");
        var unseen=await engine.Find(false,options,_=>{},token,new Random(22));
        check(!unseen.Tracks.Select(t=>t.Key).Intersect(visible.Tracks.Select(t=>t.Key)).Any(),"artists: respect prior searches independently");
        store.Clear();
        var external=await engine.Find(false,allow,_=>{},token,new Random(22));
        check(external.Tracks.Any(t=>t.Artist!="North") && store.IsEmpty() && external.Analysis!.ArtistSources!.Single().LocalTracks==0,"artists: catalog alone without importing or modifying the library");
        store.Clear();
        handler.Artists.Clear();
        var full=options with {Artists=twenty,Count=20};
        var mix=await engine.Find(false,full,_=>{},token,new Random(22));
        store.Save(false,mix,full);
        check(handler.Artists.SetEquals(Enumerable.Range(1,20)) && mix.Analysis!.ArtistSources is {Length:20} &&
            mix.Analysis.ArtistSources.All(s=>s.Recommendations>0) && store.Settings(false).Artists.SequenceEqual(twenty),
            "artists: use all 20 stations in one mix and restore the full selection");
        var large=await engine.Find(false,full with {Count=100,HidePrevious=false},_=>{},token,new Random(16));
        check(large.Tracks.Length==100 && large.Tracks.DistinctBy(t=>t.Key).Count()==100 &&
            large.Analysis!.ArtistSources!.All(a=>a.Recommendations>0),"100 recommendations with all selected artists");
        store.Clear();
        var pair=options with {Artists=["North","South"],HidePrevious=false,Weights=[75,25]};
        var weighted=await engine.Find(false,pair,_=>{},token,new Random(7));
        check(weighted.Analysis!.ArtistSources![0].Share==.75 &&
            weighted.Analysis.ArtistSources[0].Recommendations>weighted.Analysis.ArtistSources[1].Recommendations,
            "weights affect final ranking, not only the profile");
        var combo=await engine.Find(false,pair with {ArtistMode="intersection"},_=>{},token,new Random(7));
        check(combo.Analysis!.Shared>0 && combo.Tracks[0].RelatedArtists.Length==2,"intersection prioritizes shared songs");
        var solo=pair with {Artists=["North"],ArtistMode="intersection",Weights=[75]};
        var single=await engine.Find(false,solo,_=>{},token,new Random(7));
        var standard=await engine.Find(false,solo with {ArtistMode="blend"},_=>{},token,new Random(7));
        check(single.Tracks.Length==10 && single.Tracks.AsJson()==standard.Tracks.AsJson() &&
            single.Analysis!.ArtistSources is [{ Name:"North",Share:1,Recommendations:10 }] && single.Analysis.Shared==0 &&
            !single.Label.Contains("Пересечение") && !single.Notice.Contains("Общих совпадений"),
            "artists: single selection in intersection returns ordinary similar songs without imports");
        var duplicate=await engine.Find(false,solo with {Artists=["North"," NORTH "]},_=>{},token,new Random(7));
        check(duplicate.Tracks.AsJson()==single.Tracks.AsJson() && duplicate.Label==single.Label,
            "artists: decide whether to intersect after deduplicating names");
        var preset=store.Preset(false,"Один",solo).Single().Options;
        var again=await engine.Find(false,preset,_=>{},token,new Random(7));
        check(again.Tracks.AsJson()==single.Tracks.AsJson() && preset.ArtistMode=="intersection",
            "artists: single-artist preset can be run again without losing the chosen strategy");
        store.Preset(false,"Один",null);
        store.Save(false,weighted,pair);
        var id=store.History(false).Single().Id;
        var originalSnapshot=store.LatestForEdit(false,id);
        var before=weighted.Tracks[0];
        var changed=await engine.Replace(false,id,before.Key,_=>{},token);
        check(changed.Tracks[0].Key!=before.Key && changed.Tracks.Skip(1).Select(t=>t.Key).SequenceEqual(weighted.Tracks.Skip(1).Select(t=>t.Key))
            && store.History(false).Single().Id==id && store.GetRun(false)!.Tracks[0].Key==changed.Tracks[0].Key &&
            store.Seen(false,true).Contains(before.Key) && store.Seen(false,true).Contains(changed.Tracks[0].Key),
            "replace one track in place, remember both versions");
        var added=changed.Tracks[0];
        check(store.GetRun(false)!.Replaced.Single().Track.AsJson()==before.AsJson() && store.Seen(false).Contains(before.Key),
            "replacement history remembers the full recommendation and excludes it from short history");
        try{store.UpdateLatest(false,id,originalSnapshot.Raw,weighted,before);throw new Exception("overwrote another window");}
        catch(UserMessage){check(store.GetRun(false)!.Tracks[0].Key==added.Key,"stale edits cannot overwrite a replacement");}
        try{engine.Restore(false,id,changed.Tracks[1].Key,before.Key,token);throw new Exception("restored to another slot");}
        catch(UserMessage){check(store.GetRun(false)!.Tracks[0].Key==added.Key,"reject a restore in the wrong slot");}
        using(var aborted=new CancellationTokenSource())
        {
            aborted.Cancel();
            try{engine.Restore(false,id,added.Key,before.Key,aborted.Token);throw new Exception("cancelled restore");}
            catch(OperationCanceledException){check(store.GetRun(false)!.Tracks[0].Key==added.Key,"cancelled restore keeps the current track");}
        }
        var restored=new Engine(store).Restore(false,id,added.Key,before.Key,token);
        check(restored.Tracks.AsJson()==weighted.Tracks.AsJson() && restored.Replaced.Single().Track.Key==added.Key &&
            restored.Analysis!.ArtistSources.AsJson()==weighted.Analysis!.ArtistSources.AsJson() &&
            store.Seen(false).Contains(added.Key) && store.History(false).Single().Id==id,
            "restore offline with original metadata, status and order; the alternative stays available");
        var another=await engine.Replace(false,id,before.Key,_=>{},token);
        check(another.Tracks[0].Key!=added.Key && another.Replaced.Length==2 &&
            engine.Restore(false,id,another.Tracks[0].Key,added.Key,token).Tracks[0].Key==added.Key,
            "new swaps exclude both recordings and can restore an earlier choice");
        var blockedName=changed.Tracks[0].Artist;
        store.Block(false,blockedName,true);
        var filtered=await engine.Find(false,pair,_=>{},token,new Random(7));
        check(filtered.Tracks.All(t=>t.Artist!=blockedName),"blacklist enforced while previous searches are allowed");
        store.Block(false,blockedName,false);
        var similar=await engine.Find(false,pair with {Mode="similar",Reference=new Recommendation{Artist="North",Title="Horizon"}},_=>{},token,new Random(7));
        check(similar.Basis==1 && similar.Tracks.All(t=>t.Title!="Horizon"),"more like this works without imports and excludes the reference");
        for(int i=0;i<62;i++)
            store.Save(false,new Result([new Recommendation{Artist="Demo",Title="Old "+i}],1,1,1,1,"Sample",i),pair);
        check(store.History(false).Count==60 && !store.Seen(false).Contains(before.Key) && store.Seen(false,true).Contains(before.Key),
            "never-repeat survives the 60-run history cap");
        try{engine.Restore(false,id,added.Key,before.Key,token);throw new Exception("restored into an archived run");}
        catch(UserMessage){check(store.GetRun(false)!.Label=="Sample","old replacements cannot change another run");}
        var unique=await engine.Find(false,pair with {NeverRepeat=true},_=>{},token,new Random(7));
        check(unique.Tracks.All(t=>!weighted.Tracks.Any(x=>t.Key==x.Key)),"never-repeat excludes retired results");
        var last=store.GetRun(false)!.Time;
        using var cancel=new CancellationTokenSource();
        cancel.Cancel();
        try{await engine.Find(false,pair with {Deep=true},_=>{},cancel.Token);throw new Exception("accepted cancelled search");}
        catch(OperationCanceledException){check(store.GetRun(false)!.Time==last,"cancelled deep search preserves the previous result");}
        store.Clear();
    }

    sealed class ArtistHandler : HttpMessageHandler
    {
        public HashSet<int> Artists {get;}=[];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
        {
            var url=req.RequestUri!;
            var json="[]";
            if(url.Host=="api.deezer.com")
            {
                var query=url.Query.Split("q=").Last().ToLowerInvariant();
                var id=url.AbsolutePath=="/search/artist"
                    ? query switch {"north"=>1,"south"=>2,_=>int.Parse(query["artist".Length..])}
                    : int.Parse(url.Segments[2].TrimEnd('/'));
                var name=id switch {1=>"North",2=>"South",_=>"Artist"+id};
                if(url.AbsolutePath=="/search/artist")json=new{data=new[]{new{name,id}}}.AsJson();
                else if(url.AbsolutePath.EndsWith("/related"))json="""{"data":[]}""";
                else if(url.AbsolutePath==$"/artist/{id}/radio")
                {
                    lock(Artists)Artists.Add(id);
                    var rows=new List<(string,string)>{(name,id==1?"Horizon":"Fresh"),("Shared","Common"),("Other","Local"),("Reissue","Renamed"),("Shared","Skipped")};
                    rows.AddRange(Enumerable.Range(1,12).Select(i=>(name+i,"Song "+i)));
                    json=new{data=rows.Select(r=>new{artist=new{name=r.Item1},title=r.Item2,album=new{title="Collection"}})}.AsJson();
                }
                else throw new Exception("Unexpected artist request: "+url);
            }
            else if(url.AbsolutePath.Contains("spotify-id-from-metadata"))
                json="""[{"artist_name":"Reissue","track_name":"Renamed","spotify_track_ids":["1111111111111111111111"]}]""";
            else if(url.Host=="api.reccobeats.com" && url.AbsolutePath=="/v1/audio-features")json="""{"content":[]}""";
            else if(url.Host!="labs.api.listenbrainz.org")throw new Exception("Unexpected external request: "+url);
            return Task.FromResult(new HttpResponseMessage{Content=new StringContent(json)});
        }
    }
}
