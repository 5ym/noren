using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// 店の独自ドメインの設定 (docs/saas.md の「PR 18」)。CLOUDFLARE_API_TOKEN・CLOUDFLARE_ZONE_ID・CUSTOM_DOMAIN_TARGET がそろえば開く。
/// CLOUDFLARE_API_URL と DNS_JSON_URL は偽の相手のためだけ (SAAS_BASE_DOMAIN が localhost のときだけ替えられる)。
/// UnverifiedDays は確かめないままの行を消すまでの日数 (CUSTOM_DOMAIN_UNVERIFIED_DAYS、既定 7)
/// </summary>
public sealed record CustomDomainConfig(string Token, string ZoneId, string Target, string ApiUrl, string DnsUrl, int UnverifiedDays = 7)
{
    public const string DefaultApiUrl = "https://api.cloudflare.com/client/v4";
    public const string DefaultDnsUrl = "https://cloudflare-dns.com/dns-query";

    /// <summary>3 つとも無ければ null (独自ドメインは閉じる)。一部だけ・形が違えば起動しない</summary>
    public static CustomDomainConfig? From(Func<string, string?> env, SaasConfig saas)
    {
        string? Get(string name) => env(name) is { Length: > 0 } v ? v : null;
        var (token, zone, target) = (Get("CLOUDFLARE_API_TOKEN"), Get("CLOUDFLARE_ZONE_ID"), Get("CUSTOM_DOMAIN_TARGET"));
        if (token is null && zone is null && target is null) return null;
        if (token is null || zone is null || target is null)
            throw new InvalidOperationException("CLOUDFLARE_API_TOKEN・CLOUDFLARE_ZONE_ID・CUSTOM_DOMAIN_TARGET は 3 つとも入れてください (独自ドメイン)");
        if (!Domains.ValidName(target))
            throw new InvalidOperationException($"CUSTOM_DOMAIN_TARGET は小文字の host です: {target}");
        var api = Get("CLOUDFLARE_API_URL") ?? DefaultApiUrl;
        var dns = Get("DNS_JSON_URL") ?? DefaultDnsUrl;
        // 偽の相手が本番に残ると、持ち主の確認を誰でも通せる
        if ((api != DefaultApiUrl || dns != DefaultDnsUrl) && !saas.Local)
            throw new InvalidOperationException("CLOUDFLARE_API_URL と DNS_JSON_URL を替えられるのは SAAS_BASE_DOMAIN が localhost のときだけです (偽の相手のため)");
        var days = SaasConfig.PositiveInt(env("CUSTOM_DOMAIN_UNVERIFIED_DAYS"), "CUSTOM_DOMAIN_UNVERIFIED_DAYS", 7);
        return new(token, zone, target, api.TrimEnd('/'), dns, days);
    }
}

/// <summary>Cloudflare の Custom Hostname の、noren が見るところ (写さない。読んだときだけ使う)</summary>
public sealed record CloudflareHostname(string Id, string Hostname, string Status, string? SslStatus, IReadOnlyList<string> Errors)
{
    /// <summary>有効で証明書もある (正式にできる)</summary>
    public bool Active => Status == "active" && SslStatus == "active";

    /// <summary>Cloudflare が自分では確かめ直さない (PATCH が要る)</summary>
    public bool Stale => Status is "moved" or "deleted";
}

/// <summary>Cloudflare の API と DNS over HTTPS が返した失敗</summary>
public sealed class CloudflareException(string message) : Exception(message);

/// <summary>
/// Cloudflare for SaaS の Custom Hostnames と、DNS over HTTPS の TXT を読む (docs/saas.md の「PR 18」)。
/// 確かめは Cloudflare に任せ、ssl は http の DV (CNAME が向けば Cloudflare が済ませる)
/// </summary>
public sealed partial class Cloudflare(CustomDomainConfig config, IHttpClientFactory http)
{
    HttpClient Client()
    {
        var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", config.Token);
        return client;
    }

    string Hostnames => $"{config.ApiUrl}/zones/{Uri.EscapeDataString(config.ZoneId)}/custom_hostnames";

    static readonly JsonObject Ssl = new() { ["method"] = "http", ["type"] = "dv" };

