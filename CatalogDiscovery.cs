using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrackMatch;

public sealed partial class Catalog
{
    // Engine creates one Catalog per search. Share the allowance across stations
    // and discographies, but keep one album/peer per artist outside the extra quota.
    sealed class RequestBudget(int count)
    {
        int remaining=count;
        public bool TryUse()=>Interlocked.Decrement(ref remaining)>=0;
    }
    readonly RequestBudget appleRequests=new(20), extraRequests=new(36);
    readonly ConcurrentDictionary<string,long> retryAfter=new();
    // The engine subsequently asks for a different grouping of the same MBIDs.
    readonly ConcurrentDictionary<string,(long Until,string[] Tags)> recentTags=new();

    // Keep partial results when an optional lookup runs out of time. Cancellation
    // by the user always aborts the search, including a completely cached search.
    async Task Within(int seconds,CancellationToken ct,Func<CancellationToken,Task> work)
    {
        ct.ThrowIfCancellationRequested();
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { await work(limit.Token); }
        catch(OperationCanceledException) when(limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            Interlocked.Increment(ref failures);
        }
        ct.ThrowIfCancellationRequested();
    }

    static long Id(JsonElement item)=>long.TryParse(item.Text("id"),out var id)?id:0;
    static int? ArtistFans(JsonElement artist)=>int.TryParse(artist.Text("nb_fan"),out var n) && n>=0?n:null;
    static int? FansFor(string name,JsonElement artist)=>Format.Norm(name)==Format.Norm(artist.Text("name"))?ArtistFans(artist):null;
    static DateOnly? ReleaseDate(string raw)
    {
        // Store the catalog calendar date, without converting midnight to another time zone.
        if(raw.Length>10 && raw[10]=='T')raw=raw[..10];
        return DateOnly.TryParseExact(raw,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)?date:null;
    }

