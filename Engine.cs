namespace TrackMatch;

public static class Strategy
{
    public static (List<Seed> Pool, string Label) Basis(List<Song> songs, Options o,
        IEnumerable<Vote>? votes=null,HashSet<string>? blacklist=null)
    {
        if(o.Mode=="artists")
        {
            var selected=new ArtistSearch(songs,o.Artists,o.Weights);
            return (selected.Basis(),selected.Label);
        }
        if(o.Mode=="likes")
        {
            // A preset stores the mode, not a snapshot of the user's favorites.
            var favorites=(votes??[]).Where(v=>v.Value==1).Select(v=>v.Track)
                .Where(t=>t.IsValid() && !t.Unidentified && (blacklist==null || !Discovery.Blocked(t,blacklist)))
                .DistinctBy(t=>t.Spotify!=""?"s:"+t.Spotify:"n:"+t.Key)
                .DistinctBy(t=>t.Isrc!=""?"i:"+t.Isrc.ToUpperInvariant():"n:"+t.Key)
                .DistinctBy(t=>Guid.TryParse(t.Mbid,out var id) && id!=Guid.Empty?"m:"+id:"n:"+t.Key)
                .DistinctBy(MusicProfile.RecordingKey)
                .Select(t=>new Seed(new Song { Artist=t.Artist,Title=t.Title,Album=t.Album,Spotify=t.Spotify,Isrc=t.Isrc,
                    Info=new(t.Tags,t.Credits,t.Audio) },1,t.Mbid)).ToList();
            if(favorites.Count==0)throw new UserMessage("Добавь в «Избранное» хотя бы одну песню исполнителя вне чёрного списка.");
            return (favorites,"По избранному");
        }
        if(o.Mode=="similar")
        {
            if(o.Reference is not { } track || !track.IsValid())throw new UserMessage("Сначала выбери трек для поиска.");
            var source=songs.FirstOrDefault(s=>track.Spotify!="" && s.Spotify==track.Spotify) ??
                new Song {Artist=track.Artist,Title=track.Title,Album=track.Album,Spotify=track.Spotify,Isrc=track.Isrc,
                    Info=new(track.Tags,track.Credits,track.Audio)};
            return ([new(source,1,track.Mbid)],$"Похожие на «{track.Title}» · {track.Artist}");
        }
        int limit = Math.Clamp(o.Recent,1,500);
        bool subset = o.Playlist.Length > 0 && o.Mode is "playlist" or "recent" or "mix" or "frequent";
        var scope = songs.Where(s=>!s.Unidentified && (!subset || s.Lists.ContainsKey(o.Playlist))).ToList();
        if (scope.Count == 0) throw new UserMessage("В выбранном плейлисте нет треков.");
        if (o.Mode=="playlist" && !subset) throw new UserMessage("Выбери плейлист.");
        long Date(Song song) => subset ? song.Lists[o.Playlist] : song.Added;
        long Position(Song song) => subset ? song.Positions.GetValueOrDefault(o.Playlist) : song.Positions.Values.DefaultIfEmpty().Max();
        var saved = scope.Where(s=>s.Lists.Count>0);
        var newest = o.Mode is "recent" or "mix" ? (o.Order switch {
            "first" => saved.OrderBy(Position), "last" => saved.OrderByDescending(Position),
            _ => saved.Where(s=>Date(s)>0).OrderByDescending(Date).ThenByDescending(Position)
        }).Take(limit).ToArray() : [];
        var weighted = new Dictionary<string,double>();
        void Blend(IEnumerable<(Song song,double weight)> part,double portion)
        {
            if (portion <= 0) return;
            var positive = part.Where(p=>p.weight>0).ToList();
            double total = positive.Sum(p=>p.weight);
            foreach (var (s,w) in positive) weighted[s.Key] = weighted.GetValueOrDefault(s.Key) + w * portion / total;
        }
        static double PlayWeight(Song s) => Math.Log(1.0+s.Plays) * (1+Math.Log(1+s.Days)*0.25) * (s.Plays+2.0)/(s.Plays+2.0+s.Skips);
        var all = scope.Select(s=>(s,s.Lists.Count>0 ? 1.0 : s.Plays>0 ? 0.6 : 0));
        var often = scope.Where(s=>s.Plays>0).Select(s=>(s,PlayWeight(s)));
        var recent = newest.Select((s,i)=>(s,1-0.45*i/newest.Length));
        string label;
        switch (o.Mode)
        {
            case "recent":
                if (newest.Length==0) throw new UserMessage("Нет дат добавления. Укажи, где новые треки в списке, или загрузи CSV с колонкой Added At.");
                Blend(recent,1); label=$"Последние {newest.Length}"; break;
            case "frequent":
                if (!often.Any()) throw new UserMessage("Нет прослушиваний за этот период. Добавь историю Spotify или CSV с числом прослушиваний и выбери «Всё время».");
                Blend(often,1); label=o.Period>0?$"Часто слушаю · {o.Period} дн.":"Часто слушаю"; break;
            case "manual":
                var selected = o.Selected.ToHashSet();
                Blend(scope.Where(s=>selected.Contains(s.Key)).Select(s=>(s,1.0)),1);
                if (weighted.Count==0) throw new UserMessage("Отметь хотя бы один трек в медиатеке.");
                label="Мой выбор"; break;
            case "playlist": Blend(all,1); label="Плейлист"; break;
            case "mix":
                if (o.Mix.Length!=3 || !o.Mix.Any(x=>x>0)) throw new UserMessage("Увеличь хотя бы один приоритет.");
                if (o.Mix[1]>0 && !often.Any()) throw new UserMessage("Нет прослушиваний за этот период. Поставь «Часто слушаю» на 0 или импортируй историю.");
                if (o.Mix[2]>0 && newest.Length==0) throw new UserMessage("Укажи порядок добавления треков или поставь «Недавние» на 0.");
                Blend(all,o.Mix[0]); Blend(often,o.Mix[1]); Blend(recent,o.Mix[2]); label="Свой микс"; break;
            default: Blend(all,1); label="Вся медиатека"; break;
        }
        if (weighted.Count==0) throw new UserMessage("Нет треков для поиска. Импортируй плейлист или историю.");
        var max = weighted.Values.Max();
        var pool = scope.Where(s=>weighted.ContainsKey(s.Key)).Select(s=>new Seed(s,weighted[s.Key]/max)).ToList();
        return (pool,subset ? label+" · "+o.Playlist : label);
    }

