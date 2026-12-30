using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace TrackMatch;

public record ImportReport(int Added, int Matched, int Listens, int Errors, int Total, int Entries, int Incomplete);

public sealed class Importer(Dictionary<string,Song> library, Func<string,long,int,bool,int> listen, CancellationToken ct)
{
    public readonly HashSet<string> Changed = [];
    public int NewListens { get; private set; }
    public int Errors { get; private set; }
    public int Entries { get; private set; }
    public int Incomplete { get; private set; }
    readonly Dictionary<(string Key,string List),Occurrence> firstOccurrence = [];
    const string Liked = "Любимые треки";
    const long FileLimit = 180L * 1024 * 1024;
    long bytes;
    long position = library.Values.SelectMany(s=>s.Positions.Values).DefaultIfEmpty().Max();
    readonly Dictionary<string,Song> bySpotify = library.Values.Where(s=>s.Spotify!="")
        .GroupBy(s=>s.Spotify).ToDictionary(g=>g.Key,g=>g.First());

    // During a verified repair only, rebuild membership of the named exports. Old editions
    // may have been attached to the wrong list by the original title-only deduplication.
    public void RebuildLists(IEnumerable<string> labels)
    {
        var names=labels.ToHashSet();
        foreach (var (key,song) in library)
        {
            if (!song.Lists.Keys.Any(names.Contains)) continue;
            foreach (var label in names)
            {
                song.Lists.Remove(label);
                song.Positions.Remove(label);
                song.Occurrences?.Remove(label);
            }
            song.Added=song.Lists.Values.DefaultIfEmpty().Max();
            Changed.Add(key);
        }
    }

    public int PlaylistSize(string label) => library.Values.Where(t=>t.Lists.ContainsKey(label))
        .Sum(t=>t.Occurrences?.GetValueOrDefault(label)?.Count??1);

