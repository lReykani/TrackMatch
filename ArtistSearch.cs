namespace TrackMatch;

// One station for each explicit choice, including performers credited as guests.
// The imported library and the supplemental catalog examples stay separate.
public sealed class ArtistSearch
{
    public const int Limit = 20;
    public sealed class Source(string name,int weight)
    {
        public int Weight { get; } = weight;
        public string Name { get; } = name;
        public string Key { get; } = MusicProfile.ArtistKey(name);
        public List<Song> Local { get; } = [];
        public List<Neighbor> Station { get; set; } = [];
        public IEnumerable<Song> Examples()
        {
            if (Local.Count>0) return Local;
            return Station.Select(x=>x.Track).Where(t=>MusicProfile.ArtistKey(t.Artist)==Key)
                .DistinctBy(t=>t.Key).Take(5).Select(t=>new Song { Artist=t.Artist,Title=t.Title,Album=t.Album,Isrc=t.Isrc,
                    Spotify=t.Spotify,Info=new(t.Tags,t.Credits,t.Audio) });
        }
    }

    public Source[] Sources { get; }
    public string Label => (Sources.Length==1?"Исполнитель · ":"Исполнители · ")+string.Join(", ",Sources.Select(s=>s.Name));
    readonly Dictionary<string,Source> byKey;
    readonly int highestWeight;
    public static IEnumerable<string> Credits(Song song) => new[]{song.Artist}.Concat(song.Info?.Guests??[])
        .Select(MusicProfile.ArtistKey).Where(k=>k.Length>0).Distinct();
    public ArtistSearch(IEnumerable<Song> songs, string[] artists,int[]? weights=null)
    {
        Sources=(artists??[]).Select((n,i)=>(n,i)).Where(x=>!string.IsNullOrWhiteSpace(x.n) && x.n.Length<=400)
            .Select(x=>new Source(x.n.Trim(),weights!=null && x.i<weights.Length?Math.Clamp(weights[x.i],1,100):50))
            .Where(s=>s.Key!="").DistinctBy(s=>s.Key).ToArray();
        if(Sources.Length==0)throw new UserMessage("Выбери хотя бы одного исполнителя.");
        if(Sources.Length>Limit)throw new UserMessage($"Можно выбрать до {Limit} исполнителей за один поиск.");
        byKey=Sources.ToDictionary(s=>s.Key);
        highestWeight=Sources.Max(s=>s.Weight);
        foreach(var song in songs.Where(t=>!t.Unidentified))
            foreach(var key in Credits(song))
                if(byKey.TryGetValue(key,out var source))source.Local.Add(song);
    }

    public double Share(string key)=>byKey[key].Weight/(double)Sources.Sum(s=>s.Weight);
    public double Weight(string key)=>byKey[key].Weight/(double)highestWeight;
    public async Task Load(Catalog catalog,Options options,Action<string> status,CancellationToken ct)
    {
        int done=0;
        await Parallel.ForEachAsync(Sources,new ParallelOptions {MaxDegreeOfParallelism=2,CancellationToken=ct},async(source,token)=>{
            var primary=source.Local.FirstOrDefault(t=>t.Isrc!="" && MusicProfile.ArtistKey(t.Artist)==source.Key);
            var isrc=primary?.Isrc??"";
            if(options.ArtistMode!="catalog")
                source.Station=await catalog.ArtistRadio(source.Name,token,isrc,
                    source.Local.Any(MusicProfile.Russian) || MusicProfile.CyrillicTitle(source.Name),focused:true,
                    expand:options.Deep || options.Count>50 || options.ArtistMode=="discovery",adaptive:Sources.Length<=4);
            if(options.ArtistMode=="catalog" || options.Filters.Days>0 && options.ArtistMode!="discovery" && !options.NewArtists)
                source.Station.AddRange(await catalog.Discography(source.Name,isrc,options.Filters.Days,options.Deep,token));
            status($"Ищу похожую музыку по исполнителям · {Interlocked.Increment(ref done)} из {Sources.Length}");
        });
    }

    public List<Seed> Basis()
    {
        // The amount of local music shouldn't change a source's chosen weight.
        var combined=new Dictionary<string,Seed>();
        foreach(var source in Sources)
        {
            var songs=source.Examples().ToArray();
            foreach(var s in songs)
                combined[s.Key]=new(s,(combined.GetValueOrDefault(s.Key)?.Weight??0)+source.Weight/(double)songs.Length);
        }
        double max=combined.Count==0?1:combined.Values.Max(x=>x.Weight);
        return combined.Values.Select(x=>new Seed(x.Song,x.Weight/max)).ToList();
    }

    public string[] Contributors(Seed seed,Neighbor n) => n.Radio
        ? [MusicProfile.ArtistKey(n.Origin)] : Credits(seed.Song).Where(byKey.ContainsKey).ToArray();
    public string[] Names(IEnumerable<string> keys) => keys.Select(key=>byKey[key].Name).ToArray();
    public ArtistContribution[] Contributions(Recommendation[] tracks) => Sources.Select(s=>
        new ArtistContribution(s.Name,s.Local.Count,tracks.Count(t=>t.RelatedArtists.Contains(s.Name)),Share(s.Key))).ToArray();
}

// The catalogs sometimes return a different edition, reordered credits or a
// transliterated performer. Check raw identifiers and normalized credits independently.
public sealed class RecordingIndex
{
    readonly HashSet<string> spotify=[];
    readonly HashSet<string> isrc=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<Guid> recordings=[];
    readonly HashSet<string> names=[];
    public RecordingIndex(IEnumerable<Track> tracks)
    {
        foreach(var t in tracks)
        {
            if(t.Spotify!="")spotify.Add(t.Spotify);
            if(t.Isrc!="")isrc.Add(t.Isrc);
            if(t is Recommendation song && Guid.TryParse(song.Mbid,out var id) && id!=Guid.Empty)recordings.Add(id);
            if(t.Unidentified)continue;
            foreach(var key in Keys(t))names.Add(key);
        }
    }
    static IEnumerable<string> Keys(Track t)
    {
        var title=Catalog.SoundKey(t.Title);
        if(title=="")yield break;
        var credits=new[]{t.Artist,Catalog.Primary(t.Artist)}.Concat((t as Song)?.Info?.Guests??(t as Recommendation)?.Credits??[]);
        foreach(var name in credits.Distinct())
        {
            var key=Catalog.SoundKey(name);
            if(key!="")yield return key+":"+title;
        }
    }
    public bool Contains(Track t) => spotify.Contains(t.Spotify)||isrc.Contains(t.Isrc)||
        t is Recommendation song && Guid.TryParse(song.Mbid,out var id) && recordings.Contains(id) || Keys(t).Any(names.Contains);
}