    static readonly Regex JointCredit=new(@"\s+(?:&|×|x|feat(?:uring)?\.?|ft\.?)\s+|,\s+|;\s*",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    static readonly Regex Feature=new(@"(?:\b(?:feat(?:uring)?|ft)\.?\s+|[\[(]with\s+)([^\[\]()]+)",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    static string[] ExtraCredits(Recommendation t,JsonElement item=default,bool split=true)
    {
        // Deezer supplies individual performers. Apple and ListenBrainz also
        // return joined credits, or put an explicit feature in the track title.
        var names=item.Get("contributors").Items()
            .Where(c=>c.Text("role").ToLowerInvariant() is "" or "main" or "featured" or "featuring" or "feat")
            .Select(c=>c.Text("name"));
        if(split)names=names.Concat(JointCredit.Split(Format.Clean(t.Artist)).Skip(1));
        foreach(var text in new[]{t.Artist,t.Title,item.Text("title_version")})
            foreach(Match m in Feature.Matches(text))
                names=names.Concat(JointCredit.Split(m.Groups[1].Value));
        var main=MusicProfile.ArtistKey(t.Artist);
        return names.Select(n=>n.Trim()).Where(n=>n.Length is >0 and <=400 && MusicProfile.ArtistKey(n) is {Length:>0} key && key!=main)
            .DistinctBy(MusicProfile.ArtistKey).Take(24).ToArray();
    }

    static Recommendation DeezerSong(JsonElement item,JsonElement selected,JsonElement album=default)
    {
        var artist=item.Get("artist");
        if(album.ValueKind==JsonValueKind.Undefined)album=item.Get("album");
        var t=new Recommendation {
            Artist=artist.Text("name"), Title=item.Text("title"), Album=album.Text("title"),
            Duration=Number(item,"duration"), Cover=album.Text("cover_medium","cover_small"), Isrc=item.Text("isrc"),
            Release=ReleaseDate(item.Text("release_date"))??ReleaseDate(album.Text("release_date")),
            Fans=ArtistFans(artist)??FansFor(artist.Text("name"),selected),
            Tags=album.Get("genres").Get("data").Items().Select(g=>g.Text("name").ToLowerInvariant())
                .Where(g=>g.Length is >0 and <=60).Distinct().Take(5).ToArray()
        };
        t.Credits=ExtraCredits(t,item,false);
        return t;
    }

    Task<JsonElement> AppleSongs(string term,int limit,CancellationToken ct,bool limited=true,bool cyrillic=false)=>
        Fetch($"https://itunes.apple.com/search?term={Esc(term)}&entity=song&limit={limit}&country={(cyrillic?"RU":"US")}",
            null,86400,ct,budget:limited?appleRequests:null);

    static Recommendation AppleSong(JsonElement item,JsonElement selected=default,string requested="")
    {
        var genre=item.Text("primaryGenreName").ToLowerInvariant();
        var t=new Recommendation {
            Artist=item.Text("artistName"), Title=item.Text("trackName"), Album=item.Text("collectionName"),
            Duration=Number(item,"trackTimeMillis")/1000, Cover=item.Text("artworkUrl100"),
            Release=ReleaseDate(item.Text("releaseDate")), Tags=genre.Length is >0 and <=60?[genre]:[]
        };
        // Retain a requested group name containing punctuation, e.g. "A & B".
        bool whole=MusicProfile.ArtistKey(t.Artist)==MusicProfile.ArtistKey(requested);
        t.Credits=ExtraCredits(t,split:!whole);
        if(requested!="")t.Artist=whole?Format.Clean(t.Artist):JointCredit.Split(Format.Clean(t.Artist))[0].Trim();
        t.Fans=FansFor(Format.Clean(t.Artist),selected);
        return t;
    }

    async Task ExpandStation(string artist,long id,List<Neighbor> output,CancellationToken ct)
    {
        var related=await Fetch(Deezer+$"artist/{id}/related?limit=12",null,86400,ct);
        var peers=related.Get("data").Items().Take(12)
            .Where(p=>p.Text("name").Length is >0 and <=400 && Id(p)!=id)
            .DistinctBy(p=>Format.Norm(p.Text("name"))).ToArray();
        var played=output.ToLookup(n=>MusicProfile.ArtistKey(n.Track.Artist));
        var known=output.Select(n=>n.Track.Key).ToHashSet();
        foreach(var peer in peers)
            foreach(var n in played[Format.Norm(peer.Text("name"))])n.Track.Fans??=ArtistFans(peer);

        // Some regions return empty Deezer top lists. A sparse station can
        // still get songs for each related performer from Apple.
        int fallbacks=output.Count(n=>MusicProfile.ArtistKey(n.Track.Artist)!=MusicProfile.ArtistKey(artist))<8?4:1;
        bool first=true;
        foreach(var peer in peers.OrderBy(p=>played.Contains(Format.Norm(p.Text("name")))).Take(4))
        {
            string name=peer.Text("name");
            int added=0;
            void Add(Recommendation t)
            {
                if(!t.IsValid() || MusicProfile.ArtistKey(t.Artist)!=Format.Norm(name) || !known.Add(t.Key))return;
                output.Add(new(t,.58/Math.Sqrt(1+added/12.0),true,artist,$"Deezer: {name} в числе похожих исполнителей по запросу «{artist}»"));
                added++;
            }
            if(Id(peer)>0)
            {
                var songs=await Fetch(Deezer+$"artist/{Id(peer)}/top?limit=25",null,86400,ct,budget:first?null:extraRequests);
                first=false;
                foreach(var row in songs.Get("data").Items().Take(25))
                {
                    Add(DeezerSong(row,peer));
                    if(added==6)break;
                }
            }
            if(added==0 && fallbacks>0)
            {
                fallbacks--;
                var apple=await AppleSongs(name,12,ct);
                foreach(var row in apple.Get("results").Items().Take(12))
                {
                    Add(AppleSong(row,peer,name));
                    if(added==6)break;
                }
            }
        }
    }

    // A recent-only search would otherwise depend on a new song already
    // appearing in radio or co-listening statistics. Rotate through the stations.
    public async Task RecentPeers(List<Neighbor>[] stations,int days,bool deep,HashSet<string> blocked,CancellationToken ct)
    {
        var origins=stations.SelectMany(s=>s).Select(n=>MusicProfile.ArtistKey(n.Origin)).ToHashSet();
        var groups=stations.SelectMany((s,index)=>s.Where(n=>!Discovery.Blocked(n.Track,blocked))
                .GroupBy(n=>MusicProfile.ArtistKey(n.Track.Artist)).Where(g=>!origins.Contains(g.Key))
                .OrderByDescending(g=>g.Count()).Select((g,rank)=>(Peer:g.First(),index,rank)))
            .OrderBy(g=>g.rank).GroupBy(g=>MusicProfile.ArtistKey(g.Peer.Track.Artist))
            .Take(deep?8:4).ToArray();
        var rows=new List<Neighbor>?[groups.Length];
        await Within(deep?16:10,ct,token=>Parallel.ForEachAsync(Enumerable.Range(0,groups.Length),
            new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=token},async(i,inner)=>{
                var peer=groups[i].First().Peer.Track;
                rows[i]=await Discography(peer.Artist,peer.Isrc,days,false,inner);
            }));
        for(int i=0;i<groups.Length;i++)
        {
            if(rows[i] is not {} releases)continue;
            foreach(var g in groups[i])
                foreach(var release in releases)stations[g.index].Add(new(release.Track,.57,true,g.Peer.Origin));
        }
    }

    public async Task<List<Neighbor>> Discography(string artist,string isrc,int days,bool deep,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(days is not (0 or 7 or 30 or 90))throw new ArgumentOutOfRangeException(nameof(days));
        string key=MusicProfile.ArtistKey(artist);
        if(key=="" || artist.Length>400)return [];
        var today=DateOnly.FromDateTime(DateTime.Today);
        bool Eligible(DateOnly? date)=>days==0?date is null || date<=today:date>=today.AddDays(1-days) && date<=today;
        var tracks=new List<Recommendation>();
        JsonElement apple=default,selected=default;
        int limit=deep?200:100;
        async Task FromApple(CancellationToken token)=>apple=await AppleSongs(artist,limit,token);
        async Task FromDeezer(CancellationToken token)
        {
            selected=await DeezerArtist(artist,isrc,true,token);
            if(Id(selected)<=0)return;
            var releases=await Fetch(Deezer+$"artist/{Id(selected)}/albums?limit=100",null,21600,token);
            // For all-time searches include album cuts that rarely appear in top-song lists.
            var albums=releases.Get("data").Items().Take(100)
                .Where(a=>Id(a)>0 && Eligible(ReleaseDate(a.Text("release_date")))).DistinctBy(Id)
                .OrderByDescending(a=>days==0 && a.Text("record_type")=="album")
                .ThenByDescending(a=>ReleaseDate(a.Text("release_date"))).Take(deep?6:3);
            bool first=true;
            foreach(var album in albums)
            {
                var songs=await Fetch(Deezer+$"album/{Id(album)}/tracks?limit=100",null,7*86400,token,budget:first?null:extraRequests);
                first=false;
                foreach(var row in songs.Get("data").Items().Take(100))tracks.Add(DeezerSong(row,selected,album));
            }
        }
        await Within(8,ct,token=>Task.WhenAll(FromApple(token),FromDeezer(token)));
        foreach(var item in apple.Get("results").Items().Take(limit))
            if(item.Text("kind") is "" or "song")tracks.Add(AppleSong(item,selected,artist));

        // Neither an album match nor a mention in an ordinary title is a performance credit.
        var unique=new Dictionary<string,Recommendation>();
        foreach(var t in tracks)
        {
            ct.ThrowIfCancellationRequested();
            if(!t.IsValid() || (MusicProfile.ArtistKey(t.Artist)!=key && !t.Credits.Any(n=>MusicProfile.ArtistKey(n)==key)))continue;
            if(unique.TryAdd(t.Key,t))continue;
            var existing=unique[t.Key];
            Discovery.Merge(existing,t);
        }
        return unique.Values.Where(t=>Eligible(t.Release)).OrderByDescending(t=>t.Release)
            .Select(t=>new Neighbor(t,.74,true,artist)).ToList();
    }

    static bool VocalTag(string tag)
    {
        var s=tag.ToLowerInvariant().Replace('-',' ').Replace('_',' ');
        return s is "male vocal" or "male vocals" or "male vocalist" or "male vocalists" or "male fronted"
            or "female vocal" or "female vocals" or "female vocalist" or "female vocalists" or "female fronted"
            or "мужской вокал" or "женский вокал" or "instrumental" or "инструментал"
            || s.StartsWith("female fronted ") || s.StartsWith("male fronted ") || s.StartsWith("instrumental ");
    }

    public async Task Enrich(Recommendation[] tracks,bool popularity,bool dates,bool vocalTags,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(tracks.Length==0 || !(popularity || dates || vocalTags))return;
        var candidates=tracks.Where(t=>t.IsValid() && !t.Unidentified).Take(400).ToArray();
        await Within(14,ct,token=>Task.WhenAll(
            popularity?FillFans(candidates,token):Task.CompletedTask,
            dates || vocalTags?FillRecordings(candidates,dates,vocalTags,token):Task.CompletedTask));
    }

    async Task FillFans(Recommendation[] tracks,CancellationToken ct)
    {
        var artists=tracks.GroupBy(t=>MusicProfile.ArtistKey(t.Artist)).Where(g=>g.Key!="").ToArray();
        foreach(var group in artists)
            if(group.FirstOrDefault(t=>t.Fans!=null)?.Fans is int known)
                foreach(var t in group)t.Fans??=known;
        var missing=artists.Where(g=>g.First().Fans==null).OrderByDescending(g=>g.Count()).Take(32);
        await Parallel.ForEachAsync(missing,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async(group,token)=>{
            var match=await DeezerArtist(Format.Clean(group.First().Artist),"",true,token);
            if(ArtistFans(match) is int fans)foreach(var t in group)t.Fans??=fans;
        });
    }

    async Task FillRecordings(Recommendation[] tracks,bool dates,bool vocalTags,CancellationToken ct)
    {
        var missing=tracks.Where(t=>t.Mbid=="" && (dates && t.Release==null || vocalTags && !t.Tags.Any(VocalTag)))
            .GroupBy(t=>t.Key).ToArray();
        // For a few undated artists a single song search per artist suffices.
        if(vocalTags || missing.Select(g=>MusicProfile.ArtistKey(g.First().Artist)).Distinct().Count()>8)
        {
            foreach(var batch in missing.Chunk(50))
            {
                var seeds=batch.Select(g=>new Seed(new Song{Artist=g.First().Artist,Title=g.First().Title,Variant=g.Key},1)).ToArray();
                var found=await Identify(seeds,ct);
                foreach(var group in batch)
                    if(found.TryGetValue(group.Key,out var mbid))foreach(var t in group)t.Mbid=mbid;
            }
        }
        var pending=vocalTags?tracks.Where(t=>t.Mbid!="" && !t.Tags.Any(VocalTag)).ToArray():[];
        var tagTask=LoadTags(pending.Select(t=>t.Mbid),true,ct);
        await Task.WhenAll(tagTask,dates?FillDates(tracks,ct):Task.CompletedTask);
        var tags=await tagTask;
        foreach(var t in pending)
            t.Tags=t.Tags.Concat(tags.GetValueOrDefault(t.Mbid,[]).Where(VocalTag)).Distinct().ToArray();
    }

    async Task FillDates(Recommendation[] tracks,CancellationToken ct)
    {
        var indexed=tracks.Where(t=>t.Release==null && Guid.TryParse(t.Mbid,out _)).ToLookup(t=>t.Mbid);
        foreach(var batch in indexed.Select(g=>g.Key).Order().Chunk(100))
        {
            var response=await Fetch("https://api.listenbrainz.org/1/metadata/recording/",
                new {recording_mbids=batch,inc="release"},7*86400,ct);
            foreach(var mbid in batch)
            {
                var entry=response.Get(mbid);
                var date=ReleaseDate(entry.Get("recording").Text("first_release_date"))??ReleaseDate(entry.Get("release").Text("date"));
                foreach(var t in indexed[mbid])t.Release??=date;
            }
        }
        // Cover several tracks per request, then use exact song queries for singletons.
        var remaining=tracks.Where(t=>t.Release==null).GroupBy(t=>MusicProfile.ArtistKey(t.Artist))
            .Where(g=>g.Key!="").OrderByDescending(g=>g.Count()).Take(8);
        foreach(var group in remaining)
        {
            var artist=Format.Clean(group.First().Artist);
            var single=group.Count()==1;
            var rows=await AppleSongs(single?artist+" "+Format.Clean(group.First().Title):artist,single?12:100,ct);
            if(rows.ValueKind==JsonValueKind.Undefined)break;
            var songs=rows.Get("results").Items().Take(100).Select(r=>AppleSong(r)).Where(t=>t.IsValid() && t.Release!=null)
                .ToLookup(t=>SoundKey(t.Title));
            foreach(var t in group)
            {
                var hit=songs[SoundKey(t.Title)].Where(s=>SameRecording(t,s.Artist,s.Title))
                    .OrderByDescending(s=>Format.Norm(s.Album)==Format.Norm(t.Album)).ThenBy(s=>s.Release).FirstOrDefault();
                if(hit==null)continue;
                t.Release=hit.Release;
                t.Tags=t.Tags.Concat(hit.Tags).Distinct().ToArray();
            }
        }
    }
}
