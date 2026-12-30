namespace TrackMatch;

// Unknown values never satisfy an explicit filter. Numeric ranges are low,
// middle and high; zero always means "any".
public sealed record SoundFilters
{
    public int Energy { get; init; }
    public int Mood { get; init; }
    public int Aggression { get; init; }
    public int Heavy { get; init; }
    public int MinBpm { get; init; }
    public int MaxBpm { get; init; }
    public string Voice { get; init; } = "";
    public int Popularity { get; init; }
    public int Days { get; init; }

    public bool NeedsAudio() => Energy+Mood+Aggression+Heavy+MinBpm+MaxBpm>0 || Voice!="";
    public bool Active() => NeedsAudio() || Popularity>0 || Days>0;
    public void Validate()
    {
        if (MinBpm is <0 or >350 || MaxBpm is <0 or >350 || MaxBpm>0 && MinBpm>MaxBpm)
            throw new UserMessage("Проверь диапазон BPM. Нижняя граница должна быть не больше верхней.");
        if (new[]{Energy,Mood,Aggression,Heavy,Popularity}.Any(x=>x is <0 or >3) ||
            Days is not (0 or 7 or 30 or 90) || Voice is not ("" or "female" or "male" or "instrumental" or "vocal"))
            throw new UserMessage("Проверь параметры фильтров.");
    }

    static int? Percent(double? value)=>value==null?null:(int)Math.Clamp(Math.Round(value.Value*100),0,100);
    public static void Describe(Recommendation t,IReadOnlyDictionary<string,string>? voiceHints=null)
    {
        var tags=t.Tags.Select(s=>s.ToLowerInvariant().Replace('-',' ').Replace('_',' ')).ToArray();
        bool female=tags.Any(s=>s is "female vocals" or "female vocalist" or "female vocalists" or "female vocal" or "female fronted" or "женский вокал" || s.StartsWith("female fronted "));
        bool male=tags.Any(s=>s is "male vocals" or "male vocalist" or "male vocalists" or "male vocal" or "male fronted" or "мужской вокал" || s.StartsWith("male fronted "));
        bool instrumental=tags.Any(s=>s is "instrumental" or "инструментал" || s.StartsWith("instrumental ")) ||
            t.Title.Contains("(Instrumental)",StringComparison.OrdinalIgnoreCase);
        var a=t.Audio;
        t.Vocals=instrumental || a?.Instrumentalness>=.5?"instrumental":
            female && male?"mixed":female?"female":male?"male":a?.Instrumentalness<.25?"vocal":"";
        // Only fill a gap. A user preference for an artist never turns a
        // marked instrumental or a song with specific vocal tags into something else.
        t.PersonalVoice=false;
        if(t.Vocals is "" or "vocal" && voiceHints?.TryGetValue(MusicProfile.ArtistKey(t.Artist),out var hint)==true)
        {
            t.PersonalVoice=true;
            t.Vocals=hint;
        }
        if(a==null)return;
        // These two indicators are estimates based on catalog metadata only.
        double pace=Math.Clamp((a.Tempo-70)/120,0,1);
        double dense=tags.Any(s=>s.Contains("metal")||s.Contains("hardcore")||s.Contains("hard rock"))?1:.45;
        t.Heaviness=Percent(.49*a.Energy+.23*(1-a.Acousticness)+.18*dense+.10*(1-a.Valence));
        t.Aggression=Percent(.55*a.Energy+.20*pace+.15*(1-a.Valence)+.10*(1-a.Acousticness));
    }
    static bool Band(int setting,int? value)=>setting==0 || value!=null && setting==(value<35?1:value<70?2:3);
    public bool MissingData(Recommendation t) =>
        Days>0 && t.Release==null || Popularity>0 && t.Fans==null ||
        Energy+Mood+Heavy+Aggression+MinBpm+MaxBpm>0 && t.Audio==null ||
        Voice!="" && (t.Vocals=="" || Voice is "female" or "male" && t.Vocals=="vocal");
    public bool Allows(Recommendation t,DateOnly today)
    {
        if(Days>0 && (t.Release==null || t.Release>today || t.Release<today.AddDays(1-Days)))return false;
        if(Popularity>0 && (t.Fans==null || Popularity!=(t.Fans<50000?1:t.Fans<500000?2:3)))return false;
        if((MinBpm>0 || MaxBpm>0) && (t.Audio==null || t.Audio.Tempo<MinBpm || MaxBpm>0 && t.Audio.Tempo>MaxBpm))return false;
        if(Voice!="" && Voice!=t.Vocals && !(Voice=="vocal" && t.Vocals is "female" or "male" or "mixed") &&
           !(t.Vocals=="mixed" && Voice is "female" or "male"))return false;
        return Band(Energy,Percent(t.Audio?.Energy)) && Band(Mood,Percent(t.Audio?.Valence)) &&
            Band(Aggression,t.Aggression) && Band(Heavy,t.Heaviness);
    }
}

