using System.Collections.Concurrent;
using System.Text.Json;

namespace TrackMatch;

public sealed partial class Catalog
{
    const string ArtistLong="session_based_days_7500_session_300_contribution_5_threshold_10_limit_100_filter_True_skip_30";
    const string ArtistRecent="session_based_days_1800_session_300_contribution_3_threshold_10_limit_100_filter_True_skip_30";
    readonly ConcurrentDictionary<string,(JsonElement Artist,int RadioCount)> stationInfo=new();
    readonly ConcurrentDictionary<(string Artist,Guid Id,Guid Recording),byte> artistCredits=new();

    // Recording MBIDs and artist MBIDs are different. Reuse credits from the
    // recording lookup, without guessing which member of a duet was requested.
    void RememberArtist(Song song,JsonElement row)
    {
        var name=MusicProfile.ArtistKey(song.Artist);
        if(name=="" || MusicProfile.ArtistKey(row.Text("artist_credit_name"))!=name ||
            !Guid.TryParse(row.Text("recording_mbid"),out var recording) || recording==Guid.Empty ||
            row.Get("artist_mbids").Items().Take(2).ToArray() is not [var value] ||
            !Guid.TryParse(value.ToString(),out var id) || id==Guid.Empty)return;
        if(row.Text("recording_name") is {Length:>0} title &&
            Format.Norm(Format.Clean(title))!=Format.Norm(Format.Clean(song.Title)))return;
        artistCredits.TryAdd((name,id,recording),0);
    }

    Guid ArtistId(string key)
    {
        var ids=artistCredits.Keys.Where(k=>k.Artist==key).Select(k=>k.Id).ToArray();
        return ids.GroupBy(id=>id).FirstOrDefault(g=>g.Count()>ids.Length/2)?.Key??Guid.Empty;
    }

    sealed class Peer(string name)
    {
        public string Name { get; }=name;
        public JsonElement DeezerArtist;
        public Guid Mbid;
        public double DeezerWeight,LongWeight,RecentWeight;
        public double Support=>Math.Max(DeezerWeight,Math.Max(LongWeight,RecentWeight))+
            Math.Min(LongWeight,RecentWeight)*.25+Math.Min(DeezerWeight,Math.Max(LongWeight,RecentWeight))*.4;
        public string Via=>Mbid==Guid.Empty?"Deezer":Id(DeezerArtist)>0?"ListenBrainz и Deezer":"ListenBrainz";
    }

    static void AddListeners(Dictionary<string,Peer> peers,JsonElement response,Guid source,bool recent)
    {
        var rows=response.Items().Where(r=>Guid.TryParse(r.Text("reference_mbid"),out var reference) && reference==source &&
                Guid.TryParse(r.Text("artist_mbid"),out var id) && id!=Guid.Empty && id!=source &&
                r.Text("name").Length is >0 and <=400 && Number(r,"score")>0)
            .OrderByDescending(r=>Number(r,"score")).Take(100).ToArray();
        if(rows.Length==0)return;
        double top=Number(rows[0],"score");
        foreach(var row in rows)
        {
            var name=row.Text("name");
            var key=MusicProfile.ArtistKey(name);
            var id=Guid.Parse(row.Text("artist_mbid"));
            if(!peers.TryGetValue(key,out var peer))peers[key]=peer=new(name);
            if(peer.Mbid!=Guid.Empty && peer.Mbid!=id)continue;
            peer.Mbid=id;
            double support=Math.Sqrt(Number(row,"score")/top);
            if(recent)peer.RecentWeight=Math.Max(peer.RecentWeight,support);
            else peer.LongWeight=Math.Max(peer.LongWeight,support);
        }
    }

