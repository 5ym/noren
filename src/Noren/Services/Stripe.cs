using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>Stripe の API が返したエラー。</summary>
public sealed class StripeException(string message, int status) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Stripe の API のうち、使うもの (Checkout Session の作成・取得・PaymentIntent からの検索、PaymentIntent・Charge の取得) だけを
/// HttpClient で呼ぶ (返った JSON をそのまま読む。e2e の偽の Stripe もこれだけ真似ればよい)。
/// Webhook の署名の確認だけは公式の Stripe.net (EventUtility.ValidateSignature) に任せる (Checkout.cs の Webhook)。
/// STRIPE_API_URL を入れると、そこ (stripe-mock や e2e の偽の Stripe) に向く。本番では入れない。
/// saas (<paramref name="connected"/>) では、呼び出しはみな店の連結アカウント (<see cref="For"/>) で Stripe-Account を付ける。
/// アカウントの無いまま呼ぶと例外 (プラットフォームのアカウントで決済を作らない・読まない。docs/saas.md の「PR 13」)
/// </summary>
public sealed class StripeApi(IHttpClientFactory http, bool connected = false, string? account = null)
{
    public static bool Configured => Env.Get("STRIPE_SECRET_KEY") is not null;

    /// <summary>キーが本番か (sk_live_・rk_live_)。thin のイベントの livemode と比べる</summary>
    public static bool LiveKey => Env.Get("STRIPE_SECRET_KEY") is { } k && k.Contains("_live_", StringComparison.Ordinal);

    /// <summary>saas の呼び出しの元か (連結アカウントが要る)</summary>
    public bool Connected => connected;

    /// <summary>連結アカウントの呼び出し (saas)。id が空なら例外</summary>
    public StripeApi For(string? accountId) =>
        string.IsNullOrEmpty(accountId) ? throw new InvalidOperationException("連結アカウントの id が空です") : new(http, connected, accountId);

    /// <summary>
    /// Stripe のダッシュボードのその決済のページ。返金・不審請求・入金はそこで扱う (docs/saas.md の「第 1 段」)。
    /// テストのキー (sk_test_・rk_test_) ならテストの側を開く。PaymentIntent が無ければ null
    /// </summary>
    public static string? DashboardUrl(string? paymentIntentId) => DashboardUrl(paymentIntentId, Env.Get("STRIPE_SECRET_KEY"));

    public static string? DashboardUrl(string? paymentIntentId, string? key) =>
        paymentIntentId is null
            ? null
            : $"https://dashboard.stripe.com/{(key is not null && key.Contains("_test_", StringComparison.Ordinal) ? "test/" : "")}payments/{Uri.EscapeDataString(paymentIntentId)}";

    HttpClient Client()
    {
        // SDK に空のキーを渡したときの分かりにくいエラーより先に、何を設定し忘れたかを言う
        var key = Env.Get("STRIPE_SECRET_KEY") ?? throw new InvalidOperationException("STRIPE_SECRET_KEY が設定されていません");
        if (connected && account is null) throw new InvalidOperationException("saas の Stripe の呼び出しに連結アカウントがありません");
        var client = http.CreateClient();
        if (account is not null) client.DefaultRequestHeaders.Add("Stripe-Account", account);
        client.BaseAddress = new Uri((Env.Get("STRIPE_API_URL") ?? "https://api.stripe.com").TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    internal static async Task<JsonObject> Read(HttpResponseMessage res, CancellationToken ct)
    {
        var body = await res.Content.ReadAsStringAsync(ct);
        JsonObject? json;
        try
        {
            json = JsonNode.Parse(body) as JsonObject;
        }
        catch (JsonException)
        {
            // 前段のゲートウェイが返す HTML (502 など)。状態コードと本文を下の例外に残す
            json = null;
        }
        if (!res.IsSuccessStatusCode)
        {
            var message = json?["error"]?["message"]?.GetValue<string>() ?? (body.Length > 200 ? body[..200] : body);
            throw new StripeException($"Stripe: {(int)res.StatusCode} {message}", (int)res.StatusCode);
        }
        return json ?? throw new StripeException("Stripe: 応答が JSON ではありません", (int)res.StatusCode);
    }

    /// <summary>Checkout Session を作る。form は Stripe の角かっこ記法の欄 (line_items[0][quantity] など)。</summary>
    public async Task<JsonObject> CreateCheckoutSession(IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.PostAsync("v1/checkout/sessions", new FormUrlEncodedContent(form), ct);
        return await Read(res, ct);
    }

    public async Task<JsonObject> GetCheckoutSession(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/checkout/sessions/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }

    /// <summary>PaymentIntent から Checkout Session を引く (返金のイベントから注文を探すとき。無ければ null)</summary>
    public async Task<JsonObject?> FindSessionByPaymentIntent(string paymentIntentId, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/checkout/sessions?payment_intent={Uri.EscapeDataString(paymentIntentId)}&limit=1", ct);
        var list = await Read(res, ct);
        return list["data"] is JsonArray { Count: > 0 } data ? data[0] as JsonObject : null;
    }

    /// <summary>Charge を取る (全額を返したかの今の状態を読む)</summary>
    public async Task<JsonObject> GetCharge(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/charges/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }

    /// <summary>Refund を取る (refund.updated の返金の charge を引く)</summary>
    public async Task<JsonObject> GetRefund(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/refunds/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }

    /// <summary>charge の返金の一覧 (手数料を返す前に、決まっていない返金が無いかを見る。docs/saas.md の「PR 15」)</summary>
    public async Task<List<JsonObject>> ListRefunds(string chargeId, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/refunds?charge={Uri.EscapeDataString(chargeId)}&limit=100", ct);
        var list = await Read(res, ct);
        // 続きがあるときは、読んでいない返金を決まっていないとみなす (手数料を早く返さない)
        if (list["has_more"] is JsonValue more && more.TryGetValue<bool>(out var hasMore) && hasMore) return [new JsonObject { ["status"] = "pending" }];
        return list["data"] is JsonArray data ? [.. data.OfType<JsonObject>()] : [];
    }

    public async Task<JsonObject> GetPaymentIntent(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/payment_intents/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }
}

/// <summary>
/// 今の店の決済 (scoped。docs/saas.md の「PR 13」)。single は今のキーそのもの、saas は店の今の連結アカウント (無ければ <see cref="Api"/> が null) と手数料
/// </summary>
public sealed class ShopStripe(StripeApi? api, bool saas, long feeBp)
{
    /// <summary>この店の Stripe の呼び出し。saas で連結アカウントの無い店は null</summary>
    public StripeApi? Api => api;

    public bool Saas => saas;

    /// <summary>手数料の万分率 (saas だけ)</summary>
    public long FeeBp => feeBp;

    /// <summary>オンライン決済ができるか (キーがあり、saas は連結アカウントがある)。無ければ購入のボタンを出さない</summary>
    public bool Available => StripeApi.Configured && api is not null;

    /// <summary>手数料 (円)。金額 × 万分率 / 10000 を整数で切り捨て</summary>
    public long Fee(long amount) => saas ? amount * feeBp / 10000 : 0;
}

/// <summary>JsonNode を読む小さな道具。</summary>
static class Json
{
    public static string? Str(this JsonNode? node, string key) =>
        node?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static long? Long(this JsonNode? node, string key) =>
        node?[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : null;

    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
