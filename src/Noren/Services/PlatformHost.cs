using System.Globalization;
using System.Net;
using System.Text;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// プラットフォームの管理者の画面 (app.&lt;SAAS_BASE_DOMAIN&gt;。docs/saas.md の「PR 12b」)。
/// 店の入口 (UseShop) より前の別の枝で、店のデータも店のクッキーも読まない。画面は GET / の 1 つで、
/// 「新しい店」と「owner を替える」の欄と、プラットフォームの招待の一覧 (承認・取り消す)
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
        if (!platform.Enabled || !membership.Enabled)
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
                await Home(http, platform, membership, token, null, null);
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
                if (platform.SignIn(req.Query["t"].FirstOrDefault(), bind) is not { } session)
                {
                    await Text(http, 403, "ログインできません (プラットフォームの管理者でないか、ログインをやり直してください)");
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
            case "/shop" or "/owner" when post:
            {
                var form = await req.ReadFormAsync();
                var slug = form["slug"].FirstOrDefault();
                var result = path == "/shop"
                    ? platform.NewShop(token, slug, shops.Origin)
                    : platform.OwnerInvite(token, slug, shops.Origin);
                await Written(http, platform, membership, token, result);
                return;
            }
            case "/approve" or "/cancel" when post:
            {
                var form = await req.ReadFormAsync();
                var hash = form["invite"].FirstOrDefault();
                var result = path == "/approve" ? platform.Approve(token, hash) : platform.Cancel(token, hash);
                if (result.Outcome == Platform.Outcome.Done)
                {
                    SeeOther(http, "/");
                    return;
                }
                await Written(http, platform, membership, token, result);
                return;
            }
            default:
                await Text(http, 404, "Not Found");
                return;
        }
    }

    static Task Written(HttpContext http, Platform platform, IMembership membership, string? token, Platform.Result result) =>
        result.Outcome switch
        {
            Platform.Outcome.Forbidden => Text(http, 403, "できません (ログインが切れたか、その行はもうありません)。画面を開き直してください"),
            Platform.Outcome.Invalid => Home(http, platform, membership, token, null, result.Message, 400),
            _ => Home(http, platform, membership, token, result.Link, null),
        };

    static Task Home(HttpContext http, Platform platform, IMembership membership, string? token, string? link, string? error, int status = 200)
    {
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
        if (link is not null)
        {
            b.Append(CultureInfo.InvariantCulture, $"""
                <section class="link"><h2>招待のリンク (この画面でだけ出します)</h2>
                <p><input readonly aria-label="招待のリンク" value="{Enc(link)}"></p>
                <p class="muted">7 日・1 回きり。受けた人の照合の番号を、noren の外に控えた連絡先で確かめてから承認します。</p></section>
                """);
        }
        b.Append("""
            <section><h2>新しい店</h2>
            <p class="muted">作る前に、頼んだ人の売り手の情報と連絡先を noren の外に控えます。</p>
            <form method="post" action="/shop"><label>slug <input name="slug" required pattern="[a-z0-9-]{1,32}" autocomplete="off"></label>
            <button type="submit">店を作って owner を招く</button></form></section>
            <section><h2>owner を替える</h2>
            <p class="muted">連結アカウントの無い店は戻しません。手順は deploy.md の「owner の戻し方」。</p>
            <form method="post" action="/owner"><label>今の slug <input name="slug" required autocomplete="off"></label>
            <button type="submit">owner を替える招待を作る</button></form></section>
            <section><h2>プラットフォームの招待</h2>
            """);
        var invites = platform.Invites();
        if (invites.Count == 0) b.Append("<p class=\"muted\">ありません。</p>");
        var now = Clock.Now();
        foreach (var i in invites)
        {
            var expired = i.ExpiresAt <= now;
            var state = expired ? "期限切れ"
                : i.AcceptedBy is { } user ? $"{Enc(i.AcceptedName)} ({Enc(i.AcceptedProvider)}) が受けて承認待ち。照合の番号: {Admins.Code(i.ShopId, user)}"
                : "まだ受けていません";
            var until = DateTimeOffset.FromUnixTimeMilliseconds(i.ExpiresAt).ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            b.Append(CultureInfo.InvariantCulture, $"""
                <div class="row"><p><strong>{Enc(i.Slug)}</strong> — {state} (期限 {until})</p>
                """);
            if (!expired && i.AcceptedBy is not null)
            {
                b.Append(CultureInfo.InvariantCulture, $"""
                    <form method="post" action="/approve"><input type="hidden" name="invite" value="{Enc(i.TokenHash)}">
                    <button type="submit" class="primary">承認する (この人を店のただ 1 人の owner にする)</button></form>
                    """);
            }
            b.Append(CultureInfo.InvariantCulture, $"""
                <form method="post" action="/cancel"><input type="hidden" name="invite" value="{Enc(i.TokenHash)}">
                <button type="submit">取り消す</button></form></div>
                """);
        }
        b.Append("</section>");
        return Page(http, status, b.ToString());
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
            .row { border-top: 1px solid #d1d9e0; padding-top: .5rem; display: grid; gap: .5rem; }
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