public static class Discovery
{
    public static readonly string[] Feedback=["voice","slow","heavy","artist","style"];
    public static IEnumerable<string> Credits(Recommendation track)
    {
        yield return track.Artist;
        foreach(var n in track.Credits)yield return n;
        foreach(var n in track.Artist.Split([" feat. "," feat "," ft. "," & "," × "," x ","; ",", "],
            StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))yield return n;
    }
    public static bool Blocked(Recommendation track,HashSet<string> blocked)=>
        blocked.Count>0 && Credits(track).Any(n=>blocked.Contains(Catalog.SoundKey(n)));
    public static IEnumerable<string> Identities(Track t)
    {
        yield return MusicProfile.RecordingKey(t);
        if(t.Spotify!="")yield return "s:"+t.Spotify;
        if(t.Isrc!="")yield return "i:"+t.Isrc.ToUpperInvariant();
        yield return "n:"+Catalog.SoundKey(Catalog.Primary(t.Artist))+":"+Catalog.SoundKey(t.Title);
    }
    public static bool Shared(Recommendation t)=>t.RelatedArtists.Length>1 || t.SharedByArtist.Length>1 || t.SharedBySound.Length>1;
    public static double ReasonPenalty(Recommendation track,IEnumerable<Vote> votes)
    {
        double points=0;
        foreach(var v in votes)
        {
            if(v.Value!=-1 || v.Reasons==null)continue;
            var old=v.Track;
            bool same=MusicProfile.ArtistKey(track.Artist)==MusicProfile.ArtistKey(old.Artist);
            foreach(var reason in v.Reasons)
                points+=reason switch {
                    "artist" when same=>16,
                    "slow" when track.Audio!=null=>Math.Clamp(((old.Audio?.Tempo??105)+12-track.Audio.Tempo)/20,0,1)*5,
                    "heavy" when track.Heaviness!=null=>Math.Clamp((track.Heaviness.Value-(old.Heaviness??70)+12)/20.0,0,1)*6,
                    "voice" when same=>9,
                    "voice" when old.Vocals is "male" or "female" && track.Vocals==old.Vocals=>2,
                    "style" when track.Audio!=null && old.Audio!=null=>6*Math.Exp(-.7*track.Audio.Distance(old.Audio)),
                    "style" when old.Tags.Intersect(track.Tags).Any()=>4,
                    _=>0
                };
        }
        return Math.Min(24,points);
    }

    public static void Merge(Recommendation into,Recommendation from)
    {
        if(into.Spotify=="")into.Spotify=from.Spotify;
        if(into.Isrc=="")into.Isrc=from.Isrc;
        if(into.Album=="")into.Album=from.Album;
        if(into.Mbid=="")into.Mbid=from.Mbid;
        if(into.Cover=="")into.Cover=from.Cover;
        into.Fans??=from.Fans;
        if(into.Release==null || from.Release<into.Release)into.Release=from.Release;
        if(into.Duration==0)into.Duration=from.Duration;
        into.Audio??=from.Audio;
        into.Tags=into.Tags.Concat(from.Tags).Distinct().ToArray();
        into.Credits=into.Credits.Concat(from.Credits).DistinctBy(MusicProfile.ArtistKey).ToArray();
        into.InLibrary|=from.InLibrary;
    }
}

public record Preset(string Name,Options Options);
public record VoiceHint(string Artist,string Voice);