    public void Files(IEnumerable<string> files, Action<string> status)
    {
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            using var file = File.OpenRead(path);
            if (Path.GetExtension(path).Equals(".zip",StringComparison.OrdinalIgnoreCase))
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                // Only read music-related files. Other account data (including addresses and payments) is skipped.
                foreach (var e in zip.Entries)
                {
                    var n = Format.Norm(Path.GetFileNameWithoutExtension(e.Name));
                    var ext = Path.GetExtension(e.Name).ToLowerInvariant();
                    if (ext != ".csv" && !(ext == ".json" && (n.StartsWith("playlist") || n.StartsWith("yourlibrary")
                        || n.StartsWith("streaminghistory") || n.StartsWith("endsong") || n.StartsWith("likedtracks") || n.StartsWith("savedtracks")))) continue;
                    if (n.Contains("podcast") || n.Contains("video")) continue;
                    ct.ThrowIfCancellationRequested();
                    using var stream = e.Open();
                    Read(stream, e.Name, e.Length, status);
                }
            }
            else Read(file,Path.GetFileName(path),file.Length,status);
        }
    }
    void Read(Stream input, string name, long size, Action<string> status)
    {
        if (size > FileLimit || (bytes += size) > FileLimit * 10)
            throw new UserMessage("Файл слишком большой. Импортируй историю частями (до 180 МБ на один JSON). ");
        status("Читаю «" + name + "»…");
        var label = Path.GetFileNameWithoutExtension(name);
        try
        {
            if (name.EndsWith(".json",StringComparison.OrdinalIgnoreCase))
            {
                using var doc = JsonDocument.Parse(input);
                Json(doc.RootElement,label);
            }
            else
            {
                using var reader = new StreamReader(input,Encoding.UTF8,detectEncodingFromByteOrderMarks:true);
                Text(reader.ReadToEnd(),label);
            }
        }
        catch (JsonException) { Errors++; }
    }
    Song? Add(string artist, string title, string album, string spotify, string? list, long date=0, int plays=0,
        string isrc="", bool unidentified=false, string variant="")
    {
        ct.ThrowIfCancellationRequested();
        var song = new Song { Artist = artist.Trim(), Title = title.Trim(), Album = album.Trim(), Spotify = Format.SpotifyId(spotify),
            Unidentified=unidentified, Variant=variant };
        if (!song.IsValid()) { Errors++; return null; }
        if (!bySpotify.TryGetValue(song.Spotify,out var existing))
        {
            // Keep the legacy key of a local file already imported in v1.1.
            if (variant.StartsWith("local:",StringComparison.Ordinal) && library.TryGetValue(Format.Id(artist,title),out var legacy)
                && legacy.Spotify=="" && legacy.Title==title && legacy.Artist==artist) song.Variant="";
            if (library.TryGetValue(song.Key,out existing) && song.Spotify!="" && existing.Spotify!="" && existing.Spotify!=song.Spotify)
            {
                // Distinct editions sometimes share the same normalized artist and title.
                song.Variant="spotify:"+song.Spotify;
                library.TryGetValue(song.Key,out existing);
            }
            if (existing==null) library[song.Key] = existing = song;
        }
        if (existing.Unidentified && !song.Unidentified)
        {
            existing.Variant=existing.Key;
            existing.Artist=song.Artist;
            existing.Title=song.Title;
            existing.Unidentified=false;
        }
        if (existing.Album == "") existing.Album = song.Album;
        if (existing.Spotify == "") existing.Spotify = song.Spotify;
        if (Regex.IsMatch(isrc,"^[a-zA-Z]{2}[a-zA-Z0-9]{3}[0-9]{7}$")) existing.Isrc=isrc.ToUpperInvariant();
        if (song.Spotify!="") bySpotify[song.Spotify]=existing;
        if (list != null)
        {
            if (string.IsNullOrWhiteSpace(list)) list = "Без названия";
            Entries++;
            if (existing.Unidentified) Incomplete++;
            var occurrence=new Occurrence(++position,date);
            var key=(existing.Key,list);
            if (firstOccurrence.TryGetValue(key,out var first))
            {
                existing.Occurrences??=[];
                if (!existing.Occurrences.TryGetValue(list,out var rows)) existing.Occurrences[list]=rows=[first];
                rows.Add(occurrence);
            }
            else
            {
                firstOccurrence[key]=occurrence;
                existing.Occurrences?.Remove(list);
            }
            existing.Lists[list] = Math.Max(existing.Lists.GetValueOrDefault(list),date);
            existing.Positions[list] = occurrence.Position;
            existing.Added = Math.Max(existing.Added,date);
        }
        existing.Plays = Math.Max(existing.Plays, plays);
        Changed.Add(existing.Key);
        return existing;
    }
    void Json(JsonElement root, string name)
    {
        if (root.Get("playlists").ValueKind == JsonValueKind.Array)
        {
            foreach (var p in root.Get("playlists").Items()) Playlist(p,name);
        }
        else if (root.Get("items").ValueKind == JsonValueKind.Array) Playlist(root,name);
        else if (root.Get("tracks").ValueKind == JsonValueKind.Array)
            foreach (var t in root.Get("tracks").Items()) Entry(t, Liked);
        else if (root.Get("tracks").Get("items").ValueKind == JsonValueKind.Array) Playlist(root,name);
        else foreach (var row in root.Items())
        {
            ct.ThrowIfCancellationRequested();
            if (row.Get("ms_played").ValueKind != JsonValueKind.Undefined || row.Get("msPlayed").ValueKind != JsonValueKind.Undefined)
            {
                if (row.Text("episode_name","episodeName","spotify_episode_uri","chapter_name") != "" || row.Text("incognito_mode")=="True") continue;
                var artist = row.Text("master_metadata_album_artist_name","artistName");
                var title = row.Text("master_metadata_track_name","trackName");
                long stamp = Format.Date(row.Text("ts","endTime"));
                if (artist=="" || title=="" || stamp<=0 || !int.TryParse(row.Text("ms_played","msPlayed"),out var ms) || ms <= 0) continue;
                bool skipped = ms < 30000 && row.Text("reason_end") != "trackdone";
                var song = Add(artist,title,row.Text("master_metadata_album_album_name"),row.Text("spotify_track_uri"),null);
                if (song != null) NewListens += listen(song.Key,stamp,ms,skipped);
            }
            else if (row.Get("items").ValueKind == JsonValueKind.Array) Playlist(row,name);
            else Entry(row,name);
        }
    }
    void Playlist(JsonElement p,string fallback)
    {
        var name = p.Text("name","playlistName");
        var items = p.Get("items");
        if (items.ValueKind != JsonValueKind.Array) items = p.Get("tracks").Get("items");
        foreach (var item in items.Items()) Entry(item,name=="" ? fallback : name);
    }
    void Entry(JsonElement row, string list)
    {
        var t = row.Get("track");
        if (t.ValueKind != JsonValueKind.Object) t = row.Get("item");
        if (t.ValueKind != JsonValueKind.Object) t = row.Get("localTrack");
        if (t.ValueKind != JsonValueKind.Object) t = row;
        if (t.Text("type") == "episode" || row.Get("episode").ValueKind == JsonValueKind.Object) return;
        var artist = t.Text("artistName","artist","artist_name");
        if (artist == "") artist = t.Get("artists").Items().FirstOrDefault().Text("name");
        var album = t.Text("albumName","album","album_name");
        var added = Format.Date(row.Text("addedDate","added_at","addedAt","dateAdded","added"));
        int.TryParse(row.Text("playCount","plays"),out var plays);
        Add(artist,t.Text("trackName","track","name","title","track_name"),album=="" ? t.Get("album").Text("name") : album,
            t.Text("trackUri","uri","spotify_uri","id"),list,added,plays);
    }

    static readonly Regex Separator = new(@"\s+[—–-]\s+|\t+", RegexOptions.Compiled);
    public void Copied(IEnumerable<Track> tracks, string label)
    {
        foreach (var t in tracks)
        {
            var song=Add(t.Artist,t.Title,t.Album,t.Spotify,label);
            if(song==null || t is not Song {Info.Guests.Length:>0} source)continue;
            var info=song.Info??new SongInfo([],[],null);
            song.Info=info with {Guests=info.Guests.Concat(source.Info.Guests).DistinctBy(MusicProfile.ArtistKey).ToArray()};
        }
    }
    public void Text(string text, string label = "Мой список")
    {
        text = text.TrimStart('\uFEFF',' ','\n','\r');
        if (text.StartsWith('{') || (text.StartsWith('[') && text.TrimEnd().EndsWith(']')))
        {
            using var doc = JsonDocument.Parse(text);
            Json(doc.RootElement,label);
            return;
        }
        var header = text.Split('\n',2)[0];
        char delim = new[]{'\t',';',','}.MaxBy(c => header.Count(x=>x==c));
        var fields = header.Split(delim).Select(Format.Norm).ToList();
        int Column(params string[] aliases) => fields.FindIndex(aliases.Contains);
        int title = Column("trackname","tracktitle","name","track","title","название","трек","названиетрека","song");
        int artist = Column("artistnames","artistname","artists","artist","исполнитель","артист","исполнители");
        if (artist<0) artist=Column("albumartistname");
        if (title < 0 || artist < 0)
        {
            using var input = new StringReader(text);
            while (input.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var pair = Separator.Split(line.Trim(),2);
                if (pair.Length < 2 && header.Contains(delim)) pair = line.Split(delim,2);
                if (pair.Length == 2) Add(pair[0].Trim('"'),pair[1].Trim('"'),"","",label);
                else Errors++;
            }
            return;
        }
        int uri=Column("trackuri","uri","spotifytrackuri","trackid","spotifyid","trackurl","spotifyurl");
        int album=Column("album","albumname","альбом"), date=Column("addedat","added","dateadded","addeddate","датадобавления","добавлено","addedon");
        int plays=Column("plays","playcount","streams","прослушивания","прослушиваний"), playlist=Column("playlist","playlistname","плейлист");
        int isrc=Column("isrc","trackisrc");
        int genres=Column("genres","genre","жанры","жанр"),recordLabel=Column("recordlabel");
        int[] audioFields=[Column("tempo","bpm"),Column("energy"),Column("danceability"),Column("valence"),Column("acousticness"),Column("instrumentalness"),Column("speechiness")];
        int lastColumn=new[]{uri,album,date,plays,playlist,artist,title,isrc}.Max();
        bool exportify=delim==',' && uri==0 && date>=0 && Column("recordlabel")>lastColumn;
        int rowIndex=0;
        foreach(var row in Rows(text,delim,exportify?lastColumn+1:0,fields.Count,recordLabel))
        {
            rowIndex++;
            ct.ThrowIfCancellationRequested();
            string V(int i) => i>=0 && i<row.Length ? row[i].Trim() : "";
            int.TryParse(V(plays), out var count);
            var credits=V(artist).Split(';',StringSplitOptions.TrimEntries);
            var primary = credits[0];
            string name=V(title),raw=V(uri),variant="",source=V(playlist)==""?label:V(playlist);
            bool incomplete=false;
            if (raw.StartsWith("spotify:local:",StringComparison.OrdinalIgnoreCase))
            {
                // A local URI is metadata, never a path that the importer should open.
                var parts=raw.Split(':');
                if (parts.Length>=5)
                {
                    if (primary.Length==0) primary=System.Net.WebUtility.UrlDecode(parts[2]);
                    if (name.Length==0) name=System.Net.WebUtility.UrlDecode(parts[4]);
                }
                if (primary.Length==0 && Separator.Split(name,2) is [var a,var t]) { primary=a; name=t; }
                if (primary.Length==0) {primary="Локальный файл";incomplete=true;}
                variant="local:"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
            }
            if (exportify && (string.IsNullOrWhiteSpace(primary) || string.IsNullOrWhiteSpace(name) || (primary=="undefined" && name=="undefined")))
            {
                string id=Format.SpotifyId(raw);
                primary=id==""?"Нет данных в выгрузке":"Запись Spotify";
                name="Без названия · строка "+(rowIndex+1);
                variant=id!="" ? "spotify:"+id : $"missing:{source}:{rowIndex}";
                incomplete=true;
            }
            var song=Add(primary,name,V(album)=="undefined"?"":V(album),raw,source,Format.Date(V(date)),count,V(isrc),incomplete,variant);
            if(song==null || song.Unidentified)continue;
            var audio=audioFields.All(idx=>idx>=0) ? AudioProfile.Parse(audioFields.Select(V).ToArray()) : null;
            var tags=V(genres).Split([',',';'],StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
                .Where(s=>s.Length<=70 && s!="undefined").Select(s=>s.ToLowerInvariant()).Distinct().ToArray();
            var guests=credits.Skip(1).Where(s=>s.Length is >0 and <=400).Distinct().ToArray();
            if (audio!=null || tags.Length+guests.Length>0)
                song.Info=new(tags.Length>0?tags:song.Info?.Genres??[],guests.Length>0?guests:song.Info?.Guests??[],audio??song.Info?.Audio);
        }
    }

    // Exportify can leave raw quotes and commas in the unused record label column.
    // Read metadata from the left and fixed numeric fields from the right. Do not parse the label.
    static readonly Regex CsvField = new(@"\G(?:""(?<quoted>(?:[^""\r\n]|"""")*)""[ \t]*|(?<plain>[^"",\r\n]*))(?:,|$)",RegexOptions.Compiled);
    IEnumerable<string[]> Rows(string text,char delimiter,int exportColumns,int width,int labelIndex)
    {
        using var input=new StringReader(text);
        input.ReadLine();
        if (exportColumns>0)
        {
            while (input.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var fields=new string[width];
                Array.Fill(fields,"");
                int offset=0,i=0;
                for (;i<labelIndex && offset<=line.Length;i++)
                {
                    var match=CsvField.Match(line,offset);
                    if (!match.Success) break;
                    fields[i]=match.Groups["quoted"].Success ? match.Groups["quoted"].Value.Replace("\"\"","\"") : match.Groups["plain"].Value;
                    offset+=match.Length;
                    if (match.Length==0 || line[offset-1]!=',') offset=line.Length+1;
                }
                if(i<exportColumns){Errors++;continue;}
                int end=line.Length;
                for(int field=width-1;field>labelIndex && end>offset;field--)
                {
                    int comma=line.LastIndexOf(',',end-1,end-offset);
                    if(comma<offset)break;
                    fields[field]=line[(comma+1)..end];
                    end=comma;
                }
                yield return fields;
            }
            yield break;
        }
        using var parser=new TextFieldParser(input);
        parser.SetDelimiters(delimiter.ToString());
        while (!parser.EndOfData)
        {
            string[]? row;
            try { row=parser.ReadFields(); }
            catch (MalformedLineException) { Errors++; continue; }
            if (row!=null) yield return row;
        }
    }
}