    static async Task<JsonNode?> Result(HttpResponseMessage res, CancellationToken ct)
    {
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        if (!res.IsSuccessStatusCode || body?["success"]?.GetValue<bool>() != true)
            throw new CloudflareException($"Cloudflare が {(int)res.StatusCode} を返しました: {body?["errors"]?.ToJsonString()}");
        return body["result"];
    }

    static CloudflareHostname Parse(JsonNode? r) => new(
        r.Str("id") ?? throw new CloudflareException("Cloudflare: id がありません"),
        r.Str("hostname") ?? "",
        r.Str("status") ?? "",
        r?["ssl"].Str("status"),
        r?["verification_errors"] is JsonArray a ? a.Select(e => e?.ToString() ?? "").Where(e => e.Length > 0).ToList() : []);

    /// <summary>名前で引く。無ければ null</summary>
    public async Task<CloudflareHostname?> Find(string hostname, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"{Hostnames}?hostname.exact={Uri.EscapeDataString(hostname)}", ct);
        return await Result(res, ct) is JsonArray list
            ? list.Select(Parse).FirstOrDefault(h => h.Hostname == hostname)
            : null;
    }

    public async Task<CloudflareHostname> Create(string hostname, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.PostAsync(Hostnames, JsonContent.Create(new JsonObject { ["hostname"] = hostname, ["ssl"] = Ssl.DeepClone() }), ct);
        return Parse(await Result(res, ct));
    }

    /// <summary>同じ ssl で PATCH して、確かめ直させる (moved・deleted は Cloudflare が自分では戻さない)</summary>
    public async Task Refresh(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.PatchAsync($"{Hostnames}/{Uri.EscapeDataString(id)}", JsonContent.Create(new JsonObject { ["ssl"] = Ssl.DeepClone() }), ct);
        await Result(res, ct);
    }

    /// <summary>消す。もう無ければ済み</summary>
    public async Task Delete(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.DeleteAsync($"{Hostnames}/{Uri.EscapeDataString(id)}", ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return;
        await Result(res, ct);
    }

    /// <summary>name の TXT の値 (引用符を外し、分かれた文字列はつなぐ)。DNS over HTTPS の JSON で読む</summary>
    public async Task<IReadOnlyList<string>> Txt(string name, CancellationToken ct = default)
    {
        using var client = http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(10);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{config.DnsUrl}?name={Uri.EscapeDataString(name)}&type=TXT");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
        using var res = await client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new CloudflareException($"DNS over HTTPS が {(int)res.StatusCode} を返しました");
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        if (body?["Answer"] is not JsonArray answers) return [];
        return answers.Where(a => a?["type"]?.GetValue<int>() == 16).Select(a => Unquote(a.Str("data") ?? "")).ToList();
    }

    /// <summary>引用符で囲んだ文字列 (中の \ は次の 1 文字を逃がす)</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"""((?:[^""\\]|\\.)*)""")]
    private static partial System.Text.RegularExpressions.Regex Quoted();

    [System.Text.RegularExpressions.GeneratedRegex(@"\\(.)")]
    private static partial System.Text.RegularExpressions.Regex BackslashEscape();

    /// <summary>"abc" "def" → abcdef。引用符の無いものはそのまま</summary>
    public static string Unquote(string data)
    {
        var parts = Quoted().Matches(data);
        return parts.Count == 0 ? data : string.Concat(parts.Select(m => BackslashEscape().Replace(m.Groups[1].Value, "$1")));
    }
}

/// <summary>
/// 店の独自ドメインを足す・正式にする・外す (docs/saas.md の「PR 18」)。noren が持つのは control の行 (店・TXT の値・確かめた時)
/// と店の正式なドメインだけで、Cloudflare の状態は読んだときだけ使う。書き込みはどれも owner (かプラットフォームの管理者) を同じトランザクションで確かめる
/// </summary>
public sealed class CustomDomains(Shops shops, Cloudflare cf, CustomDomainConfig config, ILogger<CustomDomains> log)
{
    Domains Data => shops.Domains;

    /// <summary>店が CNAME を向ける先</summary>
    public string Target => config.Target;

    /// <summary>確かめないままの行の期限 (足した時から)</summary>
    public TimeSpan Unverified => TimeSpan.FromDays(config.UnverifiedDays);

