using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;

namespace TrackMatch;

public sealed record SpotifyPlaylistResult(string Id, int Added, string Warning = "");

public sealed class SpotifyPlaylist
{
    public const string Redirect = "http://127.0.0.1:43821/callback";
    const string Scope = "playlist-modify-private";
    const string Api = "https://api.spotify.com/v1/";
    static readonly Uri Callback = new(Redirect);
    static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(20), MaxResponseContentBufferSize=256*1024 };

    readonly HttpClient http;
    readonly Func<Action,string,CancellationToken,Task<string>> receiveCode;

    public SpotifyPlaylist() : this(Shared) { }
    internal SpotifyPlaylist(HttpClient client, Func<Action,string,CancellationToken,Task<string>>? receive = null)
    {
        http=client;
        receiveCode=receive??Listen;
    }

    static bool ValidId(string? id) => id is { Length:22 } && id.All(char.IsAsciiLetterOrDigit);
    static string Nonce() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    // Ignore unrelated requests (including browser probes) without consuming this sign-in.
    internal static string? ParseCallback(string headers,string state)
    {
        var lines=headers.Split("\r\n");
        if (lines[0].Split(' ') is not ["GET",var target,"HTTP/1.1"] ||
            !target.StartsWith(Callback.AbsolutePath+"?",StringComparison.Ordinal)) return null;
        var hosts=lines.Where(h=>h.StartsWith("Host:",StringComparison.OrdinalIgnoreCase)).ToArray();
        if (hosts.Length!=1 || hosts[0][5..].Trim()!=Callback.Authority) return null;
        var query=HttpUtility.ParseQueryString(target[(Callback.AbsolutePath.Length+1)..]);
        if (query["state"]!=state) return null;
        if (query["error"]!=null) return "";
        return query.GetValues("code") is [var code] && !string.IsNullOrWhiteSpace(code) && !code.Any(char.IsControl) ? code : null;
    }

    static async Task<string?> ReadCallback(NetworkStream stream,string state,CancellationToken ct)
    {
        byte[] buffer=new byte[16384];
        int length=0;
        while (length<buffer.Length)
        {
            int read=await stream.ReadAsync(buffer.AsMemory(length),ct);
            if (read==0) return null;
            length+=read;
            int end=buffer.AsSpan(0,length).IndexOf("\r\n\r\n"u8);
            if (end>=0) return ParseCallback(Encoding.ASCII.GetString(buffer,0,end),state);
        }
        return null;
    }

    static async Task<string> Listen(Action launch,string state,CancellationToken ct)
    {
        // A loopback socket requires no HTTP.sys URL reservation or administrator rights.
        using var listener=new TcpListener(IPAddress.Loopback,Callback.Port) { ExclusiveAddressUse=true };
        try { listener.Start(8); }
        catch (SocketException) { throw new UserMessage($"Не удалось открыть локальный порт {Callback.Port}. Закрой другие окна TrackMatch и повтори вход."); }
        ct.ThrowIfCancellationRequested();
        try { launch(); }
        catch (Exception) { throw new UserMessage("Не удалось открыть браузер. Проверь браузер по умолчанию в Windows."); }
        while (true)
        {
            using var peer=await listener.AcceptTcpClientAsync(ct);
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            string? code=null;
            try
            {
                using var stream=peer.GetStream();
                code=await ReadCallback(stream,state,deadline.Token);
                string result=code==null?"400 Bad Request":"200 OK";
                string text=code==null?"Ссылка недействительна. Продолжи вход через TrackMatch.":"Ответ получен. Закрой вкладку и вернись в TrackMatch.";
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {result}\r\nContent-Type: text/plain; charset=utf-8\r\n"+
                    $"Cache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{text}"),deadline.Token);
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or InvalidOperationException)
            {
                // The browser may close a speculative connection before sending a request.
                ct.ThrowIfCancellationRequested();
            }
            if (code!=null) return code;
        }
    }

    async Task<string> SignIn(string clientId,Action<string> open,CancellationToken ct)
    {
        string verifier=Nonce(),state=Nonce();
        string challenge=Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        string url=$"https://accounts.spotify.com/authorize?client_id={clientId}&response_type=code&redirect_uri={Uri.EscapeDataString(Redirect)}"+
            $"&scope={Scope}&state={state}&code_challenge_method=S256&code_challenge={challenge}&show_dialog=true";
        using var login=CancellationTokenSource.CreateLinkedTokenSource(ct);
        login.CancelAfter(TimeSpan.FromMinutes(3));
        string code;
        try { code=await receiveCode(()=>open(url),state,login.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new UserMessage("Время входа истекло. Проверь Client ID и Redirect URI в Spotify Dashboard и повтори вход.");
        }
        ct.ThrowIfCancellationRequested();
        if (code=="") throw new UserMessage("Spotify не разрешил доступ. Для экспорта разреши изменение закрытых плейлистов.");
        var form=new FormUrlEncodedContent(new Dictionary<string,string>{
            ["grant_type"]="authorization_code", ["client_id"]=clientId, ["redirect_uri"]=Redirect,
            ["code"]=code, ["code_verifier"]=verifier
        });
        var reply=await Post("https://accounts.spotify.com/api/token",form,null,ct);
        var token=Field(reply,"access_token");
        if (!Field(reply,"token_type").Equals("Bearer",StringComparison.OrdinalIgnoreCase) ||
            token.Length==0 || token.Any(c=>c<=' ' || c>'~') ||
            (reply.Get("scope").ValueKind!=JsonValueKind.Undefined && !Field(reply,"scope").Split(' ').Contains(Scope)))
            throw new UserMessage("Spotify не подтвердил право на изменение закрытых плейлистов. Повтори вход.");
        return token;
    }

    static string Field(JsonElement obj,string key)
    {
        var field=obj.Get(key);
        if (field.ValueKind!=JsonValueKind.String) return "";
        try { return field.GetString()!; }
        catch (InvalidOperationException) { throw new JsonException(); } // Invalid UTF-8 or an unpaired surrogate.
    }
    static StringContent Json(object data) => new(data.AsJson(),Encoding.UTF8,"application/json");

    async Task<JsonElement> Post(string url,HttpContent data,string? token,CancellationToken ct)
    {
        using var request=new HttpRequestMessage(HttpMethod.Post,url) { Content=data };
        if (token!=null) request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",token);
        using var response=await http.SendAsync(request,ct);
        // Never relay OAuth response bodies, remote error descriptions or request details to the WebView.
        if (!response.IsSuccessStatusCode) throw new UserMessage(response.StatusCode switch {
            HttpStatusCode.TooManyRequests => "Spotify ограничил число запросов. Попробуй позже.",
            HttpStatusCode.Forbidden => "Spotify отказал в доступе. Проверь, что у владельца приложения есть Premium, а у аккаунта есть доступ к приложению.",
            HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized when token==null => "Не удалось войти в Spotify. Проверь Client ID и Redirect URI в Spotify Dashboard.",
            HttpStatusCode.Unauthorized => "Срок доступа к Spotify истёк. Повтори вход.",
            HttpStatusCode.BadRequest => "Spotify отклонил запрос. Проверь название плейлиста и выбранные треки.",
            _ => $"Spotify не выполнил запрос (код {(int)response.StatusCode}). Попробуй позже."
        });
        return JsonSerializer.Deserialize<JsonElement>(await response.Content.ReadAsByteArrayAsync(ct));
    }

    public async Task<SpotifyPlaylistResult> Create(string clientId,string name,string[] ids,Action<string> status,
        Action<string> open,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (clientId is not { Length:32 } || !clientId.All(char.IsAsciiHexDigit))
            throw new UserMessage("Скопируй публичный Client ID из Spotify Dashboard: 32 символа, цифры и буквы A–F.");
        if (string.IsNullOrWhiteSpace(name) || name.Length>100 || name.Any(char.IsControl))
            throw new UserMessage("Введи название плейлиста от 1 до 100 символов в одну строку.");
        if (ids is not { Length: >0 and <=10000 } || ids.Any(id=>!ValidId(id)))
            throw new UserMessage("Для одного плейлиста выбери от 1 до 10 000 треков с корректными ID Spotify.");
        ids=ids.ToArray();
        string id="";
        int added=0;
        bool creating=false;
        try
        {
            status("Подтверди доступ в браузере в течение 3 минут. Если Spotify показывает ошибку, отмени вход и проверь Client ID и Redirect URI.");
            string token=await SignIn(clientId,open,ct);
            using var export=CancellationTokenSource.CreateLinkedTokenSource(ct);
            export.CancelAfter(TimeSpan.FromMinutes(5));
            status("Создаю закрытый плейлист в Spotify…");
            ct.ThrowIfCancellationRequested();
            creating=true;
            var playlist=await Post(Api+"me/playlists",Json(new { name=name.Trim(), @public=false }),token,export.Token);
            string received=Field(playlist,"id");
            if (!ValidId(received)) throw new JsonException();
            id=received;
            if (playlist.Get("public").ValueKind!=JsonValueKind.False)
                return new(id,0,"Spotify не подтвердил, что плейлист закрыт. Треки не отправлены. Проверь настройки доступа.");

            // One write per batch. A lost reply may still mean the write succeeded.
            foreach (var batch in ids.Chunk(100))
            {
                status($"Добавляю треки {added+1}–{added+batch.Length} из {ids.Length}…");
                export.Token.ThrowIfCancellationRequested();
                var items=Json(new { uris=batch.Select(track=>"spotify:track:"+track) });
                var reply=await Post($"{Api}playlists/{id}/items",items,token,export.Token);
                if (string.IsNullOrWhiteSpace(Field(reply,"snapshot_id"))) throw new JsonException();
                added+=batch.Length;
            }
            return new(id,added);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !creating) { throw; }
        catch (Exception e) when (e is UserMessage or OperationCanceledException or HttpRequestException or IOException or SocketException or JsonException or FormatException)
        {
            string message=e switch {
                UserMessage => e.Message,
                OperationCanceledException => ct.IsCancellationRequested?"Экспорт остановлен.":"Spotify не ответил вовремя.",
                JsonException or FormatException => "Spotify вернул некорректный ответ.",
                _ => "Не удалось связаться со Spotify. Проверь подключение к интернету."
            };
            if (id!="") return new(id,added,message);
            if (creating) message+=" Перед повтором проверь, появился ли плейлист в Spotify.";
            throw new UserMessage(message);
        }
    }
}
