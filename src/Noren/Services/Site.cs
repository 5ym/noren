using System.Text.Json.Nodes;
using System.Globalization;
using System.Net.Http.Json;
using Noren.Data;
using Noren.Domain;
using QRCoder;

namespace Noren.Services;

public static class Site
{
    /// <summary>
    /// メール・Stripe の戻り先・QR に書く、このサイトの origin。PUBLIC_URL があればそれを使い、
    /// 無ければリクエストの origin (Host と X-Forwarded-Proto から組まれる)。
    ///
    /// 本番では PUBLIC_URL を入れる。リクエストの Host は客が書き換えられるので、それをそのまま
    /// メールのリンクにすると、他人宛のメールに別のドメインのリンクを載せられてしまう。
    /// saas では入口が決めた店の正式な origin (control の slug から組む。Host は使わない)。
    /// </summary>
    public static string Origin(HttpRequest request) =>
        ShopContext.Of(request.HttpContext)?.Origin ?? Origin(request, Env.Get("PUBLIC_URL"));

    public static string Origin(HttpRequest request, string? publicUrl)
    {
        var fixedUrl = publicUrl?.Trim().TrimEnd('/');
        if (!string.IsNullOrEmpty(fixedUrl)) return new Uri(fixedUrl).GetLeftPart(UriPartial.Authority);
        return $"{request.Scheme}://{request.Host}";
    }

    /// <summary>スタッフが読む URL。端末のカメラの QR リーダーで読んでも、スタッフ画面の注文が開く</summary>
    public static string StaffUrl(string origin, string code) => $"{origin}/staff/o/{code}";

    public static string OrderUrl(string origin, Order order) => $"{origin}/orders/{order.Token}";

    public static string DownloadUrl(string origin, Order order, string slug, string file) =>
        $"{origin}/dl/{order.Token}/{Uri.EscapeDataString(slug)}/{Uri.EscapeDataString(file)}";

    /// <summary>
    /// QR コードの SVG。サーバで作って HTML に埋めるので、JS が無くても出る。
    /// 中身はこちらで作った URL だけ (客の入力は入らない)。
    /// </summary>
    public static string QrSvg(string text)
    {
        using var data = QRCodeGenerator.GenerateQrCode(text, QRCodeGenerator.ECCLevel.M);
        return new SvgQRCode(data).GetGraphic(4, "#000000", "#ffffff", true, SvgQRCode.SizingMode.ViewBoxAttribute);
    }

    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>日本時間の日時 (2026/12/4 14:03:05)。メールの控えに書く</summary>
    public static string JstDateTime(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Jst).ToString("yyyy/M/d H:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>日本時間の日時 (12/4 14:03)。画面に出す</summary>
    public static string JstShort(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Jst).ToString("M/d H:mm", CultureInfo.InvariantCulture);

    /// <summary>日本時間の日時 (2026/12/04 14:03)。客の注文ページに出す</summary>
    public static string JstMedium(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Jst).ToString("yyyy/MM/dd H:mm", CultureInfo.InvariantCulture);

    /// <summary>日本時間の日付 (2026/12/4)</summary>
    public static string JstDate(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).ToOffset(Jst).ToString("yyyy/M/d", CultureInfo.InvariantCulture);
}

/// <summary>
/// 出来事を chat の incoming webhook (Mattermost / Slack の {"text": …} の形式) へ流す。
/// NOTIFY_WEBHOOK_URL が空なら何もしない。
///
/// 待たない。通知は送ったら結果を待たず、相手が落ちていても Stripe への応答は返す
/// (納品の成否はメールで決まり、通知はその報告にすぎない)。失敗はログだけ。
/// </summary>
public sealed class Notifier(IHttpClientFactory http, ILogger<Notifier> log)
{
    public void Send(string text) => SendTo(Env.Get("NOTIFY_WEBHOOK_URL"), text);

    /// <summary>saas の運用者の chat へ (PLATFORM_NOTIFY_WEBHOOK_URL。報告を受けたとき。docs/saas.md の「PR 17a」)。店の注文の知らせは流さない</summary>
    public void SendPlatform(string text) => SendTo(Env.Get("PLATFORM_NOTIFY_WEBHOOK_URL"), text);

    void SendTo(string? webhook, string text)
    {
        var url = webhook?.Trim();
        if (string.IsNullOrEmpty(url)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var client = http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(10);
                using var res = await client.PostAsJsonAsync(url, new JsonObject { ["text"] = text }, NorenJson.Default.JsonObject);
                if (!res.IsSuccessStatusCode) log.LogError("[notify] 通知先が {Status} を返しました", (int)res.StatusCode);
            }
            catch (Exception e)
            {
                log.LogError(e, "[notify] 通知の送信に失敗しました");
            }
        });
    }
}

public static class Square
{
    /// <summary>Square POS のアプリケーション ID。空なら Square の会計は出さない</summary>
    public static string? ApplicationId => Env.Get("SQUARE_APPLICATION_ID");

    /// <summary>
    /// Square POS アプリを開く URL (Android の intent。Square POS API の Web 向けのもの)。
    /// 会計が終わると Square が callback へ戻し、REQUEST_METADATA に入れた「注文の番号.1 回きりの値」で
    /// 会計待ちの注文を済ませる (/staff/square)。
    /// </summary>
    public static string Url(string metadata, long amount, string applicationId, string callback) => string.Join(';',
        "intent:#Intent",
        "action=com.squareup.pos.action.CHARGE",
        "package=com.squareup",
        $"S.com.squareup.pos.WEB_CALLBACK_URI={callback}",
        $"S.com.squareup.pos.CLIENT_ID={applicationId}",
        "S.com.squareup.pos.API_VERSION=v2.0",
        $"i.com.squareup.pos.TOTAL_AMOUNT={amount}",
        "S.com.squareup.pos.CURRENCY_CODE=JPY",
        "S.com.squareup.pos.TENDER_TYPES=com.squareup.pos.TENDER_CARD,com.squareup.pos.TENDER_CASH",
        "l.com.squareup.pos.AUTO_RETURN_TIMEOUT_MS=3200",
        $"S.com.squareup.pos.REQUEST_METADATA={metadata}",
        "end");
}

/// <summary>メールのダウンロードのリンクを、ファイルに解決する。</summary>
public sealed class Downloads(Orders orders, Products products)
{
    /// <summary>ダウンロードの期限 (ms)。支払った日から DownloadDays 日</summary>
    public static long? Until(Order order) =>
        order.PaidAt is { } p ? p + ShopDefaults.DownloadDays * 86_400_000L : null;

    /// <summary>
    /// token が知らないもの・支払われていないもの・注文に無い商品・商品に無いファイル名・実体が無いものは
    /// 全部 404 で、区別は付けない (推測の足掛かりにしない)。期限切れだけ 410 で、購入者に「切れている」と伝える。
    /// </summary>
    public (string? Path, int Status) Resolve(string token, string slug, string file)
    {
        var order = orders.ByToken(token);
        if (order is null || order.Status != Status.Paid) return (null, 404);
        if (!order.Items.Any(i => i.Kind == Kind.Download && i.ProductSlug == slug)) return (null, 404);
        var product = products.Get(slug);
        if (product is null || !product.Files.Contains(file)) return (null, 404);
        if (Until(order) is { } until && Clock.Now() > until) return (null, 410);
        var path = products.FilePath(product.Slug, file);
        return File.Exists(path) ? (path, 200) : (null, 404);
    }
}