    /// <summary>今の期限切れの境目 (これより前に足して確かめていない行は期限切れ)。いつもそのときの時刻で決める</summary>
    long Cutoff() => Clock.Now() - (long)Unverified.TotalMilliseconds;

    /// <summary>確かめていない行の期限 (確かめた行は null)</summary>
    public long? Deadline(Domains.Row row) => row.VerifiedAt is null ? row.CreatedAt + (long)Unverified.TotalMilliseconds : null;

    /// <summary>確かめないまま期限が過ぎた (正式にも足し直しもできず、整え直す仕事が消す)</summary>
    public bool Expired(Domains.Row row) => row.VerifiedAt is null && row.CreatedAt < Cutoff();

    /// <summary>TXT の名前</summary>
    public static string TxtName(string hostname) => "_noren." + hostname;

    /// <summary>店の行 (Cloudflare は読まない)</summary>
    public List<Domains.Row> Rows(string shopId) => Data.Of(shopId);

    /// <summary>店の行と、そのときの Cloudflare の状態 (取れなければ null と Failed)</summary>
    public async Task<(List<Domains.Row> Rows, Dictionary<string, CloudflareHostname?> Live, bool Failed)> Read(string shopId, CancellationToken ct = default)
    {
        var rows = Data.Of(shopId);
        var live = new Dictionary<string, CloudflareHostname?>(StringComparer.Ordinal);
        var failed = false;
        foreach (var r in rows)
        {
            try
            {
                live[r.Hostname] = await cf.Find(r.Hostname, ct);
            }
            catch (Exception e) when (Transient(e))
            {
                log.LogWarning(e, "Cloudflare から {Hostname} を読めませんでした", r.Hostname);
                failed = true;
            }
        }
        return (rows, live, failed);
    }

    /// <summary>Cloudflare と DNS over HTTPS のやり取りの失敗 (画面は「失敗しました」と出して続ける)</summary>
    public static bool Transient(Exception e) => e is CloudflareException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException or InvalidOperationException;

    /// <summary>
    /// Cloudflare を整える: 無ければ作り、moved・deleted なら PATCH して確かめ直させる。整えたあと行が消えていれば (同時に外した)、作ったものを消す。
    /// 足す・正式にする・1 時間ごとの仕事が、みなこれを通る
    /// </summary>
    public async Task<CloudflareHostname> Ensure(string hostname, CancellationToken ct = default)
    {
        var found = await cf.Find(hostname, ct);
        var created = false;
        if (found is null)
        {
            try
            {
                found = await cf.Create(hostname, ct);
                created = true;
            }
            catch (CloudflareException)
            {
                // 同時に作った (同じ名前はゾーンに 1 つ)。作られた方を使う
                var again = await cf.Find(hostname, ct);
                if (again is null) throw;
                found = again;
            }
        }
        else if (found.Stale)
        {
            await cf.Refresh(found.Id, ct);
        }
        if (created && !Data.Exists(hostname))
        {
            await cf.Delete(found.Id, ct);
            throw new CloudflareException("そのドメインは外されました");
        }
        return found;
    }

    /// <summary>足す (足し直す)。行を書いてから Cloudflare を整える。Message は画面に出す言葉</summary>
    public async Task<(Admins.Outcome Outcome, string? Message)> Add(string? session, string shopId, string? hostname, CancellationToken ct = default)
    {
        var (outcome, message, name) = Data.Add(session, shopId, hostname, shops.Config, config.Target, Cutoff());
        if (outcome != Admins.Outcome.Done) return (outcome, message);
        await Ensure(name!, ct);
        return (outcome, null);
    }

