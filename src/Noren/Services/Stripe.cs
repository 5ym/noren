using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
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
/// Stripe の API のうち、使う 3 つ (Checkout Session の作成と取得、PaymentIntent の取得) だけを
/// HttpClient で呼ぶ。Stripe.net (nupkg 14.6 MB) は使わない。
/// STRIPE_API_URL を入れると、そこ (stripe-mock や e2e の偽の Stripe) に向く。本番では入れない。
/// </summary>
public sealed class StripeApi(IHttpClientFactory http)
{
    public static bool Configured => Env.Get("STRIPE_SECRET_KEY") is not null;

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

    public async Task<JsonObject> GetPaymentIntent(string id, CancellationToken ct = default)
    {
        using var client = Client();
        using var res = await client.GetAsync($"v1/payment_intents/{Uri.EscapeDataString(id)}", ct);
        return await Read(res, ct);
    }
}

/// <summary>Stripe の Webhook の署名 (Stripe-Signature ヘッダ) を確かめる。</summary>
public static class StripeSignature
{
    /// <summary>Stripe の SDK と同じ、署名の時刻の許容幅 (秒)</summary>
    public const long ToleranceSeconds = 300;

    static string Hmac(string secret, long timestamp, string payload) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{payload}")));

    /// <summary>
    /// ヘッダは "t=&lt;秒&gt;,v1=&lt;HMAC-SHA256 の 16 進&gt;,…"。v1 のどれかが合い、時刻が許容幅の中なら通す。
    /// 比べるのは時間が一定の比較 (FixedTimeEquals) で。
    /// </summary>
    public static bool Verify(string payload, string header, string secret, long? nowSeconds = null)
    {
        long? t = null;
        var signatures = new List<string>();
        foreach (var part in header.Split(','))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2) continue;
            if (kv[0] == "t" && long.TryParse(kv[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) t = ts;
            else if (kv[0] == "v1") signatures.Add(kv[1]);
        }
        if (t is null || signatures.Count == 0) return false;
        var now = nowSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (Math.Abs(now - t.Value) > ToleranceSeconds) return false;
        var expected = Encoding.ASCII.GetBytes(Hmac(secret, t.Value, payload));
        return signatures.Any(s => CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(s)));
    }

    /// <summary>テストと e2e が使う、署名つきのヘッダを作る。</summary>
    public static string Header(string payload, string secret, long? timestamp = null)
    {
        var t = timestamp ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return $"t={t.ToString(CultureInfo.InvariantCulture)},v1={Hmac(secret, t, payload)}";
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
