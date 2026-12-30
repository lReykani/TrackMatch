using TrackMatch;

static class DiscoveryTests
{
    public static void CheckAll(Store db,Action<bool,string> check)
    {
        var t=new Recommendation {Artist="North",Title="First",Credits=["Guest"],Tags=["metal","female vocals"],
            Release=new DateOnly(2026,5,25),Fans=10000,Audio=new(151,.92,.3,.21,.03,.01,.08)};
        var day=new DateOnly(2026,5,31);
        var filter=new SoundFilters{Energy=3,Mood=1,Aggression=3,Heavy=3,MinBpm=150,MaxBpm=160,Popularity=1,Voice="female",Days=7};
        SoundFilters.Describe(t);
        check(filter.Allows(t,day) && !filter.Allows(t,day.AddDays(1)) && !filter.Allows(t,day.AddDays(-7)),
            "combined sound, vocal, fans and inclusive release dates, excluding future releases");
        check(!(filter with {Voice="male"}).Allows(t,day) && !(filter with{MinBpm=152}).Allows(t,day) &&
            !(filter with{Popularity=2}).Allows(t,day) && !(filter with {Heavy=1}).Allows(t,day),"independent strict filters");
        var unknown=new Recommendation();
        check(new SoundFilters().Allows(unknown,day) && !filter.Allows(unknown,day) &&
            !new SoundFilters{Days=30}.Allows(unknown,day) && !new SoundFilters{Voice="female"}.Allows(unknown,day),
            "missing metadata never matches explicit filters");
        check(new[]{7,30,90}.All(days=>{
            var window=new SoundFilters{Days=days};
            return window.Allows(t,t.Release!.Value.AddDays(days-1)) && !window.Allows(t,t.Release.Value.AddDays(days));
        }),"all date windows include exactly the requested number of days");
        check(filter.MissingData(unknown) && !filter.MissingData(t) &&
            new SoundFilters{Voice="male"}.MissingData(new Recommendation{Vocals="vocal"}),
            "unknown vocal type and missing fields are counted separately from mismatches");
        var instrumental=new Recommendation{Audio=t.Audio with {Instrumentalness=.95}};
        SoundFilters.Describe(instrumental);
        check(new SoundFilters{Voice="instrumental"}.Allows(instrumental,day) &&
            !new SoundFilters{Voice="vocal"}.Allows(instrumental,day),"instrumental filter");
        var man=new Recommendation{Tags=["male vocalist"]};
        SoundFilters.Describe(man);
        check(new SoundFilters{Voice="male"}.Allows(man,day) && !new SoundFilters{Voice="female"}.Allows(man,day),"male and female tags distinguished");
        var hints=new Dictionary<string,string>{{"host","female"}};
        man.Artist=instrumental.Artist="Host";
        var gap=new Recommendation{Artist="Host",Audio=t.Audio};
        foreach(var item in new[]{man,instrumental,gap})SoundFilters.Describe(item,hints);
        check(gap is {PersonalVoice:true,Vocals:"female"} && man is {PersonalVoice:false,Vocals:"male"} &&
            instrumental is {PersonalVoice:false,Vocals:"instrumental"},"personal vocal hints fill gaps without overriding confirmed data");
        db.SetVoice(false,"Host","female");
        check(db.SetVoice(false,"HOST","male").Single().Voice=="male" && db.VoiceHints(true).Length==0 &&
            db.SetVoice(false,"host","").Length==0,"save, update, remove and isolate personal vocal hints");
        bool rejected=false;
        try{new SoundFilters{MinBpm=155,MaxBpm=120}.Validate();}catch(UserMessage){rejected=true;}
        check(rejected,"reject inverted tempo ranges");
        check(Discovery.Blocked(t,["guest"]) && !Discovery.Blocked(t,["missing"]),"blacklist guest credits");
        check(new RecordingIndex([t]).Contains(new Recommendation{Artist="Guest",Title="First"}),"recordings matched after reordered guest credits");
        var pair=new Options{Mode="artists",ArtistMode="intersection",Artists=["North","South"],Weights=[80,20],Count=100,Deep=true,Filters=filter,NeverRepeat=true};
        var basis=Strategy.Basis([new Song{Artist="North",Title="A"},new Song{Artist="South",Title="B"}],pair);
        check(basis.Pool[0].Weight==4*basis.Pool[1].Weight,"artist weights in profile");
        var focus=new ArtistSearch([new Song{Artist="North",Title="A",Info=new([],[],t.Audio)},
            new Song{Artist="South",Title="B",Info=new([],[],t.Audio with {Tempo=155})}],pair.Artists,pair.Weights);
        var two=new MusicProfile(focus.Basis(),pair);
        check(two.Intersection(t.Audio,focus).Names.Length==2 &&
            two.Intersection(t.Audio with {Energy=.1,Acousticness=.96},focus).Names.Length==0,
            "intersection requires sound evidence from two independent sources");
        var songs=Enumerable.Range(1,450).Select(i=>new Seed(new Song{Artist="Group",Title="Song "+i},1)).ToList();
        var profile=new MusicProfile(songs,pair with {RussianShare=75});
        check(profile.Target==75 && profile.LookupTracks(pair,new Random(1),400).Length==400,"100-track language target and 400 deep search seeds");
        db.Preset(false,"Mix",pair);
        db.Block(false,"South",true);
        db.Rate(false,t,-1,["heavy","voice","slow","artist","style","bad","style"]);
        var vote=db.Votes(false).Single();
        check(vote.Reasons!.Length==5 && vote.Reasons.All(reason=>Discovery.ReasonPenalty(t,[vote with {Reasons=[reason]}])>0),
            "all five feedback reasons influence future recommendations");
        var p=db.Presets(false).Single().Options;
        check(p.Weights.SequenceEqual(pair.Weights) && p.Filters==filter && p.Deep && p.NeverRepeat &&
            db.Blocklist(false).Single()=="South" && !db.Presets(true).Any() && !db.Blocklist(true).Any(),"persistent presets and blacklist, demo isolation");
        db.Preset(false,"mix",pair with {Count=75});
        check(db.Presets(false).Single().Options.Count==75 && db.Preset(false,"Mix",null).Length==0,"update and remove preset");
        db.Clear();
        check(!db.Seen(false,true).Any() && !db.Blocklist(false).Any() && !db.Votes(false).Any(),"privacy reset clears new settings and history");
    }

