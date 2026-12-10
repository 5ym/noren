using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// プラットフォームの側の Stripe の呼び出し (saas。docs/saas.md の「PR 14」「PR 15」「PR 15b」)。連結アカウントを作る・Account Link を作る・アカウントの状態を読む・手数料を返す・手数料の請求書を出す。
/// v2 の API (/v2/core/*) は本文が JSON。手数料 (/v1/application_fees) は v1 の form。Stripe-Version は <see cref="ApiVersion"/>。Stripe-Account は付けない
/// (店の決済の呼び出しは <see cref="StripeApi.For"/> の側。この型からは決済を作らない・読まない)
/// </summary>
public sealed class StripePlatform(IHttpClientFactory http)
{
    /// <summary>
    /// 呼び出しに付ける Stripe-Version (v2 の API は版を付けないと断られる)。前は Stripe.net の版 (StripeConfiguration.ApiVersion) を付けていた。
    /// Stripe.net 53.2.1 の版をそのまま写した。上げるときは v2 の本文と返りの形が変わらないかを https://docs.stripe.com/changelog で確かめてから
    /// </summary>
    public const string ApiVersion = "2026-11-18.endive";

    HttpClient Client()
    {
        var key = Env.Get("STRIPE_SECRET_KEY") ?? throw new InvalidOperationException("STRIPE_SECRET_KEY が設定されていません");
        var client = http.CreateClient();
        client.BaseAddress = new Uri((Env.Get("STRIPE_API_URL") ?? "https://api.stripe.com").TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        client.DefaultRequestHeaders.Add("Stripe-Version", ApiVersion);
        return client;
    }

    static Task<JsonObject> Read(HttpResponseMessage res, CancellationToken ct) => StripeApi.Read(res, ct);

    /// <summary>
    /// 店の連結アカウントを作る。本文は店の id だけに依る決まった値 (同じ鍵で本文が変わると Stripe が断るので、店の名前やアドレスを入れない)。
    /// フルのダッシュボード、手数料と損失は Stripe が店から取る (direct charges。docs/saas.md の 5)。作ったアカウントの id を返す
    /// </summary>
    public async Task<string> CreateAccount(string shopId, string idempotencyKey, CancellationToken ct = default)
    {
        using var client = Client();
        using var req = new HttpRequestMessage(HttpMethod.Post, "v2/core/accounts")
        {
            Content = NorenJson.Content(new JsonObject
            {
                ["dashboard"] = "full",
                ["identity"] = new JsonObject { ["country"] = "jp" },
                ["configuration"] = new JsonObject
                {
                    ["merchant"] = new JsonObject { ["capabilities"] = new JsonObject { ["card_payments"] = new JsonObject { ["requested"] = true } } },
                },
                ["defaults"] = new JsonObject
                {
                    ["currency"] = "jpy",
                    ["responsibilities"] = new JsonObject { ["fees_collector"] = "stripe", ["losses_collector"] = "stripe" },
                },
                ["metadata"] = new JsonObject { ["shop"] = shopId },
            }),
        };
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        using var res = await client.SendAsync(req, ct);
        var account = await Read(res, ct);
        return account.Str("id") is { Length: > 0 } id ? id : throw new StripeException("Stripe: アカウントの id がありません", (int)res.StatusCode);
    }

    /// <summary>本人確認と口座を店が Stripe の画面で済ませるリンク (1 回きり・短い)。戻り先は returnUrl (期限切れも同じ所)</summary>
    public async Task<string> CreateOnboardingLink(string accountId, string returnUrl, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.PostAsync("v2/core/account_links", NorenJson.Content(new JsonObject
        {
            ["account"] = accountId,
            ["use_case"] = new JsonObject
            {
                ["type"] = "account_onboarding",
                ["account_onboarding"] = new JsonObject
                {
                    ["configurations"] = new JsonArray("merchant"),
                    ["return_url"] = returnUrl,
                    ["refresh_url"] = returnUrl,
                },
            },
        }), ct);
        var link = await Read(res, ct);
        return link.Str("url") is { Length: > 0 } url ? url : throw new StripeException("Stripe: リンクの URL がありません", (int)res.StatusCode);
    }

    /// <summary>プラットフォームの手数料 (application fee)。返したか (refunded) と、どの連結アカウントから取ったか (account) を読む (docs/saas.md の「PR 15」)</summary>
    public async Task<JsonObject> GetApplicationFee(string feeId, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/application_fees/{Uri.EscapeDataString(feeId)}", ct);
        return await Read(res, ct);
    }

    /// <summary>手数料の残りを全部返す (額を付けない)。鍵は手数料ごとに 1 つ (二度呼んでも 1 回)</summary>
    public async Task RefundApplicationFee(string feeId, CancellationToken ct = default)
    {
        using var client = Client();
        using var req = new HttpRequestMessage(HttpMethod.Post, $"v1/application_fees/{Uri.EscapeDataString(feeId)}/refunds")
        {
            Content = new FormUrlEncodedContent([]),
        };
        req.Headers.Add("Idempotency-Key", $"noren-fee-refund-{feeId}");
        using var res = await client.SendAsync(req, ct);
        await Read(res, ct);
    }

    /// <summary>v1 の GET (手数料の請求書。docs/saas.md の「PR 15b」)。path はクエリ込み</summary>
    public async Task<JsonObject> Get(string path, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync(path, ct);
        return await Read(res, ct);
    }

    /// <summary>v1 の一覧を全部のページ読む (starting_after で続ける)。query は ? の後ろ (無ければ空)</summary>
    public async Task<List<JsonObject>> ListAll(string path, string query = "", CancellationToken ct = default)
    {
        var all = new List<JsonObject>();
        string? after = null;
        while (true)
        {
            var q = $"limit=100{(query.Length > 0 ? "&" + query : "")}{(after is null ? "" : "&starting_after=" + Uri.EscapeDataString(after))}";
            var page = await Get($"{path}?{q}", ct);
            var data = page["data"] as JsonArray ?? throw new StripeException("Stripe: 一覧に data がありません", 200);
            foreach (var item in data)
                if (item is JsonObject o) all.Add(o);
            if (page["has_more"]?.GetValue<bool>() != true || data.Count == 0) return all;
            after = (data[^1] as JsonObject).Str("id") ?? throw new StripeException("Stripe: 一覧の id がありません", 200);
        }
    }

    /// <summary>v1 の POST (form)。鍵があれば付ける</summary>
    public async Task<JsonObject> Post(string path, IEnumerable<KeyValuePair<string, string>> form, string? idempotencyKey = null, CancellationToken ct = default)
    {
        using var client = Client();
        using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = new FormUrlEncodedContent(form) };
        if (idempotencyKey is not null) req.Headers.Add("Idempotency-Key", idempotencyKey);
        using var res = await client.SendAsync(req, ct);
        return await Read(res, ct);
    }

    /// <summary>
    /// 連結アカウントに customer の構成を足す (請求書の宛先にするため。docs/saas.md の「PR 15b」)。
    /// 毎回同じ本文なので、二度呼んでも変わらない
    /// </summary>
    public async Task AddCustomerConfiguration(string accountId, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.PostAsync($"v2/core/accounts/{Uri.EscapeDataString(accountId)}", NorenJson.Content(new JsonObject
        {
            ["configuration"] = new JsonObject { ["customer"] = new JsonObject() },
        }), ct);
        await Read(res, ct);
    }

    /// <summary>アカウントがカードの決済を受け付けているか (card_payments が active)。noren には写さず、画面を開いたときだけ読む</summary>
    public async Task<bool> AcceptsPayments(string accountId, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v2/core/accounts/{Uri.EscapeDataString(accountId)}?include[0]=configuration.merchant", ct);
        var account = await Read(res, ct);
        return account["configuration"]?["merchant"]?["capabilities"]?["card_payments"].Str("status") == "active";
    }
}
