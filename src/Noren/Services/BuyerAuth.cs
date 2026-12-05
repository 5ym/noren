using System.Net;
using System.Text;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// saas の買う人のログイン (docs/saas.md の「PR 11a」)。店の /me のボタンから auth.&lt;SAAS_BASE_DOMAIN&gt; へ来て、PR 6 のメールの確認で
/// auth の控え (30 日) を作り、PR 10a と同じ 60 秒・1 回きりの引換券で店へ渡す。初めての店には本人が確かめたときだけ券を出す
/// </summary>
public static class BuyerAuth
{
    public const string Root = "/buyer";

    /// <summary>店が券を受ける口</summary>
    public const string CompletePath = "/me/complete";

    /// <summary>auth の窓口のうち買う人の口 (/buyer と /buyer/*)</summary>
    public static bool Owns(PathString path) => path.StartsWithSegments(Root, StringComparison.OrdinalIgnoreCase);

    const string Html = "text/html; charset=utf-8";

    static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    static Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    /// <summary>券を持って店の正式な origin へ (control の slug から組んだもの)</summary>
    static void ToShop(HttpContext http, string origin, string ticket, bool afterPost)
    {
        http.Response.StatusCode = afterPost ? StatusCodes.Status303SeeOther : StatusCodes.Status302Found;
        http.Response.Headers.Location = $"{origin}{CompletePath}?t={ticket}";
    }

    /// <summary>auth の窓口の要求の決まった値</summary>
    sealed record Ctx(HttpContext Http, SaasConfig Saas, Shops Shops, Buyers Buyers, Turnstile Turnstile, BuyerLoginConfig Config);

    public static async Task Handle(HttpContext http, SaasConfig saas)
    {
        var sp = http.RequestServices;
        if (sp.GetService<Turnstile>() is not { } turnstile || sp.GetService<Buyers>() is not { } buyers)
        {
            await Text(http, 404, "Not Found");
            return;
        }
        var x = new Ctx(http, saas, (Shops)sp.GetRequiredService<IShopResolver>(), buyers, turnstile, sp.GetRequiredService<BuyerLoginConfig>());
        var req = http.Request;
        http.Response.Headers.CacheControl = "no-store";
        // リンクのトークンを他所への Referer に残さない (no-referrer だとフォームの Origin が null になり断られる)
        http.Response.Headers["Referrer-Policy"] = "same-origin";
        var path = req.Path.Value?.TrimEnd('/').ToLowerInvariant() ?? "";
        var get = HttpMethods.IsGet(req.Method);
        var post = HttpMethods.IsPost(req.Method);
        if (post && !Guard.FromOrigin(req, saas.AuthOrigin))
        {
            await Text(http, 403, "origin が違います");
            return;
        }
        switch (path)
        {
            case Root when get:
                // 券を出すことがあるので、画像や fetch からは使わせない
                if (Guard.NotDocument(req))
                {
                    await Text(http, 403, "このページは、ブラウザで直接開いたときだけ使えます");
                    return;
                }
                await Start(x, req.Query["shop"].ToString(), req.Query["bind"].ToString());
                return;
            case Root + "/email" when post:
                await Email(x);
                return;
            case Root + "/code" when post:
                await Code(x);
                return;
            case Root + "/link" when get:
                await Page(http, 200, $"""
                    <p>ボタンを押すとログインします。</p>
                    <form method="post" action="{Root}/link">
                    <input type="hidden" name="t" value="{Enc(req.Query["t"])}">
                    <button type="submit" class="primary">ログインする</button>
                    </form>
                    """);
                return;
            case Root + "/link" when post:
                await Link(x);
                return;
            case Root + "/consent" when post:
                await Consent(x);
                return;
            case Root + "/logout" when post:
                await Logout(x);
                return;
            default:
                await Text(http, 404, "Not Found");
                return;
        }
    }

    /// <summary>戻る店の正式な origin。店が control に無い・bind の形が違えば null</summary>
    static string? Target(Ctx x, string shopId, string bind) =>
        AdminLogin.BindShape().IsMatch(bind) ? x.Shops.OriginOf(shopId) : null;

