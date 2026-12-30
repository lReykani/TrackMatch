using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrackMatch;

sealed record UpdateResult(string Latest, long CheckedAt, string Error = "")
{
    // Compare again on every launch, including the first launch after an upgrade.
    public bool Available => Version.TryParse(Latest,out var version) && version>UpdateChecker.Installed;
    public bool Cached { get; init; }
    public bool Signed { get; init; }
    public bool Installable => Available && Signed;
    // Only a fresh response, never the UI or the on-disk notification cache,
    // can authorize a download.
    internal UpdatePackage? Package { get; init; }
}

internal sealed record UpdatePackage(string Version,long Size,string Digest)
{
    const string PublicKey="RUNTMSAAAACwZB0A5vT+viaj3Dw6WKaCtZOWJ47XcqtOtIQyIKr7++ifvf/3kibJcVs1iO6d9ueQ/OnikrA9ejEa0wX9DyTh";
    const string Prefix="<!-- trackmatch-update-v1:";

    public static UpdatePackage? Verify(string version,long size,string digest,string notes)
    {
        if(size is <=0 or >128*1024*1024 || digest.Length!=71 || !digest.StartsWith("sha256:",StringComparison.Ordinal) ||
            !digest.Skip(7).All(char.IsAsciiHexDigit))return null;
        int start=notes.IndexOf(Prefix,StringComparison.Ordinal);
        if(start<0 || start!=notes.LastIndexOf(Prefix,StringComparison.Ordinal))return null;
        start+=Prefix.Length;
        int end=notes.IndexOf(" -->",start,StringComparison.Ordinal);
        if(end-start!=88)return null;
        Span<byte> signature=stackalloc byte[64];
        if(!Convert.TryFromBase64Chars(notes.AsSpan(start,88),signature,out int bytes) || bytes!=64)return null;
        string hex=digest[7..].ToUpperInvariant();
        byte[] data=Encoding.UTF8.GetBytes(FormattableString.Invariant($"TrackMatch/Community/win-x64/v1|{version}|{size}|{hex}"));
        using var key=CngKey.Import(Convert.FromBase64String(PublicKey),CngKeyBlobFormat.EccPublicBlob);
        using var verifier=new ECDsaCng(key);
        return verifier.VerifyData(data,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation)
            ?new(version,size,hex):null;
    }
}

sealed class UpdateChecker(Store store, HttpClient? client = null)
{
    const string Repository = "lReykani/TrackMatch";
    const string Endpoint = $"https://api.github.com/repos/{Repository}/releases/latest";
    const string Releases = $"https://github.com/{Repository}/releases";
    public const string ReleasePage = Releases+"/latest";
    const string CacheKey = "github:latest:"+Repository;
    public static readonly Version Installed = new(typeof(UpdateChecker).Assembly.GetName().Version!.ToString(3));
    static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(10), MaxResponseContentBufferSize=256*1024 };

    public async Task<UpdateResult?> Check(bool manual,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(!manual && !store.AutoUpdates)return null;
        var cached=store.Cached(CacheKey)?.Decode<UpdateResult>();
        if(!manual && cached!=null)return cached with { Cached=true };

        UpdateResult result;
        try
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,Endpoint);
            request.Headers.UserAgent.ParseAdd("TrackMatch");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response=await (client??Shared).SendAsync(request,ct);
            if(response.StatusCode==HttpStatusCode.NotFound)
                result=new("",0,"На GitHub пока нет доступного релиза.");
            else if(response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                result=new("",0,"GitHub ограничил запросы. Попробуй позже.");
            else
            {
                response.EnsureSuccessStatusCode();
                using var doc=JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
                result=ReadRelease(doc.RootElement) ?? new("",0,"Не нашёл готовую версию для Windows x64 на GitHub.");
            }
        }
        catch(Exception ex) when(ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            result=new("",0,"Не удалось проверить обновления. Проверь подключение и попробуй ещё раз.");
        }
        ct.ThrowIfCancellationRequested();
        if(!manual && !store.AutoUpdates)return null;
        // A manual retry always bypasses the daily limit. Keep a known good release on network failure.
        if(result.Error=="" || cached==null)store.Cache(CacheKey,result.AsJson(),86400);
        return result;
    }

    public async Task<UpdatePackage> Authorize(string version,bool automatic,CancellationToken ct)
    {
        if(automatic && !store.AutoInstall)throw new UserMessage("Автоустановка отключена.");
        var latest=await Check(true,ct);
        if(latest==null || latest.Error!="")throw new UserMessage(latest?.Error??"Не удалось проверить обновление.");
        if(!latest.Available || latest.Latest!=version)
            throw new UserMessage("Список версий изменился. Проверь обновления ещё раз.");
        return latest.Package??throw new UserMessage("Не удалось подтвердить подпись выпуска. Установка отменена.");
    }

    static UpdateResult? ReadRelease(JsonElement release)
    {
        if(release.Get("draft").ValueKind!=JsonValueKind.False || release.Get("prerelease").ValueKind!=JsonValueKind.False ||
           release.Get("tag_name").ValueKind!=JsonValueKind.String)return null;
        var tag=release.Get("tag_name").GetString()!;
        var number=tag.StartsWith('v')?tag[1..]:tag;
        if(!Version.TryParse(number,out var v) || v.Build<0 || v.Revision>=0 || v.ToString()!=number)return null;
        var zip=$"TrackMatch-{number}-Windows-x64.zip";
        // Never pass URLs, Markdown or HTML supplied by a release to the WebView or Windows shell.
        var assets=release.Get("assets").Items().Where(a=>a.Text("name")==zip).ToArray();
        if(assets.Length!=1)return null;
        var asset=assets[0];
        if(asset.Text("state")!="uploaded" || asset.Get("size").ValueKind!=JsonValueKind.Number ||
            !asset.Get("size").TryGetInt64(out var size) || size<=0 ||
            !asset.Text("browser_download_url").Equals($"{Releases}/download/{tag}/{zip}",StringComparison.OrdinalIgnoreCase))return null;
        var package=tag=="v"+number?UpdatePackage.Verify(number,size,asset.Text("digest"),release.Text("body")):null;
        return new(number,Format.Now){Signed=package!=null,Package=package};
    }
}