    /// <summary>
    /// 正式にする。そのときに Cloudflare で有効と証明書が済み、DNS の TXT が行の値と合えば書く (行がまだ店のもので値も同じとき)。
    /// 合わなければ Invalid と理由
    /// </summary>
    public async Task<(Admins.Outcome Outcome, string? Message)> MakeCanonical(string? session, string shopId, string? hostname, CancellationToken ct = default)
    {
        if (!Data.IsOwner(session, shopId)) return (Admins.Outcome.Forbidden, null);
        if (Data.Of(shopId).FirstOrDefault(r => r.Hostname == hostname) is not { } row) return (Admins.Outcome.Invalid, "そのドメインはこの店にありません");
        if (Expired(row)) return (Admins.Outcome.Invalid, Domains.ExpiredMessage);
        var live = await Ensure(row.Hostname, ct);
        if (!live.Active) return (Admins.Outcome.Invalid, "Cloudflare でまだ有効になっていません (CNAME を確かめ、しばらく待ってください)");
        var txt = await cf.Txt(TxtName(row.Hostname), ct);
        if (!txt.Contains(row.Token, StringComparer.Ordinal))
            return (Admins.Outcome.Invalid, $"{TxtName(row.Hostname)} の TXT が見つかりません (足した直後は数分かかることがあります)");
        // 確かめている間に期限が過ぎたときも、書くトランザクションが断る
        var outcome = Data.MakeCanonical(session, shopId, row.Hostname, row.Token, Cutoff());
        return (outcome, outcome == Admins.Outcome.Invalid && Expired(row) ? Domains.ExpiredMessage : null);
    }

    /// <summary>外す。Cloudflare から消してから (無ければ済み) 行を消す。Cloudflare で消せなければ何も変えない</summary>
    public async Task<Admins.Outcome> Remove(string? session, string shopId, string? hostname, CancellationToken ct = default)
    {
        if (!Data.IsOwner(session, shopId)) return Admins.Outcome.Forbidden;
        if (Data.Of(shopId).FirstOrDefault(r => r.Hostname == hostname) is not { } row) return Admins.Outcome.Invalid;
        if (await cf.Find(row.Hostname, ct) is { } live) await cf.Delete(live.Id, ct);
        return Data.Remove(session, shopId, row.Hostname);
    }

    /// <summary>プラットフォームの管理者がドメインを放す (外すと同じことを店に代わって。docs/saas.md の「PR 18」の「戻れないとき」)</summary>
    public async Task<Platform.Result> Release(string? token, string? hostname, CancellationToken ct = default)
    {
        var name = hostname?.Trim().ToLowerInvariant() ?? "";
        if (shops.Platform.Find(token) is null) return new(Platform.Outcome.Forbidden);
        if (Data.ShopOf(name) is not { } shopId) return new(Platform.Outcome.Invalid, Message: "そのドメインはどの店にもありません");
        if (await cf.Find(name, ct) is { } live) await cf.Delete(live.Id, ct);
        // 消すのは始めに読んだ店の行だけ (その間に外されて別の店が足した行は消さない。Cloudflare は 1 時間ごとの仕事が作り直す)
        return shops.Platform.ReleaseDomain(token, name, shopId);
    }

    /// <summary>行のあるドメインをみな整える (1 時間ごとの仕事)。確かめないまま期限が過ぎた行は整えずに消す。1 つが落ちても続ける</summary>
    public async Task RefreshAll(CancellationToken ct)
    {
        foreach (var hostname in Data.All())
        {
            try
            {
                if (Data.Expired(hostname, Cutoff())) await Expire(hostname, ct);
                else await Ensure(hostname, ct);
            }
            catch (Exception e) when (Transient(e) && !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "[custom-domain] {Hostname} を整えられませんでした", hostname);
            }
        }
    }

    /// <summary>
    /// 確かめないまま期限が過ぎた行を消す (docs/saas.md の「PR 18」の「確かめないままの行を消す」)。Cloudflare から消し、行がまだ期限切れなら消し、
    /// 消せてどの店にもその名前の行が無ければもう一度 Cloudflare から消す (その間に作られたもの)。Cloudflare で消せなければ行は残る (次の時間にまた)
    /// </summary>
    async Task Expire(string hostname, CancellationToken ct)
    {
        if (await cf.Find(hostname, ct) is { } live) await cf.Delete(live.Id, ct);
        if (!Data.Expire(hostname, Cutoff())) return;
        log.LogInformation("[custom-domain] 確かめないまま期限が過ぎた {Hostname} を外しました", hostname);
        if (!Data.Exists(hostname) && await cf.Find(hostname, ct) is { } again) await cf.Delete(again.Id, ct);
    }
}

/// <summary>1 時間ごとに独自ドメインを整える (docs/saas.md の「PR 18」の「整え直す仕事」)</summary>
public sealed class CustomDomainJob(CustomDomains domains, ILogger<CustomDomainJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
                try
                {
                    await domains.RefreshAll(stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogError(e, "[custom-domain] 独自ドメインを整える仕事が落ちました");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
