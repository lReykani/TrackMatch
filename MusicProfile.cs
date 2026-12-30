namespace TrackMatch;

// A single search is scoped by Strategy.Basis. All eligible tracks contribute here,
// even when a recording has no matches in ListenBrainz.
public sealed class MusicProfile
{
    public sealed class Artist(string name)
    {
        public string Name { get; }=name;
        public double Weight;
        public double RussianWeight;
        public readonly List<Seed> Songs=[];
        public readonly Dictionary<string,double> Genres=[];
        public readonly Dictionary<string,double> Collaborators=[];
        public bool Russian => RussianWeight>=Weight*.5;
        public double Priority => Math.Log(1+Weight)*(.6+.4*Songs.Max(s=>s.Weight));
    }
    public readonly Dictionary<string,Artist> Artists=[];
    readonly Dictionary<string,double> genres=[];
    readonly List<(Seed Seed,AudioProfile Audio)> sound=[];
    readonly List<Seed> pool;
    public int WithAudio=>sound.Count;
    public int WithGenres {get;}
    public int Cyrillic {get;}
    public double Share {get;}
    public int Target {get;}
    public static bool CyrillicTitle(string title)=>title.Any(c=>c is >= 'а' and <= 'я' or >= 'А' and <= 'Я' or 'Ё' or 'ё');
    public static bool Russian(Track t)=>CyrillicTitle(t.Title) && !t.Title.Any(c=>"іїєґўІЇЄҐЎ".Contains(c));
    public static string ArtistKey(string artist)=>Format.Norm(Format.Clean(artist));
    public static string RecordingKey(Track t)=>Format.Id(t.Artist,t.Title);

    public MusicProfile(List<Seed> seeds,Options options)
    {
        pool=seeds;
        double sum=0,ru=0;
        foreach(var seed in seeds)
        {
            var s=seed.Song;
            sum+=seed.Weight;
            if(Russian(s)){ru+=seed.Weight;Cyrillic++;}
            if(s.Info?.Audio is { } vector)sound.Add((seed,vector));
            var tags=s.Info?.Genres??[];
            if(tags.Length>0)WithGenres++;
            foreach(var g in tags)genres[g]=genres.GetValueOrDefault(g)+seed.Weight/tags.Length;
            var credits=new[]{s.Artist}.Concat(s.Info?.Guests??[]).DistinctBy(ArtistKey).ToArray();
            for(int i=0;i<credits.Length;i++)
            {
                string key=ArtistKey(credits[i]);
                if(key=="")continue;
                if(!Artists.TryGetValue(key,out var artist))Artists[key]=artist=new(credits[i]);
                double weight=seed.Weight*(i==0?1:.38);
                artist.Weight+=weight;
                if(Russian(s))artist.RussianWeight+=weight;
                artist.Songs.Add(seed);
                foreach(var g in tags)artist.Genres[g]=artist.Genres.GetValueOrDefault(g)+weight/tags.Length;
                foreach(var peer in credits.Select(ArtistKey).Where(k=>k!=key))artist.Collaborators[peer]=artist.Collaborators.GetValueOrDefault(peer)+weight;
            }
        }
        Share=sum>0?ru/sum:0;
        Target=options.RussianShare switch {
            -2=>-1,
            -1=>(int)Math.Round(Share*Math.Clamp(options.Count,5,100),MidpointRounding.AwayFromZero),
            _=>(int)Math.Round(Math.Clamp(options.RussianShare,0,100)/100.0*Math.Clamp(options.Count,5,100),MidpointRounding.AwayFromZero)
        };
    }
    public double LanguageFraction(Options o)=>o.RussianShare>=0?o.RussianShare/100.0:Share;

    // Keep all selected songs in the profile, and choose representative external lookup keys by language and artist.
    public Seed[] LookupTracks(Options o,Random rng,int max=200,IReadOnlyDictionary<string,double>? feedback=null)
    {
        if(pool.Count<=max)return pool.OrderByDescending(s=>s.Weight).ToArray();
        var ru=pool.Where(s=>Russian(s.Song)).ToList();
        var other=pool.Where(s=>!Russian(s.Song)).ToList();
        int quota=Math.Clamp((int)Math.Round(max*LanguageFraction(o)),Math.Max(0,max-other.Count),Math.Min(max,ru.Count));
        var first=Strategy.Sample(ru,rng,quota,feedback);var second=Strategy.Sample(other,rng,max-quota,feedback);
        return first.Concat(second).OrderByDescending(s=>s.Weight).ThenBy(_=>rng.NextDouble()).ToArray();
    }