    // Retain high-weight seeds and resample the rest for broad collections without flooding public APIs.
    public static Seed[] Sample(List<Seed> pool, Random random, int size=200,IReadOnlyDictionary<string,double>? feedback=null)
    {
        if(size<=0)return [];
        if (pool.Count<=size) return pool.OrderByDescending(x=>x.Weight).ToArray();
        var average=pool.Average(p=>p.Weight);
        var best = pool.OrderByDescending(s=>s.Weight).Take(size/3).Where(s=>s.Weight>average).ToList();
        if(size>=5 && feedback is {Count:>0})
        {
            // Give successful starting points another chance, within this
            // selection and language quota. Keep most slots open for discovery.
            var proven=pool.Except(best).Where(s=>feedback.GetValueOrDefault(s.Song.Key)>0)
                .OrderByDescending(s=>feedback[s.Song.Key]*s.Weight*(.5+random.NextDouble()))
                .Take(size/5).ToArray();
            best.AddRange(proven);
        }
        var counts = pool.GroupBy(x=>Format.Norm(x.Song.Artist)).ToDictionary(g=>g.Key,g=>g.Count());
        var rest = pool.Except(best).OrderBy(s=>-Math.Log(1-random.NextDouble()) * Math.Sqrt(counts[Format.Norm(s.Song.Artist)]) / s.Weight);
        return best.Concat(rest).Take(size).ToArray();
    }

    // Estimate P(like | score band) separately from similarity. 'Already know' is not a dislike.
    public static (int? Percent,int Count) Estimate(int score,IEnumerable<Vote> votes)
    {
        var rated = votes.Where(v=>v.Value is 1 or -1).ToArray();
        var near = rated.Where(v=>Math.Abs(v.Track.Score-score)<=7).ToArray();
        if (rated.Length < 40 || near.Length<15) return (null,near.Length);
        var mean = (rated.Count(x=>x.Value==1)+1.0)/(rated.Length+2);
        return ((int)Math.Round(100*(near.Count(v=>v.Value==1)+5*mean)/(near.Length+5)),near.Length);
    }
}

public sealed class Engine(Store store,Catalog? catalog=null)
{
    sealed record Match(Seed Seed, double Strength, string Origin,string Via);
    sealed class Candidate(Recommendation track)
    {
        public Recommendation Track { get; } = track;
        public Dictionary<string,Match> Matches { get; } = [];
        public HashSet<string> Origins { get; } = [];
        public double Rank;
        public bool AudioMatched;
        public string Artist {get;} = MusicProfile.ArtistKey(track.Artist);
        public bool Russian {get;} = MusicProfile.Russian(track);
    }

    // Older ratings may have no sound vector. Reuse only metadata already
    // available on this computer unless the user selects "По избранному".
    void LocalSound(bool demo,List<Song> songs,List<Vote> votes)
    {
        var missing=votes.Where(v=>v.Value is -1 or 1 && v.Track.Audio==null).Select(v=>v.Track).ToList();
        if(missing.Count==0)return;
        var saved=store.Cached("likes:audio:"+demo)?.Decode<Dictionary<string,AudioProfile>>();
        TasteProfile.MatchLocal(songs,missing,saved);
    }