    static Task BadStart(HttpContext http) => Text(http, 400, "ログインを始められません。店のログインのボタンからやり直してください");

    static async Task<(string Shop, string Bind, IFormCollection Form)> ReadForm(HttpContext http)
    {
        var form = http.Request.HasFormContentType ? await http.Request.ReadFormAsync() : FormCollection.Empty;
        return (form["shop"].ToString(), form["bind"].ToString(), form);
    }

    static async Task Start(Ctx x, string shop, string bind)
    {
        if (Target(x, shop, bind) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        if (x.Buyers.FindAuth(x.Http.ReadCookie(Buyers.Cookie)) is { } auth)
        {
            // 知らせることを確かめた店には黙って券を出す。初めての店は本人に確かめる
            if (x.Buyers.HasConsent(auth.BuyerId, shop))
            {
                ToShop(x.Http, origin, x.Buyers.IssueTicket(shop, bind, auth, consent: false), afterPost: false);
                return;
            }
            await Page(x.Http, 200, $"""
                <p><strong>{Enc(new Uri(origin).Host)}</strong> に <strong>{Enc(auth.Email)}</strong> を知らせてログインします。</p>
                <form method="post" action="{Root}/consent">{Hidden(shop, bind)}<button type="submit" class="primary">知らせてログインする</button></form>
                <form method="post" action="{Root}/logout">{Hidden(shop, bind)}<button type="submit">別のアドレスでログインする</button></form>
                """);
            return;
        }
        await EmailPage(x, 200, shop, bind, origin, null, ShowCode(x, shop, bind));
    }

    /// <summary>コードの欄を出すか: bind のクッキーの生きている確認が、この画面の店と bind のもの</summary>
    static bool ShowCode(Ctx x, string shop, string bind) => x.Buyers.Pending(x.Http.ReadCookie(Buyers.BindCookie)) == (shop, bind);

    static string Hidden(string shop, string bind) =>
        $"""<input type="hidden" name="shop" value="{Enc(shop)}"><input type="hidden" name="bind" value="{Enc(bind)}">""";

    static Task EmailPage(Ctx x, int status, string shop, string bind, string origin, string? message, bool showCode, bool error = false)
    {
        var b = new StringBuilder();
        b.Append($"<p><strong>{Enc(new Uri(origin).Host)}</strong> にログインし、メールアドレスをこの店に知らせます。</p>");
        if (message is not null) b.Append($"""<p class="{(error ? "err" : "info")}" role="status">{Enc(message)}</p>""");
        if (showCode)
        {
            b.Append($"""
                <form method="post" action="{Root}/code">{Hidden(shop, bind)}
                <label for="code">メールの 6 桁のコード</label>
                <input id="code" name="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" required>
                <button type="submit" class="primary">ログインする</button>
                </form>
                """);
        }
        b.Append($"""
            <form method="post" action="{Root}/email">{Hidden(shop, bind)}
            <label for="email">メールアドレス</label>
            <input id="email" name="email" type="email" autocomplete="email" required>
            <div class="cf-turnstile" data-sitekey="{Enc(x.Turnstile.SiteKey)}" data-action="{TurnstileConfig.Action}"></div>
            <button type="submit"{(showCode ? "" : " class=\"primary\"")}>{(showCode ? "メールを送り直す" : "ログインのメールを送る")}</button>
            </form>
            """);
        return Page(x.Http, status, b.ToString(), turnstile: true);
    }

    static async Task Email(Ctx x)
    {
        var (shop, bind, form) = await ReadForm(x.Http);
        if (Target(x, shop, bind) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        var ip = x.Config.ClientIp(x.Http.Request);
        if (!await x.Turnstile.Verify(form["cf-turnstile-response"].ToString(), ip, x.Http.RequestAborted))
        {
            await EmailPage(x, 400, shop, bind, origin, "確認できませんでした。もう一度お試しください", ShowCode(x, shop, bind), error: true);
            return;
        }
        if (Buyers.Normalize(form["email"].ToString()) is not { } email)
        {
            await EmailPage(x, 400, shop, bind, origin, "メールアドレスの形が正しくありません (半角の英数字で入れてください)", ShowCode(x, shop, bind), error: true);
            return;
        }
        var started = x.Buyers.Start(email, ip, null, shop, bind);
        if (started.Bind is { } b) x.Http.SetCookie(Buyers.BindCookie, b, Buyers.ChallengeTtl);
        else if (x.Http.ReadCookie(Buyers.BindCookie) is null) x.Http.SetCookie(Buyers.BindCookie, Rand.Token(), Buyers.ChallengeTtl);
        if (started.Send)
        {
            var host = new Uri(origin).Host;
            try
            {
                await x.Http.RequestServices.GetRequiredKeyedService<IMailSender>(PlatformMail.Key).Send(new MailMessage(email, $"ログインのご案内 | {host}", string.Join("\n",
                    $"{host} のご注文の確認のログインです。",
                    "",
                    $"コード: {started.Code}",
                    "",
                    "このブラウザで開く場合は、次のリンクからも進めます (10 分間)。",
                    $"{x.Saas.AuthOrigin}{Root}/link?t={started.Link}",
                    "",
                    "お心当たりが無い場合は、このメールを無視してください。")));
            }
            catch (Exception e)
            {
                x.Http.RequestServices.GetRequiredService<ILogger<Buyers>>().LogError(e, "ログインのメールを送れませんでした");
            }
        }
        // 答えはいつも同じ (アドレスの有無も上限も漏らさない)。コードの欄もいつも出す
        await EmailPage(x, 200, shop, bind, origin, "メールを送りました。届いたコードを入れるか、メールのリンクを開いてください。", showCode: true);
    }

    static async Task Code(Ctx x)
    {
        var (shop, bind, form) = await ReadForm(x.Http);
        if (Target(x, shop, bind) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        var (result, verified) = x.Buyers.VerifyCode(x.Http.ReadCookie(Buyers.BindCookie), form["code"].ToString(), (shop, bind));
        if (result == Buyers.CodeResult.Ok)
        {
            await Finish(x, verified!);
            return;
        }
        var message = result switch
        {
            Buyers.CodeResult.Wrong => "コードが違います",
            Buyers.CodeResult.Locked => "コードは使えなくなりました。メールのリンクを開くか、メールを送り直してください",
            _ => "コードの期限が切れたか、送り直す前のメールのコードです。いちばん新しいメールのコードを入れてください",
        };
        await EmailPage(x, 400, shop, bind, origin, message, showCode: true, error: true);
    }

    static async Task Link(Ctx x)
    {
        var (_, _, form) = await ReadForm(x.Http);
        var (result, verified) = x.Buyers.VerifyLink(form["t"].ToString(), x.Http.ReadCookie(Buyers.BindCookie));
        if (result == Buyers.LinkResult.Ok && verified!.ShopId is not null)
        {
            await Finish(x, verified);
            return;
        }
        await Page(x.Http, 400, result == Buyers.LinkResult.OtherBrowser
            ? "<p class=\"err\">メールを頼んだブラウザで開くか、そのブラウザでメールのコードを入れてください</p>"
            : "<p class=\"err\">リンクの期限が切れたか、もう使われています。店のログインのボタンからやり直してください</p>");
    }

    /// <summary>
    /// 確かめたアドレスで auth にログインし (前の auth の控えとそこから入った店の控えは消す)、確認を始めた店に知らせることを書いて、
    /// 確認の行の店と bind で券を出す (フォームの値は使わない)
    /// </summary>
    static async Task Finish(Ctx x, Buyers.Verified verified)
    {
        if (verified.ShopId is not { } shop || verified.HandoffHash is not { } bind || x.Shops.OriginOf(shop) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        var token = x.Buyers.SignInAuth(verified.Email, x.Http.ReadCookie(Buyers.Cookie));
        x.Http.DeleteCookie(Buyers.BindCookie);
        x.Http.SetCookie(Buyers.Cookie, token, Buyers.Ttl);
        var auth = x.Buyers.FindAuth(token)!;
        ToShop(x.Http, origin, x.Buyers.IssueTicket(shop, bind, auth, consent: true), afterPost: true);
    }

    static async Task Consent(Ctx x)
    {
        var (shop, bind, _) = await ReadForm(x.Http);
        if (Target(x, shop, bind) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        if (x.Buyers.FindAuth(x.Http.ReadCookie(Buyers.Cookie)) is not { } auth)
        {
            await EmailPage(x, 400, shop, bind, origin, "ログインが切れました。もう一度メールアドレスを入れてください", ShowCode(x, shop, bind), error: true);
            return;
        }
        ToShop(x.Http, origin, x.Buyers.IssueTicket(shop, bind, auth, consent: true), afterPost: true);
    }

    static async Task Logout(Ctx x)
    {
        var (shop, bind, _) = await ReadForm(x.Http);
        x.Buyers.EndAuth(x.Http.ReadCookie(Buyers.Cookie));
        x.Http.DeleteCookie(Buyers.Cookie);
        if (Target(x, shop, bind) is not { } origin)
        {
            await BadStart(x.Http);
            return;
        }
        await EmailPage(x, 200, shop, bind, origin, null, ShowCode(x, shop, bind));
    }

    static Task Page(HttpContext http, int status, string body, bool turnstile = false)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = Html;
        var script = turnstile ? """<script src="https://challenges.cloudflare.com/turnstile/v0/api.js" async defer></script>""" : "";
        return http.Response.WriteAsync($$"""
            <!DOCTYPE html>
            <html lang="ja">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta name="robots" content="noindex">
            <title>ログイン</title>
            <style>
            body { font-family: system-ui, sans-serif; margin: 0; padding: 2rem 1rem; color: #1f2328; background: #fff; }
            main { max-width: 28rem; margin: 0 auto; display: grid; gap: 1rem; }
            form { display: grid; gap: .5rem; }
            input, button { font: inherit; padding: .6rem .75rem; border-radius: .5rem; border: 1px solid #8c959f; }
            button { background: #f6f8fa; cursor: pointer; }
            button.primary { background: #1f6feb; border-color: #1f6feb; color: #fff; }
            .err { color: #b3261e; }
            </style>
            {{script}}
            </head>
            <body><main>
            <h1>ログイン</h1>
            {{body}}
            </main></body>
            </html>
            """);
    }

    // ---- 店の口 ----

    /// <summary>店の Host の口: ログインを始める (POST /me/start) と、券を受ける (GET /me/complete)。saas で買う人のログインを開いたときだけ</summary>
    public static void MapBuyerHandoff(this WebApplication app, SaasConfig saas)
    {
        app.MapPost("/me/start", (HttpContext http, ShopContext shop, BuyerLoginConfig config) =>
        {
            if (!config.Enabled) return Results.NotFound();
            var bind = AdminLogin.Handoff(http);
            // POST のあとの移動は 303 (GET で auth へ)
            http.Response.Headers.Location = $"{saas.AuthOrigin}{Root}?shop={shop.Id}&bind={bind}";
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        }).DisableAntiforgery();

        app.MapGet(CompletePath, (HttpContext http, ShopContext shop, BuyerLoginConfig config, IServiceProvider sp) =>
        {
            if (!config.Enabled || sp.GetService<Buyers>() is not { } buyers) return Results.NotFound();
            var bind = http.ReadCookie(AdminLogin.HandoffCookie);
            http.DeleteCookie(AdminLogin.HandoffCookie);
            http.Response.Headers.CacheControl = "no-store";
            if (buyers.Redeem(http.Request.Query["t"].FirstOrDefault(), shop.Id, bind) is not { } token)
                return Results.Text("ログインをやり直してください", "text/plain; charset=utf-8", statusCode: 403);
            // 前の控えが残っていれば消す (同じブラウザでログインし直したとき。出どころの auth の控えは残す)
            buyers.Forget(http.ReadCookie(Buyers.Cookie));
            http.SetCookie(Buyers.Cookie, token, Buyers.Ttl);
            return Results.Redirect("/me");
        });
    }
}
