using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrackMatch;

public static class Format
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string AsJson(this object? value) => JsonSerializer.Serialize(value, Json);
    public static T Decode<T>(this string value) => JsonSerializer.Deserialize<T>(value, Json)!;
    public static string Text(this JsonElement o, params string[] fields)
    {
        foreach (var f in fields)
            if (o.ValueKind == JsonValueKind.Object && o.TryGetProperty(f, out var v) &&
                v.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                return v.ToString().Trim();
        return "";
    }
    public static JsonElement Get(this JsonElement o, string field) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(field, out var v) ? v : default;
    public static IEnumerable<JsonElement> Items(this JsonElement o) =>
        o.ValueKind == JsonValueKind.Array ? o.EnumerateArray() : [];

    // Identity ignores punctuation, featured credits and reissues but retains live versions and remixes.
    static readonly Regex Credits = new(@"\s*[\(\[\-–—]?\s*\b(?:feat(?:uring)?|ft)\.?\s+.*$|\s*[\(\[\-–—]\s*(?:\d{4}\s+)?(?:re-?master(?:ed)?|album version|single version|radio edit)\b.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);
    static readonly Regex Punctuation = new(@"[^\p{L}\p{N}]+", RegexOptions.Compiled);
    static readonly Regex Spotify = new(@"^(?:(?:https://open\.spotify\.com/(?:intl-\w+/)?track/|spotify:track:))?([A-Za-z0-9]{22})(?:\?.*)?$", RegexOptions.Compiled);
    public static string Clean(string text) => Credits.Replace(text, "").Trim();
    public static string Norm(string text) => Punctuation.Replace(text.Normalize(NormalizationForm.FormD).ToLowerInvariant(), "");
    public static string Id(string artist, string title) => $"{Norm(Clean(artist))}:{Norm(Clean(title))}";
    public static string SpotifyId(string? value) => Spotify.Match(value ?? "").Groups[1].Value;
    public static long Date(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        if (long.TryParse(text, out var n) && n > 100_000_000) return n > 100_000_000_000 ? n / 1000 : n;
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            || DateTimeOffset.TryParse(text, CultureInfo.GetCultureInfo("ru-RU"), DateTimeStyles.AssumeUniversal, out date)
            ? date.ToUnixTimeSeconds() : 0;
    }
    public static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

public class Track
{
    public string Artist { get; set; } = "";
    public string Title { get; set; } = "";
    public string Album { get; set; } = "";
    public string Spotify { get; set; } = "";
    public string Isrc { get; set; } = "";
    public string Variant { get; set; } = "";
    public bool Unidentified { get; set; }
    public string Key => Variant.Length>0 ? Variant : Format.Id(Artist, Title);
    public bool IsValid() => Artist.Length is > 0 and <= 400 && Title.Length is > 0 and <= 500 && Key.Length > 1;
}

public record Occurrence(long Position, long Added);

// Values supplied in an Exportify CSV or returned for catalog candidates. Never audio files.
public record AudioProfile(double Tempo, double Energy, double Danceability, double Valence,
    double Acousticness, double Instrumentalness, double Speechiness)
{
    public static AudioProfile? Parse(params string[] raw)
    {
        if (raw.Length!=7) return null;
        Span<double> v=stackalloc double[7];
        for (int i=0;i<raw.Length;i++)
        {
            if (!double.TryParse(raw[i].Trim().Trim('"').Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out v[i]) || !double.IsFinite(v[i])) return null;
            if (i==0 ? v[i] is <20 or >350 : v[i] is <0 or >1) return null;
        }
        return new(v[0],v[1],v[2],v[3],v[4],v[5],v[6]);
    }

    public double Distance(AudioProfile other)
    {
        static double Sqr(double x)=>x*x;
        double diff=Math.Abs(Tempo-other.Tempo);
        double halfTime=Math.Abs(Math.Max(Tempo,other.Tempo)/2-Math.Min(Tempo,other.Tempo));
        double beat=Math.Min(diff,halfTime+9);
        return Sqr(beat/26)+Sqr((Energy-other.Energy)/.25)+Sqr((Danceability-other.Danceability)/.22)
            +Sqr((Valence-other.Valence)/.31)+Sqr((Acousticness-other.Acousticness)/.38)
            +Sqr((Instrumentalness-other.Instrumentalness)/.44)+Sqr((Speechiness-other.Speechiness)/.16);
    }
}

public record SongInfo(string[] Genres, string[] Guests, AudioProfile? Audio);

public class Song : Track
{
    public SongInfo? Info { get; set; }
    public long Added { get; set; }
    public int Plays { get; set; }
    public int Skips { get; set; }
    public int Days { get; set; }
    public long Last { get; set; }
    public Dictionary<string, long> Lists { get; set; } = [];
    // Imported row order is distinct from both the save date and stream dates.
    public Dictionary<string, long> Positions { get; set; } = [];
    // Only lists in which the same recording occurs more than once need the full sequence.
    public Dictionary<string,List<Occurrence>>? Occurrences { get; set; }
}

public class Recommendation : Track
{
    public string Mbid { get; set; } = "";
    public string Cover { get; set; } = "";
    public int Duration { get; set; }
    public string[] Tags { get; set; } = [];
    public string[] Reasons { get; set; } = [];
    public string[] Sources { get; set; } = [];
    public int Score { get; set; }
    public int? Probability { get; set; }
    public int Votes { get; set; }
    public bool InLibrary { get; set; }
    public string[] RelatedArtists { get; set; } = [];
    public string[] Credits { get; set; } = [];
    public AudioProfile? Audio { get; set; }
    public DateOnly? Release { get; set; }
    public int? Fans { get; set; }
    public int? Heaviness { get; set; }
    public int? Aggression { get; set; }
    public string Vocals { get; set; } = "";
    public bool PersonalVoice { get; set; }
    public string[] SharedByArtist { get; set; } = [];
    public string[] SharedBySound { get; set; } = [];
}

public record Media(string Cover, string Preview, int Duration, string Url, string Source="Deezer");
public record Vote(Recommendation Track, int Value, long Time, string[]? Reasons=null);
public record Seed(Song Song, double Weight, string Mbid="");
public record ArtistContribution(string Name, int LocalTracks, int Recommendations, double Share=0);
public record Analysis(int Artists,int WithAudio,int WithGenres,int Cyrillic,int Target,int Returned,
    int ArtistQueries,int ArtistMatches,int ComparedAudio,int FinalAudio,int Ratings,
    ArtistContribution[]? ArtistSources=null, int FilteredLibrary=0, bool HideLibrary=true,
    bool Deep=false, int FilteredSound=0, int Shared=0, int Replacements=0, int MissingData=0,
    int? SoundRatings=null,int? FilteredHistory=null,int? FilteredRatings=null,int? ExpandedPool=null);
public record Replacement(int Index, Recommendation Track);
public record Result(Recommendation[] Tracks, int Basis, int Used, int Found, int Pool, string Label, long Time,
    string Notice = "", Analysis? Analysis = null)
{
    public Recommendation[] Alternates { get; init; } = [];
    // 1.5.0 saved only the identities of removed tracks, without a slot or score.
    public Track[] Removed { get; init; } = [];
    public Replacement[] Replaced { get; init; } = [];
    public IEnumerable<Track> AllShown() => Tracks.Cast<Track>().Concat(Removed).Concat(Replaced.Select(r=>r.Track));
}
public record Run(long Id, string Label, long Time, int Count);
public record Options
{
    public string Mode { get; init; } = "all";
    public string Playlist { get; init; } = "";
    public int Recent { get; init; } = 50;
    public string Order { get; init; } = "date";
    public int Period { get; init; }
    public int[] Mix { get; init; } = [20, 40, 40];
    public int Variety { get; init; } = 45;
    public bool NewArtists { get; init; }
    public string[] Artists { get; init; } = [];
    public int[] Weights { get; init; } = [];
    public string ArtistMode { get; init; } = "blend";
    public bool Deep { get; init; }
    public bool NeverRepeat { get; init; }
    public Recommendation? Reference { get; init; }
    public SoundFilters Filters { get; init; } = new();
    public bool HideLibrary { get; init; } = true;
    public bool HidePrevious { get; init; } = true;
    public string[] Selected { get; init; } = [];
    public int Count { get; init; } = 20;
    // -1: match the weighted source mix; -2: unrestricted. 0..100: explicit share.
    public int RussianShare { get; init; } = -1;
}

public sealed class UserMessage(string message) : Exception(message);