    public async Task<Result> Find(bool demo, Options o, Action<string> status, CancellationToken ct, Random? random=null,
        IEnumerable<Track>? exclude=null)
    {
        random ??= Random.Shared;
        o.Filters.Validate();
        ct.ThrowIfCancellationRequested();
        var today=DateOnly.FromDateTime(DateTime.Today);
        var songs = store.Library(demo,o.Mode is "mix" or "frequent" ? o.Period : 0);
        var votes = store.Votes(demo);
        LocalSound(demo,songs,votes);
        var negatives=votes.Where(v=>v.Value==-1 && v.Reasons is {Length:>0}).ToArray();
        var blacklist=store.Blocklist(demo).Select(Catalog.SoundKey).ToHashSet();
        var voiceHints=store.VoiceHints(demo).ToDictionary(h=>MusicProfile.ArtistKey(h.Artist),h=>h.Voice);
        var cat = catalog??new Catalog(store);
        var focus=o.Mode=="artists"?new ArtistSearch(songs,o.Artists,o.Weights):null;
        bool discography=focus!=null && o.ArtistMode=="catalog";
        bool discovery=focus!=null && o.ArtistMode=="discovery";
        // Keep the requested mode in settings. With one distinct artist there
        // is nothing to intersect, so use the normal similarity ranking.
        bool intersection=focus is { Sources.Length: > 1 } && o.ArtistMode=="intersection";
        bool newArtists=!discography && (discovery || o.NewArtists);
        if(focus!=null)
        {
            if(discography && focus.Sources.All(s=>blacklist.Contains(Catalog.SoundKey(s.Name))))
                throw new UserMessage("Эти исполнители в чёрном списке. Список можно изменить в настройках.");
            status(discography?"Проверяю дискографии…":"Ищу связи для выбранных исполнителей…");
            await focus.Load(cat,o,status,ct);
        }
        var (pool,label) = focus==null?Strategy.Basis(songs,o,votes,blacklist):(focus.Basis(),focus.Label);
        if(focus!=null && (discography || discovery || intersection))
            label=(discography?"Песни артистов":discovery?"Открытия":"Пересечение")+
                " · "+string.Join(", ",focus.Sources.Select(s=>s.Name));
        if(o.Filters.Days>0)label+=$" · За {o.Filters.Days} дн.";
        if((o.Mode is "similar" or "likes" or "manual" || focus!=null && !discography && !pool.Any(s=>s.Song.Info?.Audio!=null))
            && pool.Any(s=>s.Song.Info?.Audio==null))
        {
            status("Проверяю звучание выбранных треков…");
            int before=pool.Count(s=>s.Song.Info?.Audio!=null);
            await cat.FillSourceAudio(pool,ct);
            if(o.Mode=="likes" && pool.Count(s=>s.Song.Info?.Audio!=null)>before)
            {
                var saved=pool.Where(s=>s.Song.Info?.Audio!=null).ToDictionary(s=>s.Song.Key,s=>s.Song.Info!.Audio!);
                store.Cache("likes:audio:"+demo,saved.AsJson(),7*86400);
                foreach(var v in votes.Where(v=>v.Value==1))v.Track.Audio??=saved.GetValueOrDefault(v.Track.Key);
            }
        }
        status($"Анализирую коллекцию · {pool.Count} треков");
        var profile=new MusicProfile(pool,o);
        var taste=new TasteProfile(songs,votes.Where(v=>!Discovery.Blocked(v.Track,blacklist)));
        var seeds=discography?Array.Empty<Seed>():profile.LookupTracks(o,random,o.Deep?400:200,taste.Sources);
        int count=Math.Clamp(o.Count,5,100);
        double variety=Math.Clamp(o.Variety/100.0,0,1);
        var artists = songs.SelectMany(ArtistSearch.Credits).ToHashSet();
        if(focus!=null)artists.UnionWith(focus.Sources.Select(s=>s.Key));
        if(o.Mode is "similar" or "likes")artists.UnionWith(profile.Artists.Keys);
        bool Familiar(Recommendation t)=>Discovery.Credits(t).Select(MusicProfile.ArtistKey).Any(artists.Contains);
        bool hideLibrary=focus==null || o.HideLibrary || newArtists || discography;
        var library=new RecordingIndex(songs);
        var filteredLibrary=new HashSet<string>();
        var filteredHistory=new HashSet<string>();
        var filteredRatings=new HashSet<string>();
        var ratings=new RecordingIndex(votes.Select(v=>v.Track));
        var omitted=exclude??[];
        if(o.Mode=="similar" && o.Reference!=null)omitted=omitted.Append(o.Reference);
        var excluded=new RecordingIndex(omitted);
        var ids = new HashSet<string>();
        var isrcs=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var history=o.HidePrevious || o.NeverRepeat?store.Seen(demo,o.NeverRepeat):[];
        bool Skip(Recommendation t)
        {
            if(excluded.Contains(t))return true;
            if(ratings.Contains(t)){filteredRatings.Add(t.Key);return true;}
            if(history.Count>0 && Discovery.Identities(t).Any(history.Contains)){filteredHistory.Add(t.Key);return true;}
            if(Discovery.Blocked(t,blacklist))return true;
            if(library.Contains(t))
            {
                t.InLibrary=true;
                if(hideLibrary){filteredLibrary.Add(t.Key);return true;}
            }
            return newArtists && Familiar(t);
        }
        status($"Учтено {pool.Count} треков · ищу связи для {seeds.Length} записей");
        var matches = await cat.Identify(seeds,ct);
        var neighbors = seeds.Select(_=>new List<Neighbor>()).ToArray();
        var groups = Enumerable.Range(0,seeds.Length).Where(i=>matches.ContainsKey(seeds[i].Song.Key))
            .GroupBy(i=>matches[seeds[i].Song.Key]).ToArray();
        int done=0;
        await Parallel.ForEachAsync(groups.Chunk(seeds.Length<=12 ? 3 : 8),new ParallelOptions { MaxDegreeOfParallelism=3,CancellationToken=ct },async (batch,token)=>
        {
            var batchIds=batch.Select(g=>g.Key).ToArray();
            var longTerm = await cat.Similar(batchIds,false,token);
            var refresh = batch.Where(g=>o.Deep || (o.Mode is "recent" or "mix" && g.First()<16) || !longTerm.ContainsKey(g.Key))
                .Select(g=>g.Key).ToArray();
            var recent = refresh.Length>0 ? await cat.Similar(refresh,true,token) : [];
            foreach (var group in batch)
            {
                var items=neighbors[group.First()];
                if (longTerm.TryGetValue(group.Key,out var normal)) items.AddRange(normal);
                if (recent.TryGetValue(group.Key,out var fresh)) items.AddRange(fresh);
            }
            status($"Сравниваю прослушивания · {Interlocked.Add(ref done,batch.Length)} из {groups.Length}");
        });
        ct.ThrowIfCancellationRequested();
        var candidates=new Dictionary<string,Candidate>();
        void Add(Seed seed,Neighbor n)
        {
            var t=n.Track;
            string key=t.Key;
            if(Skip(t))return;
            if(o.RussianShare==100&&!MusicProfile.Russian(t)||o.RussianShare==0&&MusicProfile.Russian(t))return;
            if(!candidates.TryGetValue(key,out var c))candidates[key]=c=new(t);
            else Discovery.Merge(c.Track,t);
            if(focus!=null)c.Origins.UnionWith(focus.Contributors(seed,n));
            double artistSupport=profile.Affinity(MusicProfile.ArtistKey(n.Radio?n.Origin:seed.Song.Artist));
            double weight=n.Strength*(.60+.40*Math.Sqrt(seed.Weight))*(.87+.13*artistSupport);
            if(!c.Matches.TryGetValue(seed.Song.Key,out var previous)||previous.Strength<weight)
                c.Matches[seed.Song.Key]=new(seed,weight,n.Radio?n.Origin:"",n.Via);
        }
        for(int i=0;i<seeds.Length;i++)foreach(var n in neighbors[i])Add(seeds[i],n);

        // Fetch artist stations even when ListenBrainz succeeds for a different part of the library.
        // Do not let its smaller Cyrillic catalog decide the language of the entire result.
        int budget=pool.Count switch {<=3=>3,<=20=>7,<=100=>14,_=>22};
        if(o.Deep)budget=36;
        else if(count>50)budget=22;
        else if(candidates.Count>=count*3 && profile.Target==0 && pool.Count<=3 && !o.Filters.Active())budget=0;
        List<Neighbor>[] stations;
        Seed[] stationSeeds;
        string[] stationNames;
        if(focus!=null)
        {
            stationNames=focus.Sources.Select(s=>s.Name).ToArray();
            stations=focus.Sources.Select(s=>s.Station).ToArray();
            // Keep each station's feedback separate even on a shared duet.
            stationSeeds=focus.Sources.Select(source=>new Seed(new Song{Artist=source.Name,Variant="artist:"+source.Key},focus.Weight(source.Key))).ToArray();
        }
        else
        {
            var anchors=profile.LookupArtists(o,votes,random,Math.Min(profile.Artists.Count,budget));
            stationNames=anchors.Select(a=>a.Artist.Name).ToArray();
            stations=new List<Neighbor>[anchors.Count];
            stationSeeds=anchors.Select(a=>a.Anchor).ToArray();
            int finished=0;
            await Parallel.ForEachAsync(Enumerable.Range(0,anchors.Count),new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async(i,token)=>
            {
                var (artist,seed)=anchors[i];
                stations[i]=await cat.ArtistRadio(artist.Name,token,seed.Song.Isrc,artist.Russian,
                    expand:(o.Deep || count>50) && anchors.Count<=4,adaptive:anchors.Count<=4);
                if(o.Filters.Days>0 && !newArtists && i<12)
                    stations[i].AddRange(await cat.Discography(artist.Name,seed.Song.Isrc,o.Filters.Days,o.Deep,token));
                status($"Ищу похожую музыку по исполнителям · {Interlocked.Increment(ref finished)} из {anchors.Count}");
            });
        }
        for(int i=0;i<stations.Length;i++)foreach(var n in stations[i])Add(stationSeeds[i],n);
        int? expandedPool=null;
        // A full radio response can contain no usable tracks at all. Check
        // after exclusions and keep headroom for duplicates, filters and swaps.
        if(!discography && stations.Length is >0 and <=4)
        {
            int target=profile.Target;
            bool thin=candidates.Count<count*1.5 || candidates.Values.Select(c=>c.Artist).Distinct().Count()<Math.Min(10,count/2)
                || target>=0 && (candidates.Values.Count(c=>c.Russian)<target || candidates.Values.Count(c=>!c.Russian)<count-target);
            bool needAll=o.Deep || thin || discovery || o.Filters.Active() || count>50;
            var expand=Enumerable.Range(0,stations.Length).Where(i=>needAll || focus!=null &&
                candidates.Values.Count(c=>c.Origins.Contains(focus.Sources[i].Key))<count*focus.Share(focus.Sources[i].Key)).ToArray();
            if(expand.Length>0)
            {
                status("Ищу ещё треки у похожих исполнителей…");
                int before=candidates.Count;
                bool Allowed(string name)=>!blacklist.Contains(Catalog.SoundKey(name)) &&
                    (!newArtists || !artists.Contains(MusicProfile.ArtistKey(name)));
                int perSource=(o.Deep?12:8)/expand.Length;
                var extra=new List<Neighbor>[stations.Length];
                await Parallel.ForEachAsync(expand,new ParallelOptions{MaxDegreeOfParallelism=2,CancellationToken=ct},async(i,token)=>{
                    var name=stationNames[i];
                    bool cyrillic=o.RussianShare!=0 && (target>0 || profile.Artists.GetValueOrDefault(MusicProfile.ArtistKey(name))?.Russian==true ||
                        MusicProfile.CyrillicTitle(name));
                    extra[i]=await cat.MoreLike(name,perSource,o.Deep,cyrillic,Allowed,token);
                });
                foreach(int i in expand)
                {
                    stations[i].AddRange(extra[i]);
                    foreach(var n in extra[i])Add(stationSeeds[i],n);
                }
                expandedPool=candidates.Count-before;
            }
        }
        if(o.Filters.Days>0 && !discography)
        {
            status("Проверяю новые релизы похожих исполнителей…");
            var sizes=stations.Select(s=>s.Count).ToArray();
            await cat.RecentPeers(stations,o.Filters.Days,o.Deep,blacklist,ct);
            for(int i=0;i<stations.Length;i++)foreach(var n in stations[i].Skip(sizes[i]))Add(stationSeeds[i],n);
        }
        ct.ThrowIfCancellationRequested();
        if (candidates.Count==0)
        {
            if(discography && filteredLibrary.Count>0)throw new UserMessage("В доступных релизах не осталось незнакомых треков. Попробуй глубокий поиск или добавь исполнителей.");
            if(discography && o.Filters.Days>0 && cat.Failures==0)
                throw new UserMessage($"За последние {o.Filters.Days} дн. в каталогах нет подходящих релизов. Увеличь период или добавь исполнителей.");
            if(filteredHistory.Count>0 || filteredRatings.Count>0)
                throw new UserMessage($"Свежих совпадений нет. Уже показывались: {filteredHistory.Count}, оценены или скрыты: {filteredRatings.Count}, "+
                    $"в медиатеке: {filteredLibrary.Count}. Попробуй "+(o.Deep?"добавить ещё одного исполнителя или изменить фильтры.":"включить глубокий поиск."));
            if(filteredLibrary.Count>0 || stations.Any(s=>s.Count>0))
                throw new UserMessage("Все найденные треки отсеяны. Проверь фильтры медиатеки, исполнителей, языка, чёрный список и историю.");
            if (cat.Failures>0) throw new UserMessage("Каталоги музыки не ответили. Проверь интернет и повтори поиск. Сохранённые подборки доступны в истории.");
            if(focus!=null)throw new UserMessage("По этим исполнителям нет совпадений. Проверь написание имени в каталоге или добавь треки исполнителя.");
            throw new UserMessage("Новых совпадений нет. Попробуй другой плейлист, отключи фильтры или добавь треки с точными названиями исполнителей.");
        }
        status($"Сравниваю исполнителей и жанры · {candidates.Count} кандидатов");
        double Familiarity(Candidate c)=>newArtists || discography?0:taste.Familiarity(c.Artist,variety);
        // Two stations can point at different tracks by the same artist. Keep this
        // secondary signal distinct from a match on the very same recording.
        var shared=intersection?candidates.Values.GroupBy(c=>c.Artist).ToDictionary(
            g=>g.Key,g=>g.SelectMany(c=>c.Origins).Distinct().ToArray()):null;
        foreach(var c in candidates.Values)
        {
            if(shared!=null && shared[c.Artist].Length>1)c.Track.SharedByArtist=focus!.Names(shared[c.Artist]);
            var links=c.Matches.Values;
            double support=links.Max(l=>l.Strength);
            var strongest=links.MaxBy(l=>l.Strength)!;
            double source=profile.Affinity(MusicProfile.ArtistKey(strongest.Origin.Length==0?strongest.Seed.Song.Artist:strongest.Origin));
            bool ownRelease=strongest.Origin.Length>0 && MusicProfile.ArtistKey(strongest.Origin)==c.Artist;
            var affinity=profile.Affinity(c.Artist);
            c.Rank=support+.19*Math.Log(links.Count)+.23*source+.08*affinity-.09*(ownRelease?1:0)
                +.12*Math.Tanh(taste.Artists.GetValueOrDefault(c.Artist)*.7)+Familiarity(c)/70+.045*random.NextDouble()
                +.16*Math.Max(0,c.Origins.Count-1)+(intersection && Discovery.Shared(c.Track) ? .32 : 0);
            // Reserve places for dated releases before older hits crowd them out.
            if(o.Filters.Days>0 && c.Track.Release is {} release)
                c.Rank+=release<=today && release>today.AddDays(-o.Filters.Days)?2:-2;
        }
        // Shortlist each language separately, with per-artist limits to preserve alternatives.
        IEnumerable<Candidate> Shortlist(IEnumerable<Candidate> group)
        {
            int limit=Math.Max(o.Deep?160:o.Filters.Active()?110:65,count*(o.Deep?4:2));
            int perArtist=discography?limit:o.Deep || o.Filters.Active()?12:5;
            var ranked=group.GroupBy(c=>c.Artist).SelectMany(g=>g.OrderByDescending(c=>c.Rank).Take(perArtist))
                .OrderByDescending(c=>c.Rank).ToList();
            if(focus==null)return ranked.Take(limit);
            var reserved=focus.Sources.SelectMany(s=>ranked.Where(c=>c.Origins.Contains(s.Key)).Take(limit/focus.Sources.Length));
            return reserved.Concat(ranked).Distinct().Take(limit);
        }
        var preliminary=candidates.Values.GroupBy(c=>c.Russian).SelectMany(Shortlist).ToArray();
        var tracks=preliminary.Select(c=>c.Track).ToArray();
        if(discovery || o.Filters.Popularity>0 || o.Filters.Days>0 || o.Filters.Voice!="")
        {
            status("Уточняю данные о релизах и исполнителях…");
            await cat.Enrich(tracks,discovery || o.Filters.Popularity>0,o.Filters.Days>0,o.Filters.Voice!="",ct);
        }
        status("Сверяю идентификаторы и музыкальные теги…");
        var editions=new Dictionary<string,string[]>();
        var linksTask=cat.SpotifyLinks(tracks,ct,editions);
        var tagsTask=cat.Tags(matches.Values.Concat(preliminary.Select(c=>c.Track.Mbid)),ct);
        await Task.WhenAll(linksTask,tagsTask);
        var tags=await tagsTask;
        status($"Сравниваю звучание · в основе {profile.WithAudio} записей с характеристиками");
        var features=await cat.AudioFeatures(tracks,ct);
        if(profile.WithAudio>0 && editions.Count>0 && features.Count>0)
            await cat.OtherEditions(tracks,editions,features,ct);
        int filteredSound=0,missingData=0;
        foreach (var c in preliminary)
        {
            ct.ThrowIfCancellationRequested();
            var links = c.Matches.Values.OrderByDescending(x=>x.Strength).ToArray();
            var first = links[0];
            var t = c.Track;
            if(focus!=null)t.RelatedArtists=focus.Names(c.Origins);
            var artistTags=profile.TopGenres(c.Artist);
            t.Tags = t.Tags.Concat(tags.GetValueOrDefault(t.Mbid,[])).Concat(artistTags).Distinct().ToArray();
            if(features.TryGetValue(t.Spotify,out var sound))t.Audio=sound;
            SoundFilters.Describe(t,voiceHints);
            if(!o.Filters.Allows(t,today))
            {
                if(o.Filters.MissingData(t))missingData++;
                filteredSound++;continue;
            }
            t.Sources = links.Select(x=>x.Seed.Song.Key).Take(5).ToArray();
            var common = links.Take(5).SelectMany(l=>tags.GetValueOrDefault(matches.GetValueOrDefault(l.Seed.Song.Key,""),[])
                .Concat(l.Seed.Song.Info?.Genres??[])).Intersect(t.Tags).Take(3).ToList();
            var positive = Math.Tanh(taste.Artists.GetValueOrDefault(c.Artist)*0.7)*10
                    + t.Tags.Select(tag=>taste.Tags.GetValueOrDefault(tag)).DefaultIfEmpty().Average()*9
                    + t.Sources.Average(key=>taste.Sources.GetValueOrDefault(key))*11;
            double agreement = 1 - Math.Exp(-links.Skip(1).Sum(x=>x.Strength)*.85);
            string artistKey=MusicProfile.ArtistKey(first.Origin.Length>0?first.Origin:first.Seed.Song.Artist);
            var origin=profile.Artists.GetValueOrDefault(artistKey);
            var collabs=origin?.Collaborators.GetValueOrDefault(c.Artist)??0;
            double artistFit=profile.Affinity(artistKey)*8+profile.Affinity(c.Artist)*4+Math.Min(5,Math.Log(1+collabs)*3);
            double style=profile.GenreAffinity(t.Tags)*4+Math.Min(2,common.Count)*2;
            double score = 35 + 34*first.Strength + 14*agreement + artistFit + style + positive
                +Math.Min(8,4*Math.Max(0,c.Origins.Count-1));
            Seed? closest=null;
            double commonFit=0;
            if(t.Audio!=null && profile.WithAudio>0)
            {
                var similar=profile.SoundMatch(t.Audio,first.Origin.Length==0?first.Seed:null,origin);
                bool direct=pool.Count==1 && o.Mode is "similar" or "manual" or "likes";
                score+=profile.SoundPoints(similar.Fit,direct);
                closest=similar.Fit>=.55?similar.Closest:null;
                if(intersection)
                {
                    (commonFit,t.SharedBySound)=profile.Intersection(t.Audio,focus!);
                    score+=commonFit*6;
                }
                c.AudioMatched=true;
            }
            else if(first.Origin.Length>0 && links.Length==1 && profile.WithAudio>0)score-=2;
            score-=Discovery.ReasonPenalty(t,negatives);
            t.Score = (int)Math.Clamp(Math.Round(score),15,99);
            (t.Probability,t.Votes) = Strategy.Estimate(t.Score,votes);
            var from = first.Seed.Song;
            List<string> why = [];
            if(focus!=null)why.Add("По исполнителям: "+string.Join(", ",t.RelatedArtists));
            if(intersection && t.RelatedArtists.Length>1)why.Add("Несколько источников рекомендуют эту запись");
            else if(intersection && t.SharedByArtist.Length>1)why.Add("Этот исполнитель встречается в рекомендациях по запросам: "+string.Join(", ",t.SharedByArtist));
            if(t.SharedBySound.Length>1)why.Add("По звучанию близко к песням нескольких артистов: "+string.Join(", ",t.SharedBySound));
            if(discovery && t.Fans!=null)why.Add($"Новый для тебя исполнитель · подписчиков в Deezer: {t.Fans:N0}");
            if(first.Origin.Length==0)why.Add($"ListenBrainz: слушают вместе с «{from.Title}» — {from.Artist}");
            else if(first.Via!="")why.Add(first.Via);
            else if(focus==null)why.Add($"По исполнителю {first.Origin} · в основе треков с его участием: {origin?.Songs.Count??1}");
            else why.Add(discography?$"Релиз с участием {first.Origin}, которого нет в медиатеке":$"Рекомендация из каталога по запросу «{first.Origin}»");
            if(closest is not null)
            {
                why.Add($"Близко к «{closest.Song.Title}» — {closest.Song.Artist} по темпу, энергии и другим характеристикам · {t.Audio!.Tempo:0} BPM");
                t.Sources=t.Sources.Append(closest.Song.Key).Distinct().ToArray();
            }
            var more=links.Skip(1).Where(x=>x.Seed.Song.Title!="").Take(2).Select(x=>x.Seed.Song.Title).ToArray();
            if (more.Length>0) why.Add("Ещё совпадения: "+string.Join(", ",more));
            if (common.Count>0) why.Add("Общие теги: "+string.Join(", ",common));
            if (from.Plays>0 && (o.Mode is "frequent" or "mix")) why.Add($"Прослушиваний «{from.Title}»: {from.Plays}");
            if (positive>1) why.Add("Похожая музыка получала от тебя положительные оценки");
            var (soundPoints,favorite)=taste.Sound(t.Audio);
            double familiar=Familiarity(c);
            if(favorite!=null && favorite.Key!=closest?.Song.Key)
                why.Add($"По звучанию похоже на «{favorite.Title}» — {favorite.Artist} из избранного");
            if(familiar>=2)why.Add("Ты чаще ставишь лайки песням исполнителей из медиатеки");
            t.Reasons = why.ToArray();
            // Keep the match percentage independent of ordering preferences.
            // Avoid counting the very same favorites twice in their own mode.
            double personal=familiar+(o.Mode=="likes" && soundPoints>0?0:soundPoints);
            c.Rank = score + personal - (artists.Contains(c.Artist) ? 10*variety : 0) + random.NextDouble()*variety*4;
            if(intersection)c.Rank+=(t.RelatedArtists.Length>1?32:t.SharedByArtist.Length>1?14:0)+commonFit*22;
            if(discovery && t.Fans is int fans)c.Rank+=Math.Clamp(5-Math.Log10(1.0+fans),-2,3)*7;
            if(discography && t.Credits.Length>0)c.Rank+=7;
            if(o.Filters.Days>0 && t.Release is {} release)c.Rank+=10*(1-(today.DayNumber-release.DayNumber)/(double)o.Filters.Days);
        }
        // Re-rank greedily for diversity. Never alter the displayed similarity to manufacture variety.
        var selected = new List<Recommendation>();
        var repeats = new Dictionary<string,int>();
        var taken = new Dictionary<string,int>();
        var coverage = new Dictionary<string,int>();
        var remaining = preliminary.Where(c=>c.Track.Score>0 && !Skip(c.Track)).ToList();
        if(remaining.Count==0 && filteredSound>0)
            throw new UserMessage($"Нет совпадений. Проверено треков: {filteredSound}, из них с неполными данными: {missingData}. "+
                (o.Filters.Voice is "female" or "male"?"Попробуй «Мои отметки вокала» в фильтрах или выбери «Любой».":
                "Попробуй расширить диапазон, снять один фильтр или включить глубокий поиск."));
        int cyr=0,finalAudio=0;
        while (remaining.Count>0 && selected.Count<count)
        {
            bool wantCyr=profile.Target>=0 && (int)Math.Round((selected.Count+1)*profile.Target/(double)count,MidpointRounding.AwayFromZero)>cyr;
            var eligible=profile.Target>=0 && remaining.Any(c=>c.Russian==wantCyr)?remaining.Where(c=>c.Russian==wantCyr):remaining;
            // When several sources lead to a song it contributes to each. Rotate
            // through the least represented sources before taking further repeats.
            if(focus!=null && focus.Sources.Length>1)
            {
                double Turn(string k)=>(coverage.GetValueOrDefault(k)+.5)/focus.Weight(k);
                double least=eligible.SelectMany(c=>c.Origins).Min(Turn);
                eligible=eligible.Where(c=>c.Origins.Any(k=>Turn(k)==least));
            }
            var pick = eligible.MaxBy(c=>c.Rank-(discography?0:(.27+variety)*(repeats.GetValueOrDefault(c.Artist)*21 + taken.GetValueOrDefault(c.Track.Sources[0])*5)))!;
            remaining.Remove(pick);
            if(pick.Track.Spotify!=""&&!ids.Add(pick.Track.Spotify))continue;
            if(pick.Track.Isrc!=""&&!isrcs.Add(pick.Track.Isrc))continue;
            if(pick.Russian)cyr++;
            if(pick.AudioMatched)finalAudio++;
            repeats[pick.Artist] = repeats.GetValueOrDefault(pick.Artist)+1;
            var source = pick.Track.Sources[0];
            taken[source] = taken.GetValueOrDefault(source)+1;
            foreach(var key in pick.Origins)coverage[key]=coverage.GetValueOrDefault(key)+1;
            selected.Add(pick.Track);
        }
        var final = selected.ToArray();
        if (final.Length==0) throw new UserMessage("После проверки совпадений не осталось треков. Расширь выбор или измени фильтры.");
        int found = neighbors.Count(n=>n.Count>0);
        string notice=profile.Target>=0 && cyr!=profile.Target?"Каталоги не дали достаточно совпадений для выбранной доли.":"";
        if(final.Length<count)notice+=$" Подошло {final.Length} из запрошенных {count}.";
        if(intersection && !final.Any(Discovery.Shared))notice+=" Общих совпадений нет. Показаны ближайшие по каждому исполнителю.";
        if(discovery && final.All(t=>t.Fans==null))notice+=" Популярность неизвестна. Показаны новые для тебя исполнители.";
        if(cat.Failures>0 && (found==0 || stations.Length>0 && stations.All(s=>s.Count==0)))
            notice=(notice+" Часть каталогов недоступна.").Trim();
        var contributions=focus?.Contributions(final);
        var missing=contributions?.Where(s=>s.Recommendations==0).Select(s=>s.Name).ToArray();
        if(missing is {Length:>0})notice=(notice+" В подборке нет совпадений для: "+string.Join(", ",missing)+".").Trim();
        var stats=new Analysis(profile.Artists.Count,profile.WithAudio,profile.WithGenres,profile.Cyrillic,profile.Target,cyr,
            stations.Length,stations.Count(s=>s.Count>0),preliminary.Count(c=>c.AudioMatched),finalAudio,votes.Count(v=>Math.Abs(v.Value)==1),
            contributions,filteredLibrary.Count,hideLibrary,o.Deep,filteredSound,final.Count(Discovery.Shared),MissingData:missingData,
            SoundRatings:taste.SoundRatings,FilteredHistory:filteredHistory.Count,FilteredRatings:filteredRatings.Count,ExpandedPool:expandedPool);
        return new(final,pool.Count,seeds.Length,found,candidates.Count,label,Format.Now,notice.Trim(),stats)
        {
            Alternates=remaining.OrderByDescending(c=>c.Rank).Select(c=>c.Track)
                .Where(t=>!ids.Contains(t.Spotify) && !isrcs.Contains(t.Isrc)).Take(20).ToArray()
        };
    }

