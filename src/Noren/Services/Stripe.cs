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
/// </summary>
public sealed class StripeApi(IHttpClientFactory http)
{
    public static bool Configured => Env.Get("STRIPE_SECRET_KEY") is not null;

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
        var client = http.CreateClient();
        client.BaseAddress = new Uri((Env.Get("STRIPE_API_URL") ?? "https://api.stripe.com").TrimEnd('/') + "/");
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    static async Task<JsonObject> Read(HttpResponseMessage res, CancellationToken ct)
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

    public async Task<JsonObject> GetPaymentIntent(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/payment_intents/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }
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