    // Preserve the initial station and each completed lookup on timeout. The
    // engine applies the same exclusions to every batch before shortlisting it.
    internal async Task<List<Neighbor>> MoreLike(string artist,int limit,bool deep,bool cyrillic,
        Func<string,bool> allowed,CancellationToken ct)
    {
        var key=MusicProfile.ArtistKey(artist);
        var (selected,size)=stationInfo.GetValueOrDefault(key);
        var id=Id(selected);
        var mbid=ArtistId(key);
        if(id<=0 && mbid==Guid.Empty)return [];
        List<Neighbor> radio=[];
        List<Neighbor>[] songs=[];
        async Task MoreRadio(CancellationToken token)
        {
            if(size<40)return;
            var rows=await Fetch(Deezer+$"artist/{id}/radio?limit=100",null,7200,token);
            var via=$"Радио Deezer по запросу «{artist}»";
            foreach(var item in rows.Get("data").Items().Take(100))
            {
                var t=DeezerSong(item,selected);
                if(t.IsValid())radio.Add(new(t,.67/Math.Sqrt(1+radio.Count/90.0),true,artist,via));
            }
        }
        async Task FindPeers(CancellationToken token)
        {
            // Reserve part of the time for song lookups even if one provider
            // hangs. Each list that arrives in time can be used independently.
            async Task<JsonElement> ReadList(Func<CancellationToken,Task<JsonElement>> request)
            {
                JsonElement result=default;
                await Within(deep?6:4,token,async inner=>result=await request(inner));
                return result;
            }
            Task<JsonElement> Listeners(string algorithm)=>mbid==Guid.Empty?Task.FromResult(default(JsonElement)):
                ReadList(inner=>Lb("similar-artists",new[]{new{artist_mbids=new[]{mbid},algorithm}},inner));
            var related=id>0?ReadList(inner=>Fetch(Deezer+$"artist/{id}/related?limit=12",null,86400,inner)):Task.FromResult(default(JsonElement));
            var all=Listeners(ArtistLong);
            var recent=deep?Listeners(ArtistRecent):Task.FromResult(default(JsonElement));
            await Task.WhenAll(related,all,recent);
            var peers=new Dictionary<string,Peer>();
            foreach(var item in (await related).Get("data").Items().Take(12))
            {
                var name=item.Text("name");
                if(Id(item)<=0 || Id(item)==id || name.Length is <1 or >400)continue;
                peers.TryAdd(MusicProfile.ArtistKey(name),new(name){DeezerArtist=item,DeezerWeight=1/Math.Sqrt(1+peers.Count/5.0)});
            }
            AddListeners(peers,await all,mbid,false);
            AddListeners(peers,await recent,mbid,true);
            // Interleave providers so a long list from one cannot drown out
            // the other. Multiple independent matches get priority.
            var chosen=peers.Where(p=>p.Key!="" && p.Key!=key && allowed(p.Value.Name))
                .Select(p=>p.Value).OrderByDescending(p=>p.Support)
                .GroupBy(p=>Id(p.DeezerArtist)>0)
                .SelectMany(g=>g.Select((p,i)=>(p,i))).OrderBy(x=>x.i).ThenByDescending(x=>x.p.Support)
                .Take(limit).Select(x=>x.p).ToArray();
            songs=chosen.Select(_=>new List<Neighbor>()).ToArray();
            await Parallel.ForEachAsync(Enumerable.Range(0,chosen.Length),
                new ParallelOptions{MaxDegreeOfParallelism=3,CancellationToken=token},
                (i,inner)=>PeerSongs(artist,chosen[i],songs[i],cyrillic,inner));
        }
        await Within(deep?12:8,ct,token=>Task.WhenAll(MoreRadio(token),FindPeers(token)));
        radio.AddRange(songs.SelectMany(s=>s));
        return radio;
    }

    async ValueTask PeerSongs(string origin,Peer peer,List<Neighbor> output,bool cyrillic,CancellationToken ct)
    {
        var key=MusicProfile.ArtistKey(peer.Name);
        var id=Id(peer.DeezerArtist);
        var seen=new HashSet<string>();
        var via=$"{peer.Via}: {peer.Name} в числе похожих исполнителей по запросу «{origin}»";
        void Add(Recommendation t)
        {
            if(!t.IsValid() || MusicProfile.ArtistKey(t.Artist)!=key || !seen.Add(t.Key))return;
            double strength=(.48+.16*Math.Min(1.5,peer.Support))/Math.Sqrt(1+output.Count/24.0);
            output.Add(new(t,strength,true,origin,via));
        }
        if(id>0)
        {
            // Artist top lists are often empty despite dozens of indexed
            // releases. A text hit alone may belong to a namesake.
            var response=await Fetch(Deezer+$"search/track?q={Esc(peer.Name)}&limit=50",null,86400,ct,budget:extraRequests);
            foreach(var row in response.Get("data").Items().Take(50))
                if(Id(row.Get("artist"))==id)Add(DeezerSong(row,peer.DeezerArtist));
            if(output.Count==0)
            {
                var top=await Fetch(Deezer+$"artist/{id}/top?limit=25",null,86400,ct,budget:extraRequests);
                foreach(var row in top.Get("data").Items().Take(25))
                    if(Id(row.Get("artist")) is 0 || Id(row.Get("artist"))==id)Add(DeezerSong(row,peer.DeezerArtist));
            }
        }
        if(peer.Mbid!=Guid.Empty && output.Count<6)
        {
            var matches=await Lb("recording-search",new[]{new{query=peer.Name}},ct);
            foreach(var r in matches.Items().Take(20))
            {
                if(!Guid.TryParse(r.Text("recording_mbid"),out var recording) || recording==Guid.Empty)continue;
                var credits=r.Get("artist_mbids").Items().ToArray();
                if(credits.Length>0 && !credits.Any(x=>Guid.TryParse(x.ToString(),out var id) && id==peer.Mbid))continue;
                var t=new Recommendation{Artist=r.Text("artist_credit_name"),Title=r.Text("recording_name"),
                    Mbid=recording.ToString(),Album=r.Text("release_name")};
                t.Credits=ExtraCredits(t);
                Add(t);
            }
        }
        if(output.Count<5 || cyrillic && output.Count(n=>MusicProfile.Russian(n.Track))<3)
        {
            var apple=await AppleSongs(peer.Name,50,ct,cyrillic:cyrillic);
            foreach(var row in apple.Get("results").Items().Take(50))
                if(row.Text("kind") is "" or "song")Add(AppleSong(row,peer.DeezerArtist,peer.Name));
        }
    }
}
