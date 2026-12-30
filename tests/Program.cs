using System.IO.Compression;
using System.Text;
using TrackMatch;

Console.OutputEncoding = Encoding.UTF8;
SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());
var root = Path.Combine(Path.GetTempPath(),"tm-test-"+Guid.NewGuid());
var db = new Store(root);
var token = CancellationToken.None;
void Check(bool condition, string description)
{
    if (!condition) throw new Exception(description);
    Console.WriteLine("OK: "+description);
}

try
{
    var path = Path.Combine(root,"spotify.zip");
    using (var zip = ZipFile.Open(path,ZipArchiveMode.Create))
    {
        void Add(string name,string data)
        {
            using var stream = new StreamWriter(zip.CreateEntry("Spotify Account Data/"+name).Open());
            stream.Write(data);
        }
        Add("Playlist1.json","""
          {"playlists":[{"name":"Road","items":[
            {"addedDate":"2023-01-02","track":{"trackName":"505","artistName":"Arctic Monkeys","trackUri":"spotify:track:1234567890abcdefghijkl"}},
            {"addedDate":"2026-01-15","track":{"trackName":"Creep","artistName":"Radiohead"}},
            {"episode":{"episodeName":"podcast"}}]},
            {"name":"Other","items":[{"addedDate":"2026-05-01","track":{"trackName":"505","artistName":"Arctic Monkeys"}}]}]}
          """);
        Add("YourLibrary.json","""{"tracks":[{"artist":"Кино","track":"Группа крови","album":"Группа крови"}]}""");
        Add("StreamingHistory_music_0.json","""
          [{"endTime":"2026-01-01 10:00","artistName":"Radiohead","trackName":"Creep","msPlayed":60000},
           {"endTime":"2026-01-02 10:00","artistName":"Radiohead","trackName":"Creep","msPlayed":2500}]
          """);
        Add("Streaming_History_Audio_2026_0.json","""
          [{"ts":"2026-01-01T10:00:14Z","master_metadata_album_artist_name":"Radiohead","master_metadata_track_name":"Creep","ms_played":60000},
           {"ts":"2026-02-01T10:00:00Z","master_metadata_album_artist_name":"Radiohead","master_metadata_track_name":"Creep","ms_played":222000},
           {"ts":"2026-02-01T10:06:00Z","master_metadata_album_artist_name":"Quieter","master_metadata_track_name":"test","incognito_mode":true,"ms_played":122000}]
          """);
        Add("Payments.json","""[{"track":"NO","artist":"NO"}]""");
    }
    ImportReport Read() => db.Import(i=>i.Files([path],_=>{}),token);
    Check(Read() is {Added:3,Listens:3},"playlist, saved songs, deduplicated streams");
    Check(Read() is {Added:0,Listens:0},"idempotent import");
    var library=db.Library(false);
    Check(library.Single(s=>s.Title=="Creep") is {Plays:2,Skips:1,Days:2},"short skips do not inflate plays");
    Check(library.Single(s=>s.Title=="505").Spotify=="1234567890abcdefghijkl","Spotify ID");
    Check(Strategy.Basis(library,new Options{Mode="recent",Recent=1}).Pool.Single().Song.Title=="505","latest across all lists");
    Check(Strategy.Basis(library,new Options{Mode="recent",Recent=1,Playlist="Road"}).Pool.Single().Song.Title=="Creep","playlist-specific date");
    Check(Strategy.Basis(library,new Options{Mode="frequent"}).Pool.Single().Song.Plays==2,"frequent mode");
    Check(Strategy.Basis(library,new Options{Mode="manual",Selected=["кино:группакрови"]}).Pool.Single().Song.Artist=="Кино","manual selection");
    Check(Strategy.Basis(library,new Options{Mode="mix",Mix=[0,90,10]}).Pool.MaxBy(x=>x.Weight)!.Song.Title=="Creep","priorities");
    var csv = "Track URI,Track Name,Artist Name(s),Added At,Play Count\nspotify:track:1234567890abcdefghijkZ,\"Me, you\",\"Smith;Jones\",2026-01-18,19";
    db.Import(i=>i.Text(csv),token);
    Check(db.Library(false).Any(s=>s is {Title:"Me, you",Plays:19,Artist:"Smith",Added:>0}),"escaped CSV and counts");
    var repeat=db.Import(i=>i.Text("Track URI,Track Name,Artist\nspotify:track:1234567890abcdefghijkZ,Title variant,Smith"),token);
    Check(repeat.Added==0,"merge duplicate Spotify ID");
    db.Import(i=>i.Text("Radiohead — Creep\nArctic Monkeys — 505","reordered"),token);
    var reordered=Strategy.Basis(db.Library(false),new Options{Mode="recent",Order="first",Recent=1,Playlist="reordered"});
    Check(reordered.Pool.Single().Song.Title=="Creep","playlist order independent of prior imports");
    db.Import(i=>i.Text(string.Join('\n',Enumerable.Range(1,115).Select(i=>$"Артист — Песня {i}")),"order"),token);
    var scope=Strategy.Basis(db.Library(false),new Options{Mode="recent",Recent=100,Order="last",Playlist="order"});
    Check(scope.Pool.Count==100 && scope.Pool.All(s=>s.Song.Title!="Песня 15"),"last 100 lines");
    Check(Strategy.Sample(scope.Pool,new Random(0)).Length==100,"use all 100 recent songs");
    Check(Strategy.Sample(scope.Pool,new Random(0),24).Length==24,"bounded API calls");
    var reco = new Recommendation{Artist="Test",Title="Vote",Score=80};
    db.Rate(false,reco,1);
    Check(db.Votes(false).Count==1 && db.Votes(true).Count==0,"separate demo");
    Check(Strategy.Estimate(79,db.Votes(false)).Percent==null,"no probability on sparse data");
    Check(Strategy.Estimate(79,Enumerable.Range(1,50).Select(i=>new Vote(reco,i<=40?1:-1,0))).Percent==80,"feedback probability");
    db.Save(false,new Result([reco],10,10,8,200,"test",Format.Now),new Options {Mode="mix"});
    Check(db.History(false).Count==1 && db.GetRun(false)!.Tracks[0].Key==reco.Key && db.Seen(false).Contains(reco.Key) && db.Settings(false).Mode=="mix","history, preferences");
    try { db.Import(i=> {i.Text("Artist — Abort"); throw new OperationCanceledException();},token); } catch(OperationCanceledException) {}
    Check(!db.Library(false).Any(s=>s.Title=="Abort"),"cancel rollback");
    db.Clear();
    Check(db.IsEmpty() && db.History(false).Count==0,"clear local data");
    var export=Path.Combine(root,"spotify_playlists.zip");
    using(var zip=new ZipArchive(File.Create(export),ZipArchiveMode.Create))
    {
        foreach (var label in new[]{"Liked_Songs","Ночное_кафе"})
        {
            using var w=new StreamWriter(zip.CreateEntry(label+".csv").Open(),new UTF8Encoding(true));
            w.WriteLine("Track URI,ISRC,Track Name,Album Name,Artist Name(s),Release Date,Duration (ms),Popularity,Explicit,Added By,Added At,Genres,Record Label,Danceability,Energy,Key,Loudness,Mode,Speechiness,Acousticness,Instrumentalness,Liveness,Valence,Tempo,Time Signature");
            w.WriteLine("spotify:track:70LcF31zb1H0PyJoS1Sx1r,GBAYE9200070,\"Creep\",\"Pablo Honey\",\"Radiohead\",1993,238640,85,true,listener,2026-11-27T13:00:00Z,\"pop,rock\",\"label\"");
            if(label=="Liked_Songs")w.WriteLine("spotify:track:4fFhOaA4BlteLhzWBCn0ya,,\"Группа крови\",\"Группа крови\",\"Кино\",1988,286000,65,false,listener,2026-11-28T13:00:00Z");
        }
    }
    var report=db.Import(i=>i.Files([export],_=>{}),token);
    Check(report.Added==2&&db.Library(false).First().Lists.Count==2,"Exportify ZIP with separate playlists and shared tracks");
    Check(Strategy.Basis(db.Library(false),new Options{Mode="recent",Recent=1,Playlist="Liked_Songs"}).Pool.Single().Song.Artist=="Кино","Exportify Added At for Liked Songs");
    var large=new StringBuilder("Track URI,ISRC,Track Name,Album Name,Artist Name(s),Release Date,Duration (ms),Popularity,Explicit,Added By,Added At,Genres,Record Label,Danceability\n");
    for (int i=0;i<10030;i++)
    {
        var label=i is 1733 or 6310 ? "\"Label \"Quoted name\"\"" : "\"Record label\"";
        large.AppendLine($"spotify:track:{i:D22},GBAYE9200070,\"Song, {i/2}\",\"Album\",\"Band\",2023,200000,45,false,user,2025-05-01T00:00:00Z,\"\",{label},0.5");
    }
    large.AppendLine("spotify:track:0000000000000000000002,GBAYE9200070,\"Song, 1\",Album,Band,2023,200000,45,false,user,2026-02-01T00:00:00Z,,Label,");
    large.AppendLine("csv,\"broken\"quote,skip");
    large.AppendLine("spotify:local:::Unknown:30,,Unknown,,,,20000,0,false,user,2026-02-01T00:00:00Z,,Label,");
    large.AppendLine("spotify:track:0000000000000000020000,,Last,Album,Band,2023,200000,45,false,user,2026-03-01T00:00:00Z,,Label,");
    ImportReport Bulk()=>db.Import(i=>i.Text(large.ToString(),"Large"),token);
    Check(Bulk() is { Entries:10033, Matched:10032, Errors:1, Incomplete:1 },"10k rows, malformed label, distinct Spotify editions, incomplete fields");
    Check(Bulk().Added==0,"idempotent large playlist repair");
    var restored=db.Library(false).Where(t=>t.Lists.ContainsKey("Large")).ToList();
    Check(restored.Sum(t=>t.Occurrences?.GetValueOrDefault("Large")?.Count??1)==10033,"preserve repeats without duplicating the import");
    Check(restored.Single(t=>t.Title=="Last").Isrc=="" && restored.Any(t=>t.Isrc=="GBAYE9200070"),"ISRC for audio previews");
    Check(Strategy.Basis(restored,new Options { Mode="recent",Recent=1 }).Pool[0].Song.Title=="Last","last song after broken row");
    var examples=new StringBuilder("Track URI,ISRC,Track Name,Album Name,Artist Name(s),Release Date,Duration (ms),Popularity,Explicit,Added By,Added At,Genres,Record Label,Danceability,Energy,Key,Loudness,Mode,Speechiness,Acousticness,Instrumentalness,Liveness,Valence,Tempo,Time Signature\n");
    examples.AppendLine("spotify:track:4fFhOaA4BlteLhzWBCn0ya,,Группа крови,Группа крови,Кино;Гость,1988,200000,0,false,someone,2026-12-01,\"рок,постпанк\",\"Label \"with, quotes\"\",0.51,0.73,2,-6,1,0.11,0.2,0.09,0.22,0.35,129,4");
    db.Import(i=>i.Text(examples.ToString(),"Features"),token);
    var enriched=db.Library(false).Single(t=>t.Title=="Группа крови");
    Check(enriched.Info is {Audio:{Tempo:129,Energy:0.73,Valence:0.35},Genres.Length:2,Guests.Length:1},"genre and numeric tail after malformed label");
    var same=new AudioProfile(129,.73,.51,.35,.2,.09,.11);
    var different=new AudioProfile(86,.15,.16,.89,.91,.88,.02);
    var basis=Enumerable.Range(0,10000).Select(i=>new Seed(new Song{Title=(i<5000?"Песня ":"Track ")+i,Artist="Band"+i,Info=new(["rock"],[],different)},1)).ToList();
    basis.Add(new Seed(enriched,1));
    var fullProfile=new MusicProfile(basis,new Options{Count=30});
    Check(fullProfile.Target==15 && fullProfile.WithAudio==10001 && fullProfile.WithGenres==10001,"all 10,001 tracks contribute to language, genres and audio");
    Check(fullProfile.SoundMatch(same).Closest?.Song==enriched,"audio match from beyond the first 10,000 records");
    var balanced=fullProfile.LookupTracks(new Options(),new Random(1));
    Check(balanced.Length==200 && balanced.Count(x=>MusicProfile.Russian(x.Song))==100,"language-stratified lookup");
    Check(fullProfile.LookupTracks(new Options{RussianShare=100},new Random(1)).All(x=>MusicProfile.Russian(x.Song)),"Cyrillic lookup");
    Check(new MusicProfile([new Seed(enriched,1),new Seed(basis[^2].Song,.25)],new Options{Count=20}).Target==16,"weighted auto language share");
    Check(new MusicProfile(basis,new Options{RussianShare=75,Count=20}).Target==15,"explicit share");
    var sampleTrack=new Track{Artist="Кино",Title="Группа крови"};
    Check(Catalog.SameRecording(sampleTrack,"Kino","Группа крови"),"transliterated artist");
    Check(!Catalog.SameRecording(sampleTrack,"Kino","Группа крови (Live)")&&!Catalog.SameRecording(sampleTrack,"Cover band","Группа крови"),"avoid covers and live versions");
    var noMetadata=await new Catalog(db).Preview(new Track{Unidentified=true,Spotify="70LcF31zb1H0PyJoS1Sx1r"},token);
    Check(noMetadata.Source=="Spotify" && noMetadata.Preview=="","official player fallback with Spotify ID");
    db.Clear();
    const string a="70LcF31zb1H0PyJoS1Sx1r",b="4fFhOaA4BlteLhzWBCn0ya",c="5FVd6KXrgO9B3JPmC8OPst",none="0000000000000000000000";
    var selection=SpotifyLinks.Parse($"https://open.spotify.com/track/{a}?si=secret\r\nhttps://open.spotify.com/intl-ru/track/{b}?si=x\nspotify:track:{c}\nspotify:track:{c}\nhttps://open.spotify.com/episode/{none}\nspotify:track:{none}");
    Check(selection.Ids.SequenceEqual([a,b,c,none]) && selection is {Duplicates:1,OtherLinks:1},"deduplicate links and discard tracking parameters");
    Check(SpotifyLinks.Parse($"<a href=\"https://open.spotify.com/track/{a}?si=123\">Creep</a>").Ids.Single()==a,"links from clipboard HTML");
    bool rejected=false;
    try { SpotifyLinks.Parse("https://open.spotify.com/playlist/37i9dQZF1DXcBWIGoYBM5M"); } catch(UserMessage) {rejected=true;}
    Check(rejected,"playlist link guidance");
    var handler=new LinkHandler();
    using var linkClient=new HttpClient(handler);
    var resolver=new SpotifyLinks(db,linkClient);
    var resolved=await resolver.Resolve(selection.Ids,_=>{},token);
    Check(resolved.Tracks.Select(t=>t.Spotify).SequenceEqual([a,b,c]) && resolved.Missing.SequenceEqual([none]),"join reordered partial responses by exact ID");
    Check(handler.Calls==2 && !handler.LastRequest.Contains(a) && handler.LastRequest.Contains(b),"only missing IDs sent to fallback");
    db.Import(i=>i.Copied(resolved.Tracks,"Direct"),token);
    Check(Strategy.Basis(db.Library(false),new Options{Mode="artists",Artists=["Special Guest"]}).Pool.Count==2,"guest performers from both clipboard catalogs");
    Check(Strategy.Basis(db.Library(false),new Options{Mode="recent",Recent=1,Playlist="Direct",Order="first"}).Pool.Single().Song.Title=="Creep","preserve source order for recent mode");
    await resolver.Resolve([a,b,c],_=>{},token);
    Check(handler.Calls==2,"reuse local metadata on repeated import");
    using var cancelled=new CancellationTokenSource();
    cancelled.Cancel();
    try { await resolver.Resolve([a],_=>{},cancelled.Token); throw new Exception("cancellation ignored"); }
    catch(OperationCanceledException) {Check(true,"link import cancellation");}
    db.Clear();
    await ArtistTests.CheckAll(db,Check);
    await TasteTests.CheckAll(root,Check);
    DiscoveryTests.CheckAll(db,Check);
    DiscoveryTests.Upgrade(root,Check);
    await CatalogDiscoveryTests.CheckAll(db,Check);
    await SimilarArtistTests.CheckAll(root,Check);
    await SpotifyTests.CheckAll(Check);
    await UpdateTests.CheckAll(root,Check);
    await UpdateDownloadTests.CheckAll(root,Check);
}
finally { Directory.Delete(root,true); }

sealed class LinkHandler : HttpMessageHandler
{
    public int Calls;
    public string LastRequest="";
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
    {
        Calls++;
        LastRequest=req.RequestUri!.AbsoluteUri;
        if (LastRequest.Contains("secret")) throw new Exception("Unexpected query data");
        var content=req.RequestUri.Host switch {
            "api.reccobeats.com"=>"""{"content":[{"href":"https://open.spotify.com/track/5FVd6KXrgO9B3JPmC8OPst","trackTitle":"Do I Wanna Know?","artists":[{"name":"Arctic Monkeys"},{"name":"Special Guest"}]},{"href":"https://open.spotify.com/track/70LcF31zb1H0PyJoS1Sx1r","trackTitle":"Creep","artists":[{"name":"Radiohead"}] }]}""",
            "musicbrainz.org"=>"""{"urls":[{"resource":"https://open.spotify.com/track/4fFhOaA4BlteLhzWBCn0ya","relations":[{"recording":{"title":"Группа крови","artist-credit":[{"name":"Кино"},{"artist":{"name":"Special Guest"}}]}}]}]}""",
            _=>throw new Exception("Unexpected provider")
        };
        return Task.FromResult(new HttpResponseMessage {Content=new StringContent(content)});
    }
}
