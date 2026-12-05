using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// saas の買う人のログインのメールの前に、Cloudflare Turnstile で人かを確かめる (docs/saas.md の「PR 11a」)。
/// TURNSTILE_SITE_KEY と TURNSTILE_SECRET_KEY がそろえば開く。TURNSTILE_VERIFY_URL は偽の検証のためだけ
/// </summary>
public sealed record TurnstileConfig(string SiteKey, string Secret, string VerifyUrl)
{
    public const string DefaultVerifyUrl = "https://challenges.cloudflare.com/turnstile/v0/siteverify";

    /// <summary>ウィジェットの action。siteverify の答えの action と比べる</summary>
    public const string Action = "buyer-login";

    /// <summary>報告・問い合わせの口のウィジェットの action (docs/saas.md の「PR 17a」)</summary>
    public const string ReportAction = "report";

    /// <summary>両方無ければ null (買う人のログインは閉じる)。片方だけなら起動しない</summary>
    public static TurnstileConfig? From(Func<string, string?> env, SaasConfig saas)
    {
        var site = env("TURNSTILE_SITE_KEY") is { Length: > 0 } s ? s : null;
        var secret = env("TURNSTILE_SECRET_KEY") is { Length: > 0 } k ? k : null;
        if (site is null && secret is null) return null;
        if (site is null || secret is null)
            throw new InvalidOperationException("TURNSTILE_SITE_KEY と TURNSTILE_SECRET_KEY は両方入れてください");
        var url = env("TURNSTILE_VERIFY_URL") ?? DefaultVerifyUrl;
        // 偽の検証が本番に残ると、誰でもメールを送らせられる
        if (url != DefaultVerifyUrl && saas.Scheme != "http")
            throw new InvalidOperationException("TURNSTILE_VERIFY_URL を替えられるのは SAAS_BASE_DOMAIN が localhost のときだけです (偽の検証のため)");
        return new(site, secret, url);
    }
}

/// <summary>siteverify に答えを確かめる。届かない・遅い・形が違うときも通さない</summary>
public sealed class Turnstile(TurnstileConfig config, HttpClient http, string authHost, ILogger<Turnstile> log)
{
    public string SiteKey => config.SiteKey;

    /// <summary>action はウィジェットに付けた名前 (ログインは <see cref="TurnstileConfig.Action"/>、報告は <see cref="TurnstileConfig.ReportAction"/>)。違えば通さない</summary>
    public async Task<bool> Verify(string? response, string? ip, CancellationToken ct = default, string action = TurnstileConfig.Action)
    {
        if (string.IsNullOrEmpty(response) || response.Length > 2048) return false;
        var form = new List<KeyValuePair<string, string>> { new("secret", config.Secret), new("response", response) };
        if (ip is not null) form.Add(new("remoteip", ip));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var res = await http.PostAsync(config.VerifyUrl, new FormUrlEncodedContent(form), timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                log.LogWarning("Turnstile の siteverify が {Status} を返しました", (int)res.StatusCode);
                return false;
            }
            var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(timeout.Token));
            // hostname は port を含まない
            var host = authHost.Split(':')[0];
            return body?["success"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && success
                && Str(body, "action") == action
                && string.Equals(Str(body, "hostname"), host, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            log.LogWarning(e, "Turnstile を確かめられませんでした");
            return false;
        }
    }

    static string? Str(JsonNode? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
