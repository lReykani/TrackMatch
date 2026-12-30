using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrackMatch;

public record LinkSelection(string[] Ids, int Duplicates, int OtherLinks);
public record LinkResult(Track[] Tracks, string[] Missing, bool Interrupted);

/// <summary>Resolve user-selected Spotify track references without account access.</summary>
public sealed class SpotifyLinks(Store store, HttpClient? client = null)
{
    static readonly Regex Reference = new(
        @"(?<![\w./-])(?:https?://open\.spotify\.com/(?:intl-[a-z-]+/)?(?:embed/)?(?<kind>track|playlist|album|artist|episode|show|collection)/|spotify:(?<kind>track|playlist|album|artist|episode|show|collection):)(?<id>[0-9a-z]+)(?![a-z0-9_-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
    static readonly HttpClient Shared = new(new HttpClientHandler { AutomaticDecompression=DecompressionMethods.All, AllowAutoRedirect=false })
        { Timeout=TimeSpan.FromSeconds(12), MaxResponseContentBufferSize=2*1024*1024 };
    readonly HttpClient http = client ?? Shared;
    public static LinkSelection Parse(string text)
    {
        if (text.Length > 8*1024*1024) throw new UserMessage("Список слишком большой. Скопируй его частями или загрузи CSV.");
        List<string> ids=[];
        HashSet<string> seen=[];
        int duplicates=0, other=0;
        foreach (Match m in Reference.Matches(text))
        {
            var id=m.Groups["id"].Value;
            if (!m.Groups["kind"].Value.Equals("track",StringComparison.OrdinalIgnoreCase) || id.Length!=22) { other++; continue; }
            if (seen.Add(id)) ids.Add(id); else duplicates++;
        }
        if (ids.Count==0)
        {
            if (other>0 || text.Contains("spotify.link/",StringComparison.OrdinalIgnoreCase))
                throw new UserMessage("Нужны ссылки на песни. Открой плейлист в Spotify на ПК, кликни по строке трека, нажми Ctrl+A, затем Ctrl+C. Для выгрузки целого аккаунта выбери Exportify.");
            throw new UserMessage("Не нашёл ссылок Spotify. Скопируй выделенные песни или выбери импорт CSV.");
        }
        return new(ids.ToArray(),duplicates,other);
    }

    static string ReccoUrl(string[] ids) => "https://api.reccobeats.com/v1/track?ids="+string.Join(',',ids);
    static string BrainzUrl(string[] ids) => "https://musicbrainz.org/ws/2/url?fmt=json&limit=25&inc=recording-rels%2Bartist-credits"+
        string.Concat(ids.Select(id=>"&resource=https%3A%2F%2Fopen.spotify.com%2Ftrack%2F"+id));

    // Keep the public catalog requests sequential, with separate limits per provider.
    sealed class Provider(bool mb)
    {
        public bool MusicBrainz { get; } = mb;
        public DateTimeOffset Next;
        public bool Unavailable;
    }
    static readonly Provider Recco = new(false), Brainz = new(true);
    static readonly SemaphoreSlim Gate = new(1);
    async Task<JsonElement> Query(Provider source,string[] ids,CancellationToken ct)
    {
        var url=source.MusicBrainz ? BrainzUrl(ids) : ReccoUrl(ids);
        for (int attempt=0;attempt<2;attempt++)
        {
            var delay=source.Next-DateTimeOffset.UtcNow;
            if (delay>TimeSpan.FromSeconds(15)) { source.Unavailable=true; return default; }
            if (delay>TimeSpan.Zero) await Task.Delay(delay,ct);
            source.Next=DateTimeOffset.UtcNow.AddMilliseconds(source.MusicBrainz?1100:450);
            try
            {
                using var request=new HttpRequestMessage(HttpMethod.Get,url);
                request.Headers.UserAgent.ParseAdd("TrackMatch/1.5 (Windows; music library)");
                request.Headers.Accept.ParseAdd("application/json");
                using var reply=await http.SendAsync(request,ct);
                if (reply.StatusCode==HttpStatusCode.NotFound) return default;
                if (reply.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                {
                    var retry=reply.Headers.RetryAfter;
                    source.Next=retry?.Date ?? DateTimeOffset.UtcNow.Add(retry?.Delta??TimeSpan.FromSeconds(3));
                    if (attempt==0) continue;
                }
                reply.EnsureSuccessStatusCode();
                var raw=await reply.Content.ReadAsStringAsync(ct);
                return raw.Decode<JsonElement>();
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or JsonException or IOException or TaskCanceledException)
            {
                source.Unavailable=true;
                break;
            }
        }
        return default;
    }
    static IEnumerable<Track> Decode(JsonElement data,bool mb)
    {
        static Song SongWithCredits(string id,string title,IEnumerable<string> credits)
        {
            var names=credits.Select(n=>n.Trim()).Where(n=>n.Length is >0 and <=400).DistinctBy(MusicProfile.ArtistKey).ToArray();
            return new Song {Spotify=id,Title=title,Artist=names.FirstOrDefault()??"",
                Info=names.Length>1?new SongInfo([],names[1..],null):null};
        }
        if (!mb)
        {
            foreach(var row in data.Get("content").Items())
                yield return SongWithCredits(Format.SpotifyId(row.Text("href")),row.Text("trackTitle"),
                    row.Get("artists").Items().Select(a=>a.Text("name")));
            yield break;
        }
        // A URL lookup for just one ID returns a single object, batches return {urls:[…]}.
        var urls=data.Get("urls").ValueKind==JsonValueKind.Array ? data.Get("urls").Items() : new[]{data};
        foreach(var row in urls)
        {
            var id=Format.SpotifyId(row.Text("resource"));
            foreach(var rel in row.Get("relations").Items())
            {
                var track=rel.Get("recording");
                if (track.ValueKind!=JsonValueKind.Object || track.Text("video")=="True") continue;
                yield return SongWithCredits(id,track.Text("title"),track.Get("artist-credit").Items()
                    .Select(credit=>credit.Text("name") is {Length:>0} name?name:credit.Get("artist").Text("name")));
            }
        }
    }
    public async Task<LinkResult> Resolve(string[] selected,Action<string> status,CancellationToken ct)
    {
        if (selected.Length==0 || selected.Any(id=>id.Length!=22 || Format.SpotifyId(id)!=id))
            throw new UserMessage("Проверь ссылки Spotify и попробуй ещё раз.");
        var ids=selected.Distinct().ToArray();
        var wanted=ids.ToHashSet();
        var found=new Dictionary<string,Track>();
        foreach (var t in store.Library(false)) if (wanted.Contains(t.Spotify)) found.TryAdd(t.Spotify,t);
        await Gate.WaitAsync(ct);
        try
        {
            Recco.Unavailable=Brainz.Unavailable=false;
            foreach (var source in new[]{Recco,Brainz})
            {
                var missing=ids.Where(id=>!found.ContainsKey(id)).ToArray();
                int processed=0;
                foreach(var batch in missing.Chunk(source.MusicBrainz ? 20 : 40))
                {
                    ct.ThrowIfCancellationRequested();
                    if (source.Unavailable) break;
                    string service=source.MusicBrainz?"MusicBrainz":"ReccoBeats";
                    status($"{service} · проверяю {processed+1}–{processed+batch.Length} из {missing.Length} · найдено {found.Count}");
                    var response=await Query(source,batch,ct);
                    // ReccoBeats can return data out of order or leave out an ID entirely.
                    foreach(var t in Decode(response,source.MusicBrainz))
                        if (t.IsValid() && batch.Contains(t.Spotify)) found.TryAdd(t.Spotify,t);
                    processed+=batch.Length;
                }
            }
            ct.ThrowIfCancellationRequested();
            bool failed=Recco.Unavailable || Brainz.Unavailable;
            if (found.Count==0) throw new UserMessage(failed?"Не удалось связаться с каталогами. Повтори позже или загрузи CSV из Exportify.":"Для этих ссылок не нашлось названий. Чтобы перенести все песни, используй CSV из Exportify.");
            return new(ids.Where(found.ContainsKey).Select(id=>found[id]).ToArray(),ids.Where(id=>!found.ContainsKey(id)).ToArray(),failed);
        }
        finally {Gate.Release();}
    }
}