    public async Task<Result> Replace(bool demo,long id,string key,Action<string> status,CancellationToken ct)
    {
        var (run,raw)=store.LatestForEdit(demo,id);
        int index=Array.FindIndex(run.Tracks,t=>t.Key==key);
        if(index<0)throw new UserMessage("Трек уже заменён. Открой текущую подборку заново.");
        var original=run.Tracks[index];
        var opts=store.Settings(demo);
        var blocked=store.Blocklist(demo).Select(Catalog.SoundKey).ToHashSet();
        var exclude=run.AllShown().ToArray();
        var seen=opts.HidePrevious || opts.NeverRepeat?store.Seen(demo,opts.NeverRepeat):[];
        var votes=store.Votes(demo);
        var rejected=new RecordingIndex(exclude.Concat(votes.Select(x=>x.Track)));
        var library=store.Library(demo);
        var owned=new RecordingIndex(library);
        var familiar=library.SelectMany(ArtistSearch.Credits).ToHashSet();
        if(opts.Mode=="likes")familiar.UnionWith(votes.Where(v=>v.Value==1)
            .SelectMany(v=>Discovery.Credits(v.Track)).Select(MusicProfile.ArtistKey));
        var fresh=opts.Mode=="artists" && opts.ArtistMode=="catalog"?false:opts.NewArtists || opts.Mode=="artists" && opts.ArtistMode=="discovery";
        var today=DateOnly.FromDateTime(DateTime.Today);
        bool Eligible(Recommendation t)=>!rejected.Contains(t) && !Discovery.Blocked(t,blocked) &&
            !Discovery.Identities(t).Any(seen.Contains) && opts.Filters.Allows(t,today) &&
            (!(run.Analysis?.HideLibrary??true) || !owned.Contains(t)) &&
            (!fresh || !Discovery.Credits(t).Select(MusicProfile.ArtistKey).Any(familiar.Contains));
        status("Выбираю замену из подходящих треков…");
        var hints=store.VoiceHints(demo).ToDictionary(h=>MusicProfile.ArtistKey(h.Artist),h=>h.Voice);
        foreach(var candidate in run.Alternates)SoundFilters.Describe(candidate,hints);
        var alternatives=run.Alternates.Where(Eligible).ToArray();
        if(alternatives.Length==0)
        {
            var extra=await Find(demo,opts,status,ct,exclude:exclude);
            alternatives=extra.Tracks.Concat(extra.Alternates).Where(Eligible).ToArray();
        }
        var next=alternatives.OrderByDescending(t=>t.RelatedArtists.Intersect(original.RelatedArtists).Any())
            .ThenByDescending(t=>MusicProfile.Russian(t)==MusicProfile.Russian(original)).FirstOrDefault();
        if(next==null)throw new UserMessage("Для этой подборки больше нет подходящих замен. Остальные треки сохранены.");
        next.InLibrary=owned.Contains(next);
        var revised=run with {Alternates=alternatives.Where(t=>t!=next).Take(20).ToArray(),Notice=""};
        return Swap(demo,id,raw,revised,index,next,false,ct);
    }

