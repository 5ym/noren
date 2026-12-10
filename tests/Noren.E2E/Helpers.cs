using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Noren.E2E;

public static partial class Helpers
{
    public const string WebhookSecret = "whsec_e2e";

    /// <summary>
    /// ログインする。偽 IdP は画面を出さずにすぐ戻してくるので、行き先に着けばログイン済み。
    /// role は偽 IdP が id_token に載せるロール (admin / staff)。
    /// </summary>
    public static async Task Login(IPage page, string role = "admin")
    {
        await Logout(page);
        Side.NextRole = role;
        await page.GotoAsync("/login");
        if (role == "admin")
        {
            await Expect(page).ToHaveURLAsync(new Regex("/admin$"));
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "商品", Exact = true })).ToBeVisibleAsync();
        }
        else
        {
            await Expect(page).ToHaveURLAsync(new Regex("/staff$"));
            await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "スタッフ", Exact = true })).ToBeVisibleAsync();
        }
    }

    public static Task<IAPIResponse> Logout(IPage page) =>
        page.APIRequest.PostAsync("/logout", new() { MaxRedirects = 0, Headers = new Dictionary<string, string> { ["origin"] = AppHost.Url } });

    /// <summary>1x1 の PNG。画像のアップロードに使う</summary>
    public static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    static readonly Dictionary<string, string> KindLabel = new()
    {
        ["download"] = "ダウンロード商品",
        ["goods"] = "会場で受け取り",
        ["ticket"] = "入場チケット",
    };

    /// <summary>商品を作って、その編集ページに居る。</summary>
    public static async Task CreateProduct(IPage page, string slug, string name, int price = 500, string kind = "download")
    {
        await Login(page);
        // 既にあれば編集ページへ。失敗したテストの立て直しで二度走っても通るように
        if ((await page.APIRequest.GetAsync($"/admin/{slug}")).Ok)
        {
            await page.GotoAsync($"/admin/{slug}");
            return;
        }
        // 商品の追加は畳んである
        await page.Locator("summary", new() { HasText = "商品の追加" }).ClickAsync();
        await page.GetByLabel(KindLabel[kind]).CheckAsync();
        await page.GetByLabel(new Regex("^slug")).FillAsync(slug);
        await page.GetByLabel("商品名").FillAsync(name);
        await page.GetByLabel(new Regex("^価格")).FillAsync(price.ToString(CultureInfo.InvariantCulture));
        await page.GetByRole(AriaRole.Button, new() { Name = "作成して編集へ" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex($"/admin/{slug}$"));
    }

    /// <summary>送るファイルを 1 つ入れる (MIME を持たない拡張子でも通ることの確認を兼ねる)。</summary>
    public static async Task UploadFile(IPage page, string name, string body = "dummy")
    {
        await page.GetByLabel("送るファイルを選ぶ").SetInputFilesAsync(new FilePayload
        {
            Name = name,
            MimeType = "application/octet-stream",
            Buffer = Encoding.UTF8.GetBytes(body),
        });
        await Expect(page.Locator("li").Filter(new() { HasText = name })).ToBeVisibleAsync();
    }

    /// <summary>種類 (サイズなど) を足す</summary>
    public static async Task AddVariants(IPage page, params string[] names)
    {
        await page.GetByLabel(new Regex("^種類を足す")).FillAsync(string.Join("\n", names));
        await page.GetByRole(AriaRole.Button, new() { Name = "種類の追加", Exact = true }).ClickAsync();
        await Eventually(async () => names.All((await VariantNames(page)).Contains), "足した種類が並ぶ");
    }

    /// <summary>編集画面に並んでいる種類の名前</summary>
    public static Task<string[]> VariantNames(IPage page) =>
        page.GetByLabel("種類の名前").EvaluateAllAsync<string[]>("els => els.map((e) => e.value)");

    /// <summary>条件が満たされるまで待つ (Playwright の expect.poll の代わり。既定 5 秒)</summary>
    public static async Task Eventually(Func<Task<bool>> condition, string what, int timeoutMs = 5_000)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (await condition()) return;
            if (DateTime.UtcNow > until) throw new TimeoutException($"{timeoutMs} ms 待っても満たされない: {what}");
            await Task.Delay(100);
        }
    }

    /// <summary>メールの本文から注文ページの道 (/orders/&lt;token&gt;) を取り出す</summary>
    public static string OrderPath(Mail? mail)
    {
        var m = OrderLink().Match(mail?.Text ?? "");
        if (!m.Success) throw new InvalidOperationException("メールに注文ページのリンクが無い");
        return m.Groups[1].Value;
    }

    [GeneratedRegex(@"http://127\.0\.0\.1:4173(/orders/[\w-]+)")]
    private static partial Regex OrderLink();

    /// <summary>届いたメールのうち、宛先が to の最後のもの</summary>
    public static Mail? LastMailTo(string to) => Side.Mails().LastOrDefault(m => m.To.Contains(to));

    /// <summary>
    /// Stripe が付けるのと同じ Stripe-Signature ヘッダ (t=&lt;秒&gt;,v1=&lt;HMAC-SHA256 の 16 進&gt;)。
    /// 確かめる側 (アプリの StripeSignature) とは別に、作る側はここで仕様どおりに自前で組む
    /// </summary>
    public static string StripeSignature(string payload, string secret)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var v1 = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{payload}")));
        return $"t={t},v1={v1}";
    }

    /// <summary>Stripe が送ってくる形の Webhook を、正しい署名付きで叩く。</summary>
    public static Task<IAPIResponse> Webhook(IAPIRequestContext request, JsonObject session,
        string type = "checkout.session.completed", string secret = WebhookSecret)
    {
        var obj = new JsonObject { ["object"] = "checkout.session" };
        foreach (var (k, v) in session) obj[k] = v?.DeepClone();
        var payload = new JsonObject
        {
            ["id"] = $"evt_{Guid.NewGuid()}",
            ["object"] = "event",
            ["type"] = type,
            ["data"] = new JsonObject { ["object"] = obj },
        }.ToJsonString();
        return request.PostAsync("/api/stripe/webhook", new()
        {
            DataString = payload,
            Headers = new Dictionary<string, string>
            {
                ["content-type"] = "application/json",
                ["stripe-signature"] = StripeSignature(payload, secret),
            },
        });
    }

    /// <summary>saas の api. の送り先に、Stripe の thin のイベントを正しい署名付きで送る (docs/saas.md の「PR 13」)</summary>
    public static async Task<(HttpStatusCode Status, string Body)> ThinWebhook(string type, string context, string objectId)
    {
        var payload = new JsonObject
        {
            ["id"] = $"evt_{Guid.NewGuid():N}",
            ["object"] = "v2.core.event",
            ["type"] = type,
            ["livemode"] = false,
            ["created"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["context"] = context,
            ["related_object"] = new JsonObject { ["id"] = objectId, ["type"] = "checkout_session", ["url"] = $"/v1/checkout/sessions/{objectId}" },
        }.ToJsonString();
        using var http = new HttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:4176/stripe/webhook") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        req.Headers.Host = "api." + AppHost.SaasBase;
        req.Headers.Add("Stripe-Signature", StripeSignature(payload, WebhookSecret));
        using var res = await http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// <summary>いま開いている商品ページで「購入する」を押し、偽の決済画面に着いたら Session を返す</summary>
    public static async Task<JsonObject> StartCheckout(IPage page)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "購入する" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex("/stripe/pay/cs_test_"));
        return Side.Session(new Uri(page.Url).Segments[^1]);
    }

    public static readonly (string Email, string Name) Buyer = ("buyer@example.test", "購入 太郎");

    public static JsonObject Customer((string Email, string Name) c) => new() { ["email"] = c.Email, ["name"] = c.Name };

    /// <summary>Checkout で払ったことにして Webhook を送る (カード)。Session を返す</summary>
    public static async Task<JsonObject> PayByCard(IAPIRequestContext request, JsonObject session)
    {
        var paid = Side.PatchSession(Id(session), new JsonObject
        {
            ["payment_status"] = "paid",
            ["status"] = "complete",
            ["customer_details"] = Customer(Buyer),
        });
        var res = await Webhook(request, paid);
        await Assert.That(await res.TextAsync()).IsEqualTo("delivered");
        return paid;
    }

    public static string Id(JsonObject session) => session["id"]!.GetValue<string>();

    public static string SuccessUrl(JsonObject session) => session["success_url"]!.GetValue<string>();

    /// <summary>当日払いで予約して、その注文ページ (QR が出る) に居る。予約のフォームの開き方は商品ページのまま</summary>
    public static async Task Reserve(IPage page, string email, string name, string ticketKind = "一般", Regex? reserveToggle = null)
    {
        await page.GotoAsync("/items/sample-ticket");
        await page.GetByLabel(ticketKind, new() { Exact = true }).FillAsync("1");
        await page.GetByText(reserveToggle ?? new Regex("当日払いで予約する")).First.ClickAsync();
        await page.GetByLabel(new Regex("^メールアドレス")).FillAsync(email);
        await page.GetByLabel("お名前").FillAsync(name);
        await page.GetByRole(AriaRole.Button, new() { Name = "当日払いで予約する" }).ClickAsync();
        await Expect(page).ToHaveURLAsync(new Regex("/orders/"));
    }

    /// <summary>注文ページの QR の下に出る番号</summary>
    public static async Task<string> CodeOn(IPage page) => (await page.Locator("code.code").TextContentAsync())?.Trim() ?? "";
}
