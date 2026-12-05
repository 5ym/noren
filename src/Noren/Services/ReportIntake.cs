using System.Net;
using System.Text;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// 店の報告・問い合わせの口 (auth. の /buyer/report?shop=&lt;slug&gt;。docs/saas.md の「PR 17a」)。
/// 店の外に置くので、ログインも店へのアドレスの同意も要らず、止めた店でも使える。Turnstile を通ったときだけ書き、メールは送らない
/// </summary>
public static class ReportIntake
{
    public const string Path = BuyerAuth.Root + "/report";

    /// <summary>店の足元・特商法の表記・止めた店の画面から開く URL。Turnstile が無ければ (口が無いので) null</summary>
    public static string? Url(IServiceProvider sp, string? slug) =>
        slug is not null && sp.GetService<Turnstile>() is not null && sp.GetService<IShopResolver>() is Shops shops
            ? $"{shops.Config.AuthOrigin}{Path}?shop={Uri.EscapeDataString(slug)}"
            : null;

    static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    /// <summary>運用者の chat への知らせ。本文とアドレスは載せない (一覧は app. の画面で見る)</summary>
    public static string Notice(string kind, string slug, string appOrigin) => $"🚩 報告 ({Reports.Label(kind)}) {slug} {appOrigin}";

    public static async Task Handle(HttpContext http, Shops shops, Turnstile turnstile, string? ip, bool post)
    {
        var form = post && http.Request.HasFormContentType ? await http.Request.ReadFormAsync() : null;
        var slug = form is not null ? form["shop"].ToString() : http.Request.Query["shop"].ToString();
        if (shops.BySlug(slug) is not { } shop)
        {
            http.Response.StatusCode = 404;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync("その店はありません");
            return;
        }
        if (form is null)
        {
            await Page(http, 200, turnstile, shop.Slug, null, null, null, null);
            return;
        }
        var kind = form["kind"].ToString();
        var email = Buyers.Normalize(form["email"].ToString());
        var body = form["body"].ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        string? error = null;
        if (!Reports.Kinds.Any(k => k.Kind == kind)) error = "種類を選んでください";
        else if (email is null) error = "返事のメールアドレスの形が正しくありません (半角の英数字で入れてください)";
        else if (body.Length == 0 || body.Length > Reports.BodyMax) error = $"本文は 1〜{Reports.BodyMax} 文字で書いてください";
        else if (!await turnstile.Verify(form["cf-turnstile-response"].ToString(), ip, http.RequestAborted, TurnstileConfig.ReportAction))
            error = "確認できませんでした。もう一度お試しください";
        if (error is not null)
        {
            await Page(http, 400, turnstile, shop.Slug, error, kind, form["email"].ToString(), body);
            return;
        }
        var (outcome, notify) = shops.Reports.Add(shop.Id, kind, email!, body, ip);
        if (outcome == Reports.Outcome.TooMany)
        {
            await Page(http, 429, turnstile, shop.Slug, "送られた数が多すぎます。しばらくしてからお試しください", kind, email, body);
            return;
        }
        // 本文とアドレスは chat に載せない (一覧は app. の画面で見る)
        if (notify) http.RequestServices.GetRequiredService<Notifier>().SendPlatform(Notice(kind, shop.Slug, shops.Config.AppOrigin));
        await BuyerAuth.Page(http, 200, $"<p role=\"status\">受け付けました。運営から {Enc(email)} へ返事することがあります。</p>", title: "報告・問い合わせ");
    }

    static Task Page(HttpContext http, int status, Turnstile turnstile, string slug, string? error, string? kind, string? email, string? body)
    {
        var b = new StringBuilder();
        b.Append($"<p><strong>{Enc(slug)}</strong> の店について、運営 (プラットフォーム) に知らせます。店には送りません。</p>");
        if (error is not null) b.Append($"<p class=\"err\" role=\"alert\">{Enc(error)}</p>");
        b.Append($"""
            <form method="post" action="{Path}"><input type="hidden" name="shop" value="{Enc(slug)}">
            <label for="kind">種類</label>
            <select id="kind" name="kind" required><option value="">選んでください</option>
            """);
        foreach (var (k, label) in Reports.Kinds)
            b.Append($"<option value=\"{k}\"{(k == kind ? " selected" : "")}>{Enc(label)}</option>");
        b.Append($"""
            </select>
            <label for="email">返事のメールアドレス</label>
            <input id="email" name="email" type="email" autocomplete="email" required maxlength="200" value="{Enc(email)}">
            <label for="body">内容 ({Reports.BodyMax} 文字まで。注文の番号や商品の名前があれば書いてください)</label>
            <textarea id="body" name="body" rows="8" required maxlength="{Reports.BodyMax}">{Enc(body)}</textarea>
            <div class="cf-turnstile" data-sitekey="{Enc(turnstile.SiteKey)}" data-action="{TurnstileConfig.ReportAction}"></div>
            <button type="submit" class="primary">送る</button>
            </form>
            <p class="muted">開示の請求は、請求する理由も書いてください。返事は運営から手で送ります。</p>
            """);
        return BuyerAuth.Page(http, status, b.ToString(), turnstile: true, title: "報告・問い合わせ");
    }
}
