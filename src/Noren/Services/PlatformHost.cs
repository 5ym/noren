using System.Globalization;
using System.Net;
using System.Text;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// プラットフォームの管理者の画面 (app.&lt;SAAS_BASE_DOMAIN&gt;。docs/saas.md の「PR 12b」)。
/// 店の入口 (UseShop) より前の別の枝で、店のデータも店のクッキーも読まない。画面は GET / の 1 つで、
/// 「新しい店」の欄だけ (店を作って最初の owner の招待のリンクを一度だけ出す)
/// </summary>
public static class PlatformHost
{
    /// <summary>プラットフォームの管理者の控えのクッキー (app. の Host だけ。__Host- が付く)</summary>
    public const string Cookie = "noren_platform";

    const string Html = "text/html; charset=utf-8";

    static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    static Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    static void SeeOther(HttpContext http, string location)
    {
        http.Response.StatusCode = StatusCodes.Status303SeeOther;
        http.Response.Headers.Location = location;
    }

    public static void UsePlatformHost(this WebApplication app, SaasConfig saas)
    {
        // /api/health は Host に依らず入口 (UseShop) が答える
        app.MapWhen(http => string.Equals(http.Request.Host.Value, saas.AppHost, StringComparison.OrdinalIgnoreCase)
            && !http.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase), branch =>
        {
            branch.Run(http =>
            {
                // クッキーは店と同じ形 (__Host- と Secure)
                Guard.MarkSaas(http);
                return Handle(http, saas);
            });
        });
    }

    static async Task Handle(HttpContext http, SaasConfig saas)
    {
        var sp = http.RequestServices;
        var shops = (Shops)sp.GetRequiredService<IShopResolver>();
        var platform = shops.Platform;
        var membership = sp.GetRequiredService<IMembership>();
        if (!membership.Enabled)
        {
            await Text(http, 404, "Not Found");
            return;
        }
        var req = http.Request;
        http.Response.Headers.CacheControl = "no-store";
        // 招待のリンクを他所への Referer に残さない (no-referrer だとフォームの Origin が null になり断られる)
        http.Response.Headers["Referrer-Policy"] = "same-origin";
        var path = req.Path.Value?.TrimEnd('/').ToLowerInvariant() ?? "";
        var get = HttpMethods.IsGet(req.Method);
        var post = HttpMethods.IsPost(req.Method);
        if (post && !Guard.FromOrigin(req, saas.AppOrigin))
        {
            await Text(http, 403, "origin が違います");
            return;
        }
        var token = http.ReadCookie(Cookie);
        switch (path)
        {
            case "" when get:
                await Home(http, shops, membership, token, null, null);
                return;
            case "/login/start" when post:
                {
                    var form = await req.ReadFormAsync();
                    var given = form["provider"].FirstOrDefault();
                    var provider = string.IsNullOrEmpty(given) ? AdminLogin.Google : given;
                    if (!membership.Providers.Contains(provider))
                    {
                        await Text(http, 400, "ログインを始められません");
                        return;
                    }
                    var bind = AdminLogin.Handoff(http);
                    SeeOther(http, $"{saas.AuthOrigin}/start?platform=1&provider={provider}&bind={bind}");
                    return;
                }
            case "/login/complete" when get:
                {
                    // 券を受けるので、画像や fetch からは使わせない (Fetch Metadata を送らない古いブラウザは通す)
                    if (Guard.NotDocument(req))
                    {
                        await Text(http, 403, "このページは、ブラウザで直接開いたときだけ使えます");
                        return;
                    }
                    var bind = http.ReadCookie(AdminLogin.HandoffCookie);
                    http.DeleteCookie(AdminLogin.HandoffCookie);
                    var signedIn = platform.SignIn(req.Query["t"].FirstOrDefault(), bind);
                    if (signedIn.Token is not { } session)
                    {
                        // 券と bind が通った本人にだけ、PLATFORM_ADMINS に入れる値を見せる (最初の管理者が自分の値を知る道)
                        await Text(http, 403, signedIn.Key is { } key
                            ? $"プラットフォームの管理者ではありません。この人を管理者にするには、PLATFORM_ADMINS に {key} を入れて起動し直してください"
                            : "ログインをやり直してください");
                        return;
                    }
                    platform.Destroy(token);
                    http.SetCookie(Cookie, session, Admins.SessionTtl);
                    SeeOther(http, "/");
                    return;
                }
            case "/logout" when post:
                platform.Destroy(token);
                http.DeleteCookie(Cookie);
                SeeOther(http, "/");
                return;
            case "/shop" when post:
                {
                    var form = await req.ReadFormAsync();
                    var result = platform.NewShop(token, form["slug"].FirstOrDefault(), shops.Origin);
                    await (result.Outcome switch
                    {
                        Platform.Outcome.Forbidden => Text(http, 403, "できません (ログインが切れました)。画面を開き直してください"),
                        Platform.Outcome.Invalid => Home(http, shops, membership, token, null, result.Message, 400),
                        _ => Home(http, shops, membership, token, result.Link, null, notice: result.Message),
                    });
                    return;
                }
            case "/shop/pause" or "/shop/resume" when post:
                {
                    // 店を止める・戻す (docs/saas.md の「PR 17a」)
                    var form = await req.ReadFormAsync();
                    var result = platform.SetPaused(token, form["slug"].FirstOrDefault(), path == "/shop/pause");
                    await (result.Outcome switch
                    {
                        Platform.Outcome.Forbidden => Text(http, 403, "できません (ログインが切れました)。画面を開き直してください"),
                        Platform.Outcome.Invalid => Home(http, shops, membership, token, null, result.Message, 400),
                        _ => Home(http, shops, membership, token, null, null, notice: result.Message),
                    });
                    return;
                }
            case "/domain/release" when post && sp.GetService<CustomDomains>() is { } domains:
                {
                    // 店のドメインを放す (docs/saas.md の「PR 18」の「戻れないとき」)
                    var form = await req.ReadFormAsync();
                    Platform.Result result;
                    try
                    {
                        result = await domains.Release(token, form["hostname"].FirstOrDefault(), http.RequestAborted);
                    }
                    catch (Exception e) when (e is CloudflareException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
                    {
                        sp.GetRequiredService<ILogger<CustomDomains>>().LogError(e, "ドメインを放せませんでした");
                        result = new(Platform.Outcome.Invalid, Message: "Cloudflare とのやり取りに失敗しました。しばらくしてからお試しください");
                    }
                    await (result.Outcome switch
                    {
                        Platform.Outcome.Forbidden => Text(http, 403, "できません (ログインが切れました)。画面を開き直してください"),
                        Platform.Outcome.Invalid => Home(http, shops, membership, token, null, result.Message, 400),
                        _ => Home(http, shops, membership, token, null, null, notice: result.Message),
                    });
                    return;
                }
            default:
                await Text(http, 404, "Not Found");
                return;
        }
    }

    static Task Home(HttpContext http, Shops shops, IMembership membership, string? token, string? link, string? error, int status = 200, string? notice = null)
    {
        var platform = shops.Platform;
        var b = new StringBuilder();
        if (platform.Find(token) is not { } name)
        {
            b.Append("<p>プラットフォームの管理者だけが使えます。</p>");
            foreach (var provider in membership.Providers)
            {
                b.Append(CultureInfo.InvariantCulture, $"""
                    <form method="post" action="/login/start"><input type="hidden" name="provider" value="{Enc(provider)}">
                    <button type="submit" class="primary">{(provider == AdminLogin.Microsoft ? "Microsoft" : "Google")} でログイン</button></form>
                    """);
            }
            return Page(http, status, b.ToString());
        }
        b.Append(CultureInfo.InvariantCulture, $"""
            <p>{Enc(name)} としてログインしています。</p>
            <form method="post" action="/logout"><button type="submit">ログアウト</button></form>
            """);
        if (error is not null) b.Append(CultureInfo.InvariantCulture, $"<p class=\"err\" role=\"alert\">{Enc(error)}</p>");
        if (notice is not null) b.Append(CultureInfo.InvariantCulture, $"<p role=\"status\"><strong>{Enc(notice)}</strong></p>");
        if (link is not null)
        {
            b.Append(CultureInfo.InvariantCulture, $"""
                <section class="link"><h2>最初の owner の招待のリンク (この画面でだけ出します)</h2>
                <p><input readonly aria-label="招待のリンク" value="{Enc(link)}"></p>
                <p class="muted">7 日・1 回きりで、開いてログインした人がすぐ owner になります。頼んだ本人に直に渡してください。</p></section>
                """);
        }
        b.Append("""
            <section><h2>新しい店</h2>
            <form method="post" action="/shop"><label>slug <input name="slug" required pattern="[a-z0-9-]{1,32}" autocomplete="off"></label>
            <button type="submit">店を作って最初の owner を招く</button></form></section>
            <section><h2>店を止める・戻す</h2>
            <p class="muted">止めた店は、お店の画面と新しい注文が止まります (管理・スタッフ・ご注文済みの注文のページとダウンロードは動きます)。Stripe には何もしません。</p>
            <form method="post"><label>止める・戻す店の slug <input name="slug" required pattern="[a-z0-9-]{1,32}" autocomplete="off"></label>
            <button type="submit" formaction="/shop/pause">止める</button>
            <button type="submit" formaction="/shop/resume">戻す</button></form></section>
            """);
        if (http.RequestServices.GetService<CustomDomains>() is not null)
        {
            b.Append("""
                <section><h2>店のドメインを放す</h2>
                <p class="muted">正式なドメインが壊れて owner が入れない店・他の店が足したまま確かめていないドメインのとき。Cloudflare から消し、行を消し、正式ならサブドメインに戻します。</p>
                <form method="post" action="/domain/release"><label>ドメイン <input name="hostname" required maxlength="253" autocomplete="off"></label>
                <button type="submit">放す</button></form></section>
                """);
        }
        ReportList(http, shops, b);
        return Page(http, status, b.ToString());
    }

    /// <summary>報告・問い合わせの一覧 (新しい順に 50 件と「前へ」。docs/saas.md の「PR 17a」)。外の人が書いた値はみな Enc を通す</summary>
    static void ReportList(HttpContext http, Shops shops, StringBuilder b)
    {
        var before = long.TryParse(http.Request.Query["before"], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (long?)null;
        var rows = shops.Reports.List(before);
        b.Append("<section><h2>報告・問い合わせ</h2>");
        if (rows.Count == 0) b.Append("<p class=\"muted\">ありません。</p>");
        foreach (var r in rows)
        {
            b.Append(CultureInfo.InvariantCulture, $"""
                <article class="report"><p><strong>{Enc(Reports.Label(r.Kind))}</strong> · {Enc(r.Slug)}{(r.Paused ? " (止めています)" : "")} · {Site.JstMedium(r.CreatedAt)} · <a href="mailto:{Enc(r.Email)}">{Enc(r.Email)}</a></p>
                <p class="body">{Enc(r.Body)}</p>
                """);
            if (r.Kind == "disclosure") b.Append(Disclosure(shops, r.ShopId));
            b.Append("</article>");
        }
        if (rows.Count > 0) b.Append(CultureInfo.InvariantCulture, $"<p><a href=\"/?before={rows[^1].Id}\">前へ</a></p>");
        b.Append("</section>");
    }

    /// <summary>開示の請求に答えるための、店の表記の販売業者・所在地・電話番号・問い合わせ先 (公開しない値も)。店の DB を開けなければ「読めません」</summary>
    static string Disclosure(Shops shops, string shopId)
    {
        try
        {
            var shop = new Settings(shops.ForBackground(shopId, "開示の請求に答える (app.)").Db).Shop();
            var t = shop.Tokushoho;
            return $"<p class=\"muted\">店の表記: 販売業者 {Enc(t.GetValueOrDefault("seller"))} / 所在地 {Enc(t.GetValueOrDefault("address"))} / 電話番号 {Enc(t.GetValueOrDefault("phone"))} / 問い合わせ先 {Enc(shop.Email)}</p>";
        }
        catch (Exception e) when (e is ShopException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return "<p class=\"err\">店の表記を読めません</p>";
        }
    }

    static Task Page(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = Html;
        return http.Response.WriteAsync($$"""
            <!DOCTYPE html>
            <html lang="ja">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>プラットフォームの管理</title>
            <style>
            body { font-family: system-ui, sans-serif; margin: 0; padding: 2rem 1rem; color: #1f2328; background: #fff; }
            main { max-width: 40rem; margin: 0 auto; display: grid; gap: 1rem; }
            form { display: flex; flex-wrap: wrap; gap: .5rem; align-items: end; }
            input, button { font: inherit; padding: .6rem .75rem; border-radius: .5rem; border: 1px solid #8c959f; }
            input[readonly] { width: 100%; box-sizing: border-box; }
            button { background: #f6f8fa; cursor: pointer; }
            button.primary { background: #1f6feb; border-color: #1f6feb; color: #fff; }
            .err { color: #b3261e; }
            .muted { color: #59636e; }
            .report { border-top: 1px solid #d0d7de; padding-top: .5rem; }
            .report .body { white-space: pre-wrap; overflow-wrap: anywhere; }
            </style>
            </head>
            <body><main>
            <h1>プラットフォームの管理</h1>
            {{body}}
            </main></body>
            </html>
            """);
    }
}
