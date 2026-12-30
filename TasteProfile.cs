namespace TrackMatch;

// Built from this profile's explicit votes for one search. Neither skipping a
// preview nor marking a track as familiar is a negative opinion.
internal sealed class TasteProfile
{
    readonly HashSet<string> libraryArtists;
    readonly Vote[] sound;
    readonly double familiarity;
    public int SoundRatings=>sound.Length;
    public Dictionary<string,double> Sources { get; }
    public Dictionary<string,double> Tags { get; }
    public Dictionary<string,int> Artists { get; }

    // Older votes may refer to a different release of the same recording.
    // Never strip live/remix qualifiers here, or guess between multiple matches.
    internal static void MatchLocal(List<Song> songs,List<Recommendation> missing,Dictionary<string,AudioProfile>? saved)
    {
        var playable=songs.Where(s=>!s.Unidentified && s.Info?.Audio!=null).ToArray();
        var spotify=playable.Where(s=>s.Spotify!="").ToLookup(s=>s.Spotify);
        var isrc=playable.Where(s=>s.Isrc!="").ToLookup(s=>s.Isrc,StringComparer.OrdinalIgnoreCase);
        static (string,string) Name(Track t)=>(t.Artist.ToUpperInvariant(),t.Title.ToUpperInvariant());
        var wanted=missing.Select(Name).ToHashSet();
        var byName=songs.Where(s=>!s.Unidentified && wanted.Contains(Name(s))).ToLookup(Name);
        foreach(var t in missing)
        {
            t.Audio??=spotify[t.Spotify].FirstOrDefault()?.Info?.Audio ?? isrc[t.Isrc].FirstOrDefault()?.Info?.Audio
                ?? saved?.GetValueOrDefault(t.Key);
            if(t.Audio!=null || t.Unidentified)continue;
            var rows=byName[Name(t)];
            if(rows.Count()!=1)continue;
            var exact=rows.First();
            if(t.Isrc=="" || exact.Isrc=="" || t.Isrc.Equals(exact.Isrc,StringComparison.OrdinalIgnoreCase))
                t.Audio=exact.Info?.Audio;
        }
    }

    public TasteProfile(IEnumerable<Song> library,IEnumerable<Vote> votes)
    {
        libraryArtists=library.Where(s=>!s.Unidentified && (s.Lists.Count>0 || s.Plays>0))
            .Select(s=>MusicProfile.ArtistKey(s.Artist)).Where(key=>key!="").ToHashSet();
        var rated=votes.Where(v=>v.Value is -1 or 1).ToArray();
        Artists=rated.GroupBy(v=>MusicProfile.ArtistKey(v.Track.Artist)).ToDictionary(g=>g.Key,g=>g.Sum(v=>v.Value));
        Dictionary<string,double> Affinity(Func<Recommendation,string[]> keys)=>rated
            .SelectMany(v=>keys(v.Track).Distinct().Select(key=>(key,v.Value)))
            .GroupBy(x=>x.key).ToDictionary(g=>g.Key,g=>g.Sum(x=>x.Value)/(3.0+g.Count()));
        Sources=Affinity(t=>t.Sources);
        Tags=Affinity(t=>t.Tags);

        // Specific complaints (e.g. "the singer") already have their own
        // penalty. Do not also learn an aversion to that song's tempo or mood.
        sound=rated.Where(v=>v.Track.Audio!=null && (v.Value==1 || v.Reasons is not {Length:>0}))
            .OrderByDescending(v=>v.Time).Take(500).ToArray();

        // Compare like rates, not raw counts: the user may have been shown
        // far more songs in one group. Shrink both towards the same prior.
        if(rated.Length<8 || libraryArtists.Count==0)return;
        int liked=rated.Count(v=>v.Value==1);
        var known=rated.Where(v=>libraryArtists.Contains(MusicProfile.ArtistKey(v.Track.Artist))).ToArray();
        int fresh=rated.Length-known.Length;
        if(known.Length<3 || fresh<3 || liked==0 || liked==rated.Length)return;
        int likedKnown=known.Count(v=>v.Value==1);
        double prior=liked/(double)rated.Length;
        double Rate(int yes,int total)=>(yes+5*prior)/(total+5);
        familiarity=Math.Clamp(26*(Rate(likedKnown,known.Length)-Rate(liked-likedKnown,fresh)),-9,9);
    }

    // This affects ordering only. Never change a similarity percentage or
    // the user's explicit choice to hear new artists.
    public double Familiarity(string artistKey,double variety)
        =>libraryArtists.Contains(artistKey)?familiarity*Math.Min(1,2*(1-variety)):0;

    public (double Points,Recommendation? Favorite) Sound(AudioProfile? candidate)
    {
        if(candidate==null || sound.Length==0)return (0,null);
        // Nearest examples on each side preserve different tastes and prevent
        // hundreds of weak matches from overwhelming a close one.
        double like=0,dislike=0;
        Recommendation? favorite=null;
        foreach(var v in sound)
        {
            double fit=Math.Exp(-.48*candidate.Distance(v.Track.Audio!));
            if(v.Value<0)dislike=Math.Max(dislike,fit);
            else if(fit>like){like=fit;favorite=v.Track;}
        }
        double points=10*(Math.Max(0,like-.25)-Math.Max(0,dislike-.25));
        return (points,like>=.6 && points>2?favorite:null);
    }
}
