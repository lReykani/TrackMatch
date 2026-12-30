using Microsoft.Data.Sqlite;

namespace TrackMatch;

public sealed class Store
{
    readonly string connectionString;
    public Store(string folder)
    {
        Directory.CreateDirectory(folder);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "library.db"), Pooling = false }.ToString();
        using var c = Open();
        c.Exec("""
            PRAGMA journal_mode=WAL;
            PRAGMA secure_delete=ON;
            CREATE TABLE IF NOT EXISTS library (key TEXT PRIMARY KEY, json TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS listens (key TEXT, stamp INTEGER, duration INTEGER, skip INTEGER, PRIMARY KEY(key,stamp,duration));
            CREATE TABLE IF NOT EXISTS runs (id INTEGER PRIMARY KEY, demo INTEGER, time INTEGER, label TEXT, count INTEGER, json TEXT);
            CREATE TABLE IF NOT EXISTS votes (demo INTEGER, key TEXT, time INTEGER, json TEXT, PRIMARY KEY(demo,key));
            CREATE TABLE IF NOT EXISTS cache (key TEXT PRIMARY KEY, until INTEGER, json TEXT);
            CREATE TABLE IF NOT EXISTS settings (key TEXT PRIMARY KEY, json TEXT);
            CREATE TABLE IF NOT EXISTS seen_tracks (demo INTEGER, identity TEXT, PRIMARY KEY(demo,identity)) WITHOUT ROWID;
            DELETE FROM cache WHERE until < unixepoch();
            """);
        // Upgrade both profiles from their retained history, without rewriting old runs.
        if(c.Scalar("SELECT 1 FROM runs LIMIT 1")!=null && c.Scalar("SELECT 1 FROM seen_tracks LIMIT 1")==null)
        {
            var runs=new List<(bool,Result)>();
            using(var read=c.Cmd("SELECT demo,json FROM runs"))
            using(var rows=read.ExecuteReader())
                while(rows.Read())runs.Add((rows.GetBoolean(0),rows.GetString(1).Decode<Result>()));
            using var tx=c.BeginTransaction();
            foreach(var (demo,run) in runs)Remember(c,tx,demo,run.AllShown());
            tx.Commit();
        }
    }
    SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }
    public bool IsEmpty()
    {
        using var db = Open();
        return db.Scalar("SELECT 1 FROM library LIMIT 1") is null;
    }
    static Dictionary<string, Song> BaseLibrary(SqliteConnection db)
    {
        using var cmd = db.Cmd("SELECT key,json FROM library ORDER BY rowid");
        using var rows = cmd.ExecuteReader();
        var songs = new Dictionary<string, Song>();
        while (rows.Read()) songs.Add(rows.GetString(0), rows.GetString(1).Decode<Song>());
        return songs;
    }
    internal static Func<List<Song>>? LocalDemo {get;set;}
    public List<Song> Library(bool demo, int period = 0)
    {
        var cutoff = period == 0 ? 0 : Format.Now - Math.Clamp(period, 1, 3650) * 86400L;
        if (demo)
        {
            var demoSongs = LocalDemo?.Invoke() ?? [];
            foreach (var s in demoSongs.Where(s => s.Last < cutoff)) s.Plays = 0;
            return demoSongs;
        }
        using var db = Open();
        var songs = BaseLibrary(db);
        if (period > 0) foreach (var s in songs.Values) s.Plays = 0;
        using var cmd = db.Cmd("""
            SELECT key,sum(1-skip),sum(skip),max(stamp),count(distinct case when skip=0 then stamp/86400 end)
            FROM listens WHERE stamp >= $0 GROUP BY key
            """, cutoff);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (!songs.TryGetValue(r.GetString(0), out var s)) continue;
            s.Plays = Math.Max(r.GetInt32(1), s.Plays);
            s.Skips = r.GetInt32(2);
            s.Last = r.GetInt64(3);
            s.Days = r.GetInt32(4);
        }
        return songs.Values.ToList();
    }
    public ImportReport Import(Action<Importer> read, CancellationToken ct)
    {
        using var db = Open();
        var songs = BaseLibrary(db);
        var start = songs.Count;
        using var tx = db.BeginTransaction();
        using var write = db.Cmd("INSERT OR IGNORE INTO listens VALUES ($0,$1,$2,$3)", "", 0L, 0, 0);
        write.Transaction = tx;
        var input = new Importer(songs, (key, stamp, ms, skip) =>
        {
            // Spotify's basic history only stores the end minute. This also deduplicates overlapping archives.
            write.Parameters[0].Value = key;
            write.Parameters[1].Value = stamp - stamp % 60;
            write.Parameters[2].Value = ms;
            write.Parameters[3].Value = skip ? 1 : 0;
            return write.ExecuteNonQuery();
        }, ct);
        read(input);
        if (input.Changed.Count == 0) throw new UserMessage("Не нашлось музыкальных треков. Выбери архив Spotify, JSON, CSV или список в формате «Исполнитель — Трек».");
        using var save = db.Cmd("INSERT INTO library VALUES ($0,$1) ON CONFLICT(key) DO UPDATE SET json=excluded.json", "", "");
        save.Transaction = tx;
        foreach (var key in input.Changed)
        {
            ct.ThrowIfCancellationRequested();
            save.Parameters[0].Value = key;
            save.Parameters[1].Value = songs[key].AsJson();
            save.ExecuteNonQuery();
        }
        tx.Commit();
        return new(songs.Count - start, input.Changed.Count, input.NewListens, input.Errors, songs.Count,input.Entries,input.Incomplete);
    }
    public List<Vote> Votes(bool demo)
    {
        using var db = Open();
        using var cmd = db.Cmd("SELECT json FROM votes WHERE demo=$0 ORDER BY time DESC,rowid DESC", demo);
        using var r = cmd.ExecuteReader();
        var votes = new List<Vote>();
        while (r.Read()) votes.Add(r.GetString(0).Decode<Vote>());
        return votes;
    }
    // Attach missing metadata to existing rows by Spotify ID. Never touch membership, history or ratings.
    public int Enrich(IEnumerable<string> files,CancellationToken ct)
    {
        Dictionary<string,Song> parsed=[];
        var importer=new Importer(parsed,(_,_,_,_)=>0,ct);
        importer.Files(files,_=>{});
        if(importer.Errors>0)throw new InvalidDataException($"CSV errors: {importer.Errors}");
        var metadata=parsed.Values.Where(s=>s.Spotify!=""&&s.Info!=null).ToDictionary(s=>s.Spotify,s=>s.Info);
        using var db=Open();
        using var tx=db.BeginTransaction();
        var rows=new List<(string Key,Song Song)>();
        using(var read=db.Cmd("SELECT key,json FROM library"))
        {
            read.Transaction=tx;
            using var reader=read.ExecuteReader();
            while(reader.Read())rows.Add((reader.GetString(0),reader.GetString(1).Decode<Song>()));
        }
        using var update=db.Cmd("UPDATE library SET json=$0 WHERE key=$1","","");
        update.Transaction=tx;
        int saved=0;
        foreach(var (key,song) in rows)
        {
            ct.ThrowIfCancellationRequested();
            if(!metadata.TryGetValue(song.Spotify,out var info))continue;
            song.Info=info;
            update.Parameters[0].Value=song.AsJson();update.Parameters[1].Value=key;
            saved+=update.ExecuteNonQuery();
        }
        tx.Commit();
        return saved;
    }
    public void Rate(bool demo, Recommendation track, int value,string[]? reasons=null)
    {
        if (!track.IsValid() || value is < -1 or > 2) throw new UserMessage("Неверная оценка.");
        using var db = Open();
        if (value == 0) db.Exec("DELETE FROM votes WHERE demo=$0 AND key=$1", demo, track.Key);
        else
        {
            var chosen=value==-1?reasons?.Intersect(Discovery.Feedback).ToArray():null;
            db.Exec("INSERT OR REPLACE INTO votes VALUES ($0,$1,$2,$3)",demo,track.Key,Format.Now,new Vote(track,value,Format.Now,chosen).AsJson());
        }
    }
    public List<Run> History(bool demo)
    {
        using var db = Open();
        using var cmd = db.Cmd("SELECT id,label,time,count FROM runs WHERE demo=$0 ORDER BY id DESC",demo);
        using var r = cmd.ExecuteReader();
        var runs = new List<Run>();
        while (r.Read()) runs.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt32(3)));
        return runs;
    }
    public Result? GetRun(bool demo, long id = 0)
    {
        using var db = Open();
        var raw = db.Scalar("SELECT json FROM runs WHERE demo=$0 AND ($1=0 OR id=$1) ORDER BY id DESC LIMIT 1",demo,id);
        return raw?.Decode<Result>();
    }
    public HashSet<string> Seen(bool demo,bool all=false)
    {
        using var db = Open();
        using var cmd = db.Cmd(all?"SELECT identity FROM seen_tracks WHERE demo=$0":"SELECT json FROM runs WHERE demo=$0 ORDER BY id DESC LIMIT 10",demo);
        using var r = cmd.ExecuteReader();
        HashSet<string> seen = [];
        while (r.Read())
        {
            if(all)seen.Add(r.GetString(0));
            else
            {
                var run=r.GetString(0).Decode<Result>();
                seen.UnionWith(run.AllShown().SelectMany(Discovery.Identities));
            }
        }
        return seen;
    }
    static void Remember(SqliteConnection db,SqliteTransaction tx,bool demo,IEnumerable<Track> tracks)
    {
        using var add=db.Cmd("INSERT OR IGNORE INTO seen_tracks VALUES ($0,$1)",demo,"");
        add.Transaction=tx;
        foreach(var key in tracks.SelectMany(Discovery.Identities).Distinct())
        {
            add.Parameters[1].Value=key;
            add.ExecuteNonQuery();
        }
    }
    public void Save(bool demo, Result result, Options options)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.Cmd("""
            INSERT INTO runs(demo,time,label,count,json) VALUES ($0,$1,$2,$3,$4);
            DELETE FROM runs WHERE demo=$0 AND id NOT IN (SELECT id FROM runs WHERE demo=$0 ORDER BY id DESC LIMIT 60);
            INSERT OR REPLACE INTO settings VALUES ($5,$6);
            """,demo,result.Time,result.Label,result.Tracks.Length,result.AsJson(),"options"+demo,options.AsJson());
        cmd.Transaction = tx;
        cmd.ExecuteNonQuery();
        Remember(db,tx,demo,result.AllShown());
        tx.Commit();
    }
    public (Result Run,string Raw) LatestForEdit(bool demo,long id)
    {
        using var db=Open();
        var raw=db.Scalar("SELECT json FROM runs WHERE id=$0 AND demo=$1 AND id=(SELECT max(id) FROM runs WHERE demo=$1)",id,demo);
        if(raw==null)throw new UserMessage("Для замены открой текущую подборку.");
        return (raw.Decode<Result>(),raw);
    }
    public void UpdateLatest(bool demo,long id,string previous,Result result,Recommendation added)
    {
        using var db=Open();
        using var tx=db.BeginTransaction();
        // A fallback search can take time; don't overwrite edits from another window.
        using var update=db.Cmd("UPDATE runs SET json=$0 WHERE id=$1 AND demo=$2 AND id=(SELECT max(id) FROM runs WHERE demo=$2) AND json=$3",result.AsJson(),id,demo,previous);
        update.Transaction=tx;
        if(update.ExecuteNonQuery()!=1)throw new UserMessage("Подборка уже изменилась. Открой её заново.");
        Remember(db,tx,demo,[added]);
        tx.Commit();
    }
    T Setting<T>(string key,T fallback)
    {
        using var db=Open();
        var text=db.Scalar("SELECT json FROM settings WHERE key=$0",key);
        return text==null?fallback:text.Decode<T>();
    }
    void Set(string key,object value)
    {
        using var db=Open();
        db.Exec("INSERT OR REPLACE INTO settings VALUES ($0,$1)",key,value.AsJson());
    }
    public string SpotifyClientId { get=>Setting("spotifyClient",""); set=>Set("spotifyClient",value); }
    public bool AutoUpdates
    {
        get=>Setting("autoUpdates",true);
        set
        {
            if(!value)Set("autoInstall",false);
            Set("autoUpdates",value);
        }
    }
    public bool AutoInstall
    {
        get=>Setting("autoInstall",false) && AutoUpdates;
        set=>Set("autoInstall",value && AutoUpdates);
    }
    public VoiceHint[] VoiceHints(bool demo)=>Setting<VoiceHint[]>("voices"+demo,[]);
    public VoiceHint[] SetVoice(bool demo,string artist,string voice)
    {
        var key=MusicProfile.ArtistKey(artist);
        if(key=="" || artist.Length>400 || voice is not ("" or "female" or "male" or "mixed" or "instrumental"))
            throw new UserMessage("Проверь имя исполнителя и тип вокала.");
        var entries=VoiceHints(demo).Where(x=>MusicProfile.ArtistKey(x.Artist)!=key).ToList();
        if(voice!="")entries.Insert(0,new(artist.Trim(),voice));
        Set("voices"+demo,entries);
        return entries.ToArray();
    }
    public string[] Blocklist(bool demo)=>Setting<string[]>("blocked"+demo,[]);
    public string[] Block(bool demo,string artist,bool block)
    {
        var key=Catalog.SoundKey(artist);
        if(key=="" || artist.Length>400)throw new UserMessage("Укажи имя исполнителя.");
        var entries=Blocklist(demo).Where(s=>Catalog.SoundKey(s)!=key).ToList();
        if(block)entries.Add(artist.Trim());
        var result=entries.Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        Set("blocked"+demo,result);
        return result;
    }
    public Preset[] Presets(bool demo)=>Setting<Preset[]>("presets"+demo,[]);
    public Preset[] Preset(bool demo,string name,Options? options)
    {
        name=name.Trim();
        if(name.Length is 0 or >60)throw new UserMessage("Название пресета должно содержать от 1 до 60 символов.");
        var entries=Presets(demo).Where(p=>!p.Name.Equals(name,StringComparison.OrdinalIgnoreCase)).ToList();
        if(options!=null)
        {
            options.Filters.Validate();
            if(options.Mode=="artists")_ = new ArtistSearch([],options.Artists,options.Weights);
            entries.Insert(0,new(name,options with {Selected=options.Mode=="manual"?options.Selected:[],
                Reference=options.Mode=="similar"?options.Reference:null}));
        }
        Set("presets"+demo,entries);
        return entries.ToArray();
    }
    public Options Settings(bool demo)
    {
        using var db = Open();
        return db.Scalar("SELECT json FROM settings WHERE key=$0", "options"+demo)?.Decode<Options>() ?? new();
    }
    public string? Cached(string key)
    {
        using var db = Open();
        return db.Scalar("SELECT json FROM cache WHERE key=$0 AND until>$1",key,Format.Now);
    }
    public void Cache(string key, string json, int lifetime)
    {
        using var db = Open();
        db.Exec("INSERT OR REPLACE INTO cache VALUES ($0,$1,$2)", key, Format.Now+lifetime, json);
    }
    public void Clear()
    {
        using var db = Open();
        // Clearing music and personal data must not re-enable background requests.
        db.Exec("BEGIN; DELETE FROM library; DELETE FROM listens; DELETE FROM votes; DELETE FROM runs; DELETE FROM seen_tracks; DELETE FROM cache; DELETE FROM settings WHERE key NOT IN ('autoUpdates','autoInstall'); COMMIT; VACUUM; PRAGMA wal_checkpoint(TRUNCATE);");
    }
}

static class DbHelpers
{
    public static SqliteCommand Cmd(this SqliteConnection db, string sql, params object[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i=0; i<args.Length; i++) cmd.Parameters.AddWithValue("$"+i,args[i]);
        return cmd;
    }
    public static void Exec(this SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = db.Cmd(sql,args);
        cmd.ExecuteNonQuery();
    }
    public static string? Scalar(this SqliteConnection db, string sql, params object[] args)
    {
        using var cmd = db.Cmd(sql,args);
        return cmd.ExecuteScalar()?.ToString();
    }
}