    public List<(Artist Artist,Seed Anchor)> LookupArtists(Options options,IReadOnlyList<Vote> votes,Random rng,int size)
    {
        var feedback=votes.Where(v=>Math.Abs(v.Value)==1).GroupBy(v=>ArtistKey(v.Track.Artist)).ToDictionary(g=>g.Key,g=>g.Sum(v=>v.Value));
        var order=Artists.Values.Select(a=>{
            double affinity=Math.Exp(.4*Math.Clamp(feedback.GetValueOrDefault(ArtistKey(a.Name)),-2,2));
            double weight=a.Priority*affinity;
            return (Artist:a,Priority:weight,Random:weight/Math.Max(.001,-Math.Log(1-rng.NextDouble())));
        }).ToList();
        int want=(int)Math.Round(size*LanguageFraction(options));
        var chosen=new List<Artist>();
        foreach (bool russian in new[]{true,false})
        {
            int take=russian?want:size-want;
            var group=order.Where(x=>x.Artist.Russian==russian).OrderByDescending(x=>x.Priority).ToList();
            // Strong, repeatable choices, then a rotating set from the other well represented artists.
            var stable=group.Take((int)Math.Ceiling(take*.55));
            var rotate=group.Skip(stable.Count()).Take(Math.Max(40,take*10)).OrderByDescending(x=>x.Random);
            chosen.AddRange(stable.Concat(rotate).Take(take).Select(x=>x.Artist));
        }
        if(chosen.Count<size && options.RussianShare is not (0 or 100))
            chosen.AddRange(order.OrderByDescending(x=>x.Priority).Select(x=>x.Artist).Except(chosen).Take(size-chosen.Count));
        return chosen.Select(a=>(a,a.Songs.OrderByDescending(s=>s.Weight).ThenByDescending(s=>s.Song.Added).First())).ToList();
    }
    public double Affinity(string key)=>Artists.TryGetValue(key,out var a)?Math.Min(1,Math.Log(1+a.Weight)/Math.Log(16)):0;
    public double GenreAffinity(IEnumerable<string> tags)
    {
        if(genres.Count==0)return 0;
        var top=genres.Values.Max();
        return tags.Select(t=>Math.Log(1+genres.GetValueOrDefault(t))/Math.Log(1+top)).DefaultIfEmpty().Max();
    }
    public string[] TopGenres(string artist) => Artists.TryGetValue(artist,out var a)?a.Genres.OrderByDescending(x=>x.Value).Take(3).Select(x=>x.Key).ToArray():[];

    // Without a vector a track receives no adjustment. A single reference
    // rarely has a near-identical neighbour in all seven dimensions; using a
    // large library's threshold would promote almost every unknown over it.
    public double SoundPoints(double fit,bool single)
    {
        double baseline=.23+.29*Math.Min(1,Math.Log10(Math.Max(1,WithAudio))/3);
        return single?Math.Clamp((fit-baseline)*38,-10,18):Math.Clamp((fit-baseline)*26,-11,12);
    }

    // Score the closest examples for each source separately: a great match to
    // just one source must not stand in for a shared sound.
    public (double Fit,string[] Names) Intersection(AudioProfile other,ArtistSearch focus)
    {
        double total=0,weight=0;
        List<string> matched=[];
        foreach(var artist in focus.Sources)
        {
            if(!Artists.TryGetValue(artist.Key,out var group))continue;
            double best=-1;
            foreach(var seed in group.Songs)
                if(seed.Song.Info?.Audio is { } audio)best=Math.Max(best,Math.Exp(-.48*audio.Distance(other)));
            if(best<0)continue;
            total+=artist.Weight*best;
            weight+=artist.Weight;
            if(best>=.6)matched.Add(artist.Name);
        }
        return matched.Count<2?(0,[]):(total/weight,matched.ToArray());
    }

    // Compare each available candidate vector with every available source vector.
    // A small neighbourhood avoids averaging slow and fast genres into one bland centre.
    public (double Fit,Seed? Closest) SoundMatch(AudioProfile other,Seed? linked=null,Artist? station=null)
    {
        if(sound.Count==0)return (0,null);
        Span<double> best=stackalloc double[6];best.Clear();
        Seed? closest=null;
        foreach(var (source,audio) in sound)
        {
            double fit=Math.Exp(-.48*audio.Distance(other))*(.6+.4*Math.Sqrt(source.Weight));
            if(fit<=best[^1])continue;
            int n=best.Length-1;
            while(n>0&&fit>best[n-1]){best[n]=best[n-1];n--;}
            best[n]=fit;
            if(n==0)closest=source;
        }
        double score=0;
        for(int i=0;i<Math.Min(sound.Count,best.Length);i++)score+=best[i];
        double fitAll=.55*best[0]+.45*score/Math.Min(sound.Count,best.Length);
        // A large mixed playlist almost always contains a near neighbour.
        // Check the recording (or station) that actually led to this candidate.
        double? direct=null;
        if(linked?.Song.Info?.Audio is {} sample)direct=Math.Exp(-.48*sample.Distance(other));
        else if(linked==null && station!=null)
            foreach(var source in station.Songs)
                if(source.Song.Info?.Audio is {} audio)
                    direct=Math.Max(direct??0,Math.Exp(-.48*audio.Distance(other)));
        return (direct!=null && sound.Count>1?.55*fitAll+.45*direct.Value:fitAll,closest);
    }
}
