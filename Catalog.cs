using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrackMatch;

public record Neighbor(Recommendation Track, double Strength, bool Radio = false, string Origin="",string Via="");

public sealed partial class Catalog(Store store,HttpClient? http=null)
{
    const string Labs = "https://labs.api.listenbrainz.org/";
    const string Deezer = "https://api.deezer.com/";
    const string LongWindow = "session_based_days_7500_session_300_contribution_5_threshold_15_limit_50_skip_30";
    const string Fresh = "session_based_days_180_session_300_contribution_5_threshold_15_limit_50_skip_30";
    static readonly HttpClient Client = CreateClient();
    static readonly SemaphoreSlim Requests = new(3);
    public int Failures => failures;
    int failures;

    static HttpClient CreateClient()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
        {
            Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 12*1024*1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("TrackMatch/1.5 (personal music discovery; Windows)");
        return client;
    }

    async Task<JsonElement> Fetch(string url, object? data, int ttl, CancellationToken ct, bool force = false,RequestBudget? budget=null)
    {
        ct.ThrowIfCancellationRequested();
        var body = data?.AsJson();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url+body)));
        if (!force && store.Cached(key) is { } cached) return cached.Decode<JsonElement>();
        await Requests.WaitAsync(ct);
        try
        {
            using var req = new HttpRequestMessage(body == null ? HttpMethod.Get : HttpMethod.Post, url);
            var host=req.RequestUri!.Host;
            if(retryAfter.TryGetValue(host,out var until) && until>Format.Now)return default;
            if(budget!=null && !budget.TryUse())return default;
            if (body != null) req.Content = new StringContent(body,Encoding.UTF8,"application/json");
            using var response = await (http??Client).SendAsync(req,ct);
            if(response.StatusCode==HttpStatusCode.TooManyRequests)
            {
                var retry=response.Headers.RetryAfter;
                retryAfter[host]=retry?.Date?.ToUnixTimeSeconds() ?? Format.Now+(long)(retry?.Delta?.TotalSeconds??60);
            }
            response.EnsureSuccessStatusCode();
            var str = await response.Content.ReadAsStringAsync(ct);
            var json = str.Decode<JsonElement>();
            if (json.Get("error").ValueKind == JsonValueKind.Object) throw new HttpRequestException("Ошибка каталога");
            ct.ThrowIfCancellationRequested();
            if (ttl > 0) store.Cache(key,str,str.Length < 10 ? Math.Min(3600,ttl) : ttl);
            return json;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or TaskCanceledException or JsonException or IOException)
        {
            Interlocked.Increment(ref failures);
            return default;
        }
        finally { Requests.Release(); }
    }
    Task<JsonElement> Lb(string resource, object data, CancellationToken ct) => Fetch(Labs+resource+"/json",data,7*86400,ct);

    public async Task<Dictionary<string,string>> Identify(Seed[] seeds, CancellationToken ct)
    {
        var found = new Dictionary<string,string>();
        foreach(var seed in seeds)
            if(Guid.TryParse(seed.Mbid,out var id) && id!=Guid.Empty)found[seed.Song.Key]=id.ToString();
        async Task Try(Seed[] batch,bool cleaned)
        {
            if (batch.Length == 0) return;
            var data = batch.Select(x => new {
                artist_credit_name = cleaned ? Primary(x.Song.Artist) : x.Song.Artist,
                recording_name = cleaned ? Format.Clean(x.Song.Title) : x.Song.Title
            }).ToArray();
            var res = await Lb("acr-lookup",data,ct);
            foreach (var row in res.Items())
                if (int.TryParse(row.Text("index"),out var i) && i >= 0 && i<batch.Length && Guid.TryParse(row.Text("recording_mbid"),out _))
                {
                    found[batch[i].Song.Key] = row.Text("recording_mbid");
                    RememberArtist(batch[i].Song,row);
                }
        }
        foreach (var batch in seeds.Where(s=>!found.ContainsKey(s.Song.Key)).Chunk(50)) await Try(batch,false);
        var retry = seeds.Where(x=>!found.ContainsKey(x.Song.Key) &&
            (x.Song.Title != Format.Clean(x.Song.Title) || x.Song.Artist != Primary(x.Song.Artist)));
        foreach (var batch in retry.Chunk(50)) await Try(batch,true);
        return found;
    }

    public async Task<Dictionary<string,List<Neighbor>>> Similar(string[] mbids, bool fresh, CancellationToken ct)
    {
        var request = new[] { new {recording_mbids=mbids, algorithm=fresh?Fresh:LongWindow} };
        var raw = await Fetch(Labs+"similar-recordings/json",request,4*86400,ct);
        return raw.Items().GroupBy(r=>r.Text("reference_mbid")).ToDictionary(g=>g.Key,
            g=>RankedNeighbors(g.OrderByDescending(r=>Number(r,"score")).Take(65).ToList()));
    }
    static List<Neighbor> RankedNeighbors(List<JsonElement> rows)
    {
        List<Neighbor> output = [];
        if (rows.Count == 0) return output;
        double top = Math.Max(1,Number(rows[0],"score"));
        for (var i=0;i<rows.Count;i++)
        {
            var r = rows[i];
            var track = new Recommendation { Artist = r.Text("artist_credit_name"), Title = r.Text("recording_name"),
                Album = r.Text("release_name"), Mbid = r.Text("recording_mbid"),
                Release = ReleaseDate(r.Text("first_release_date","release_date")) };
            track.Credits=ExtraCredits(track);
            if (Guid.TryParse(r.Text("caa_release_mbid"),out var coverId))
                track.Cover = $"https://coverartarchive.org/release/{coverId}/front-250";
            if (!track.IsValid() || !Guid.TryParse(track.Mbid,out _)) continue;
            // A handful of rare co-plays should not rank as highly as extensive shared listening.
            double confidence = Math.Min(1,0.72+0.28*Math.Log(1+top)/Math.Log(151));
            double strength = confidence * (0.55 * Math.Sqrt(Math.Max(0,Number(r,"score"))/top) + 0.45 / Math.Sqrt(1+i/5.0));
            output.Add(new(track,strength));
        }
        return output;
    }
    static int Number(JsonElement r,string key) => int.TryParse(r.Text(key),out var n) ? n : 0;
    internal static string Primary(string artist) => Format.Clean(artist).Split([", ",";"," & "," × "," x "],StringSplitOptions.None)[0].Trim();
    static string Esc(string q) => Uri.EscapeDataString(q.Replace('"',' ').Trim());
    async Task<List<JsonElement>> Search(string path,string q,CancellationToken ct,bool force = false)
    {
        var data = await Fetch(Deezer+path+"?limit=8&q="+q,null,path=="search"?180:86400,ct,force);
        return data.Get("data").Items().ToList();
    }

    public async Task<string[]> SearchArtists(string query,CancellationToken ct)
    {
        query=query.Trim();
        if(query.Length is <1 or >120 || MusicProfile.ArtistKey(query)=="")
            throw new UserMessage("Введи имя исполнителя.");
        var rows=await Search("search/artist",Esc(query),ct);
        var names=rows.Select(a=>a.Text("name")).Where(a=>a.Length is >0 and <=400).ToList();
        if(names.Count==0)
        {
            var apple=await Fetch($"https://itunes.apple.com/search?term={Esc(query)}&entity=musicArtist&limit=8&country=US",null,86400,ct);
            names.AddRange(apple.Get("results").Items().Select(a=>a.Text("artistName")).Where(a=>a.Length is >0 and <=400));
        }
        if(names.Count==0 && Failures>=2)throw new UserMessage("Каталоги не ответили. Проверь подключение к интернету.");
        return names.Where(n=>MusicProfile.ArtistKey(n)!="").DistinctBy(MusicProfile.ArtistKey)
            .OrderByDescending(n=>MusicProfile.ArtistKey(n)==MusicProfile.ArtistKey(query)).Take(8).ToArray();
    }

    async Task<JsonElement> DeezerArtist(string artist,string isrc,bool focused,CancellationToken ct)
    {
        if (Regex.IsMatch(isrc,"^[A-Z]{2}[A-Z0-9]{3}[0-9]{7}$"))
        {
            var recording=await Fetch(Deezer+"track/isrc:"+isrc,null,86400,ct);
            var credit=recording.Get("artist");
            if (SoundKey(credit.Text("name"))==SoundKey(artist) && Id(credit)>0)return credit;
        }
        var artists = await Search("search/artist",Esc(artist),ct);
        var a = artists.FirstOrDefault(x=>Format.Norm(x.Text("name"))==Format.Norm(artist));
        if (!focused && a.ValueKind == JsonValueKind.Undefined && Primary(artist)!=artist)
        {
            artists = await Search("search/artist",Esc(Primary(artist)),ct);
            a = artists.FirstOrDefault(x=>Format.Norm(x.Text("name"))==Format.Norm(Primary(artist)));
        }
        return a;
    }

    public async Task<List<Neighbor>> ArtistRadio(string artist, CancellationToken ct,string isrc="",bool seekCyrillic=false,bool focused=false,bool expand=false,bool adaptive=false)
    {
        var output=new List<Neighbor>();
        if(expand)await Within(8,ct,token=>LoadStation(artist,isrc,seekCyrillic,focused,true,adaptive,output,token));
        else await LoadStation(artist,isrc,seekCyrillic,focused,false,adaptive,output,ct);
        return output;
    }

    async Task LoadStation(string artist,string isrc,bool seekCyrillic,bool focused,bool expand,bool adaptive,List<Neighbor> output,CancellationToken ct)
    {
        var selected=await DeezerArtist(artist,isrc,focused,ct);
        long id=Id(selected);
        if(id>0)
        {
            var radio = await Fetch(Deezer+$"artist/{id}/radio?limit=40",null,43200,ct);
            var items=radio.Get("data").Items().ToArray();
            if(adaptive)stationInfo[MusicProfile.ArtistKey(artist)]=(selected,items.Length);
            var via=items.Length==0?$"Популярные песни «{artist}» в Deezer":$"Радио Deezer по запросу «{artist}»";
            if(items.Length==0)
                items=(await Fetch(Deezer+$"artist/{id}/top?limit=25",null,86400,ct)).Get("data").Items().ToArray();
            foreach (var item in items)
            {
                var t=DeezerSong(item,selected);
                if(t.IsValid())output.Add(new(t,.69/Math.Sqrt(1+output.Count/60.0),true,artist,via));
            }
        }
        // Regional gaps: a separate catalog can still have the artist's own releases and collaborations.
        if(output.Count<5 || (seekCyrillic && output.Count(x=>MusicProfile.Russian(x.Track))<3)
            || (focused && !output.Any(n=>MusicProfile.ArtistKey(n.Track.Artist)==MusicProfile.ArtistKey(artist))))
        {
            var apple=await AppleSongs(artist,50,ct,limited:expand);
            foreach(var item in apple.Get("results").Items())
            {
                var credit=item.Text("artistName");
                if(!credit.Split([" & ",", "," feat. "],StringSplitOptions.TrimEntries).Any(n=>SoundKey(n)==SoundKey(artist)) && SoundKey(artist)!=SoundKey(credit))continue;
                var song=AppleSong(item,selected);
                if(song.IsValid())output.Add(new(song,.62/Math.Sqrt(1+output.Count/95.0),true,artist,$"Apple Music: запись с участием {artist}"));
            }
        }
        // Small selections expand after the engine has removed familiar,
        // previously shown and rated songs, even when the raw radio was full.
        if(adaptive)return;
        // Some artist stations contain only that artist's own recordings.
        if(expand && id>0)await ExpandStation(artist,id,output,ct);
        else if(focused && id>0 && output.Count(n=>MusicProfile.ArtistKey(n.Track.Artist)!=MusicProfile.ArtistKey(artist))<8)
        {
            var related=await Fetch(Deezer+$"artist/{id}/related?limit=5",null,86400,ct);
            foreach(var group in related.Get("data").Items().Take(5))
            {
                var peer=group.Text("name");
                if(peer.Length is <1 or >400)continue;
                var rows=await AppleSongs(peer,12,ct,limited:false);
                if(rows.ValueKind==JsonValueKind.Undefined)break;
                foreach(var item in rows.Get("results").Items().Where(r=>SoundKey(r.Text("artistName"))==SoundKey(peer)).Take(4))
                {
                    var track=AppleSong(item,group);
                    track.Artist=peer;
                    if(track.IsValid())output.Add(new(track,.58,true,artist,$"Deezer: {peer} в числе похожих исполнителей по запросу «{artist}»"));
                }
            }
        }
    }

    // Optional enrichment for an explicit selection, including likes saved
    // before audio metadata existed. Never send a rating, a reason or a list name.
    internal async Task FillSourceAudio(List<Seed> pool,CancellationToken ct)
    {
        // One batch of IDs, spread over the selected artists. Missing results
        // or timeouts must not prevent ordinary co-listening and station search.
        var sample=pool.Where(s=>s.Song.Info?.Audio==null)
            .GroupBy(s=>MusicProfile.ArtistKey(s.Song.Artist))
            .SelectMany(g=>g.Select((seed,i)=>(seed,i))).OrderBy(x=>x.i).Take(40)
            .Select(x=>(Song:x.seed.Song,Track:new Recommendation{Artist=x.seed.Song.Artist,Title=x.seed.Song.Title,
                Album=x.seed.Song.Album,Spotify=x.seed.Song.Spotify,Mbid=x.seed.Mbid})).ToArray();
        if(sample.Length==0)return;
        await Within(6,ct,async token=>{
            await SpotifyLinks(sample.Where(x=>x.Track.Spotify=="").Select(x=>x.Track),token);
            var audio=await AudioFeatures(sample.Select(x=>x.Track),token);
            foreach(var (song,track) in sample)
                if(audio.TryGetValue(track.Spotify,out var vector))
                    song.Info=new(song.Info?.Genres??[],song.Info?.Guests??[],vector);
        });
    }

    public async Task<Dictionary<string,AudioProfile>> AudioFeatures(IEnumerable<Recommendation> tracks,CancellationToken ct)
    {
        var output=new Dictionary<string,AudioProfile>();
        var indexed=tracks.Where(t=>Format.SpotifyId(t.Spotify)!="").ToLookup(t=>t.Spotify);
        foreach(var ids in indexed.Select(g=>g.Key).Order().Chunk(40))
        {
            if(output.Count>0)await Task.Delay(400,ct);
            var raw=await Fetch("https://api.reccobeats.com/v1/audio-features?ids="+string.Join(',',ids),null,7*86400,ct);
            if(raw.ValueKind==JsonValueKind.Undefined)break;
            foreach(var entry in raw.Get("content").Items())
            {
                var id=Format.SpotifyId(entry.Text("href"));
                if(!indexed.Contains(id))continue;
                var features=AudioProfile.Parse(entry.Text("tempo"),entry.Text("energy"),entry.Text("danceability"),entry.Text("valence"),entry.Text("acousticness"),entry.Text("instrumentalness"),entry.Text("speechiness"));
                if(features==null)continue;
                output[id]=features;
                if(entry.Text("isrc") is {Length:>0} isrc)foreach(var t in indexed[id])t.Isrc=isrc;
            }
        }
        return output;
    }
    static string Cover(JsonElement item) => item.Get("album").Text("cover_medium","cover_small");

    static bool MediaUrl(string address, params string[] domains) =>
        Uri.TryCreate(address,UriKind.Absolute,out var u) && u.Scheme=="https" &&
        domains.Any(domain=>u.Host==domain || u.Host.EndsWith("."+domain,StringComparison.OrdinalIgnoreCase));

    internal static string SoundKey(string s)
    {
        // Common spelling differences in international stores, e.g. Кино / Kino.
        var normalized=Format.Norm(Format.Clean(s));
        if (!normalized.Any(c=>c is >= 'а' and <= 'я')) return normalized;
        string[] letters=["a","b","v","g","d","e","zh","z","i","i","k","l","m","n","o","p","r","s","t","u","f","kh","ts","ch","sh","shch","","y","","e","yu","ya"];
        return string.Concat(normalized.Select(c=>c is >= 'а' and <= 'я'?letters[c-'а']:c.ToString()));
    }
    public static bool SameRecording(Track target,string artist,string title)
    {
        var titleKey=SoundKey(target.Title);
        var artistKey=SoundKey(target.Artist);
        if (titleKey.Length==0 || artistKey.Length==0 || titleKey!=SoundKey(title)) return false;
        if (artistKey==SoundKey(artist)) return true;
        // Accept extra guest credits while retaining full group names such as "Tyler, The Creator".
        return artistKey==SoundKey(Primary(artist)) || SoundKey(artist)==SoundKey(Primary(target.Artist));
    }

    static Media? DeezerMedia(JsonElement item)
    {
        string audio=item.Text("preview");
        if (!MediaUrl(audio,"dzcdn.net","deezer.com")) return null;
        return new(Cover(item),audio,Number(item,"duration"),item.Text("link"));
    }
    async Task<Media?> ApplePreview(Track song, CancellationToken ct, bool force)
    {
        var term=Esc(Format.Clean(song.Artist)+" "+Format.Clean(song.Title));
        var json=await Fetch($"https://itunes.apple.com/search?term={term}&media=music&entity=song&limit=12&country=US",null,1800,ct,force);
        foreach(var t in json.Get("results").Items().OrderByDescending(t=>Format.Norm(t.Text("collectionName"))==Format.Norm(song.Album)))
        {
            var url=t.Text("previewUrl");
            if (!MediaUrl(url,"itunes.apple.com","mzstatic.com") || !SameRecording(song,t.Text("artistName"),t.Text("trackName"))) continue;
            return new(t.Text("artworkUrl100"),url,Number(t,"trackTimeMillis")/1000,t.Text("trackViewUrl"),"Apple Music");
        }
        return null;
    }

    public async Task<Media> Preview(Track song, CancellationToken ct, bool force=false, string skip="")
    {
        Media fallback=new("","",0,"",Format.SpotifyId(song.Spotify)!=""?"Spotify":"");
        if (song.Unidentified || !song.IsValid()) return fallback;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(16));
        var token=timeout.Token;
        try
        {
            if (skip!="Deezer")
            {
                if (Regex.IsMatch(song.Isrc,"^[A-Z]{2}[A-Z0-9]{3}[0-9]{7}$"))
                {
                    var exact=await Fetch(Deezer+"track/isrc:"+song.Isrc,null,180,token,force);
                    if (exact.Text("isrc")==song.Isrc && DeezerMedia(exact) is { } found) return found;
                }
                var artist=Format.Clean(song.Artist);
                var title=Format.Clean(song.Title);
                string[] queries=[$"artist:%22{Esc(artist)}%22%20track:%22{Esc(title)}%22",Esc(Primary(artist)+" "+title)];
                foreach(var q in queries)
                {
                    var rows=await Search("search",q,token,force);
                    foreach(var row in rows.OrderByDescending(t=>Format.Norm(t.Get("album").Text("title"))==Format.Norm(song.Album)))
                        if (SameRecording(song,row.Get("artist").Text("name"),row.Text("title")) && DeezerMedia(row) is { } clip) return clip;
                }
            }
            if (skip!="Apple Music" && await ApplePreview(song,token,force) is { } apple) return apple;
        }
        catch(OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return fallback;
    }

    public Task<Dictionary<string,string[]>> Tags(IEnumerable<string> ids, CancellationToken ct) => LoadTags(ids,false,ct);

    async Task<Dictionary<string,string[]>> LoadTags(IEnumerable<string> ids,bool vocals,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var tags = new Dictionary<string,string[]>();
        var requested=ids.Where(s=>s!="").Distinct().Order().ToArray();
        // The engine also asks for seed tags after enrichment, often in different batches.
        foreach(var id in requested)
            if(recentTags.TryGetValue(id,out var row) && row.Until>Format.Now)tags[id]=row.Tags;
        foreach (var batch in requested.Where(id=>!tags.ContainsKey(id)).Chunk(45))
        {
            var raw = await Lb("bulk-tag-lookup",batch.Select(recording_mbid=>new{recording_mbid}),ct);
            foreach (var group in raw.Items().GroupBy(r=>r.Text("recording_mbid")).Where(g=>batch.Contains(g.Key)))
            {
                tags[group.Key] = group.Where(r=>Number(r,"tag_count")>0)
                    .OrderByDescending(r=>vocals && VocalTag(r.Text("tag")))
                    .ThenByDescending(r=>Math.Log(1+Number(r,"tag_count"))*(r.Text("source")=="recording"?2.2:1))
                    .Select(r=>r.Text("tag").ToLowerInvariant()).Where(s=>s.Length is >1 and <35 && s is not ("male" or "female") &&
                        !new[]{"favorite","musicbrainz","billboard","heard live","spotify","last.fm","playlist","my top","seen live"}.Any(s.Contains))
                    .Distinct().Take(7).ToArray();
            }
            if(vocals && raw.ValueKind==JsonValueKind.Array)
                foreach(var id in batch)recentTags[id]=(Format.Now+300,tags.GetValueOrDefault(id,[]));
        }
        return tags;
    }
    // One recording may have different Spotify IDs on an album and a single.
    // Retry a bounded number of exact MBID matches, keeping the original link.
    internal async Task OtherEditions(Recommendation[] tracks,Dictionary<string,string[]> editions,
        Dictionary<string,AudioProfile> features,CancellationToken ct)
    {
        var missing=tracks.Where(t=>t.Mbid!="" && t.Spotify!="" && !features.ContainsKey(t.Spotify) && editions.ContainsKey(t.Mbid)).ToArray();
        var aliases=missing.SelectMany(t=>editions[t.Mbid].Select((id,i)=>(id,i))).OrderBy(p=>p.i)
            .Select(p=>p.id).Distinct().Except(tracks.Select(t=>t.Spotify)).Take(40).Select(id=>new Recommendation{Spotify=id}).ToArray();
        if(aliases.Length>0)
        {
            await Within(5,ct,async token=>{
                await Task.Delay(400,token);
                foreach(var (id,vector) in await AudioFeatures(aliases,token))features[id]=vector;
            });
        }
        foreach(var t in missing)
            foreach(var id in editions[t.Mbid])
                if(features.TryGetValue(id,out var vector)){features[t.Spotify]=vector;break;}
    }
    public async Task SpotifyLinks(IEnumerable<Recommendation> tracks, CancellationToken ct,Dictionary<string,string[]>? editions=null)
    {
        var missing = tracks.Where(t=>t.Mbid=="" && t.Album!="").ToArray();
        foreach(var batch in missing.Chunk(50))
        {
            var byName = await Lb("spotify-id-from-metadata",batch.Select(t=>new{artist_name=t.Artist,release_name=t.Album,track_name=t.Title}),ct);
            foreach (var row in byName.Items())
            {
                var key=Format.Id(row.Text("artist_name"),row.Text("track_name"));
                var track=batch.FirstOrDefault(t=>t.Key==key);
                if (track!=null) track.Spotify=Format.SpotifyId(row.Get("spotify_track_ids").Items().FirstOrDefault().ToString());
            }
        }
        var lookup = tracks.Where(x=>x.Mbid!="").ToLookup(x=>x.Mbid);
        if (lookup.Count==0) return;
        foreach(var batch in lookup.Chunk(50))
        {
            var raw = await Lb("spotify-id-from-mbid",batch.Select(g=>new{recording_mbid=g.Key}),ct);
            foreach (var row in raw.Items())
            {
                var mbid=row.Text("recording_mbid");
                var ids=row.Get("spotify_track_ids").Items().Select(x=>Format.SpotifyId(x.ToString()))
                    .Where(id=>id!="").Distinct().Take(3).ToArray();
                if (ids.Length==0 || !lookup.Contains(mbid))continue;
                foreach (var song in lookup[mbid]) song.Spotify=ids[0];
                if(editions!=null && ids.Length>1)editions[mbid]=ids[1..];
            }
        }
    }
}