    public Result Restore(bool demo,long id,string key,string previous,CancellationToken ct)
    {
        var (run,raw)=store.LatestForEdit(demo,id);
        int index=Array.FindIndex(run.Tracks,t=>t.Key==key);
        // A restore can only select a stored recording from this exact slot.
        if(index<0 || run.Replaced.FirstOrDefault(r=>r.Index==index && r.Track.Key==previous) is not {} entry)
            throw new UserMessage("Эта замена уже изменилась. Открой текущую подборку заново.");
        return Swap(demo,id,raw,run,index,entry.Track,true,ct);
    }

    Result Swap(bool demo,long id,string raw,Result run,int index,Recommendation next,bool restoring,CancellationToken ct)
    {
        var tracks=run.Tracks.ToArray();
        var original=tracks[index];
        tracks[index]=next;
        var analysis=run.Analysis;
        if(analysis!=null)analysis=analysis with {
            Replacements=analysis.Replacements+(restoring?0:1),Returned=tracks.Count(MusicProfile.Russian),
            FinalAudio=analysis.WithAudio==0?0:tracks.Count(t=>t.Audio!=null),Shared=tracks.Count(Discovery.Shared),
            ArtistSources=analysis.ArtistSources?.Select(a=>a with {Recommendations=tracks.Count(t=>t.RelatedArtists.Contains(a.Name))}).ToArray()
        };
        // Keep the displaced track available even when the user switches back.
        var updated=run with {Tracks=tracks,Analysis=analysis,
            Replaced=[new(index,original),..run.Replaced.Where(r=>r.Track.Key!=next.Key)]};
        ct.ThrowIfCancellationRequested();
        store.UpdateLatest(demo,id,raw,updated,next);
        return updated;
    }
}