    public static void Upgrade(string root,Action<bool,string> check)
    {
        var folder=Path.Combine(root,"old");
        var file=Path.Combine(folder,"library.db");
        var db=new Store(folder);
        var track=new Recommendation{Artist="Guest",Title="Yesterday"};
        db.Rate(false,track,1);
        db.Save(false,new Result([track],1,1,1,1,"Old",100),new Options());
        using(var old=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={file};Pooling=False"))
        {
            old.Open();
            old.Exec("""
                DROP TABLE seen_tracks;
                UPDATE settings SET json='{"mode":"artists","artists":["Guest"],"hidePrevious":false,"count":10}' WHERE key='optionsFalse';
                UPDATE runs SET json='{"tracks":[{"artist":"Guest","title":"Yesterday"}],"basis":1,"used":1,"found":1,"pool":1,"label":"Old","time":100}';
                UPDATE votes SET json='{"track":{"artist":"Guest","title":"Yesterday"},"value":1,"time":98}';
                """);
        }
        var upgraded=new Store(folder);
        var opt=upgraded.Settings(false);
        check(!opt.HidePrevious && opt.ArtistMode=="blend" && opt.Artists.SequenceEqual(["Guest"]) && !opt.Filters.Active() &&
            opt.Count==10 && upgraded.Votes(false).Single().Reasons==null && upgraded.GetRun(false)!.Alternates.Length==0 &&
            upgraded.Seen(false,true).Contains(track.Key) && !upgraded.Seen(true,true).Contains(track.Key),
            "upgrade 1.4: retain options, ratings and history, populate permanent exclusions");
    }
}
