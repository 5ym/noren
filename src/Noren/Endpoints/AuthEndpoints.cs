using Noren.Data;
using Noren.Services;

namespace Noren.Endpoints;

/// <summary>
/// ログイン (OIDC) と、管理画面・スタッフ画面の門番。SvelteKit のアプリの hooks.server.ts と
/// login・logout の +server.ts を移したもの。
/// 管理画面 /admin は admin のロール、スタッフ画面 /staff は staff か admin のロールでログインした人だけ。
/// </summary>
public static class AuthEndpoints
{
    /// <summary>HttpContext.Items に置くログイン中の人の名前</summary>
    public const string UserKey = "user";

    public static Session? User(this HttpContext http) => http.Items[UserKey] as Session;

    // ルーティングは大文字小文字を区別しないので、ここも区別しない (/ADMIN で門番を抜けられないように)
    static bool Under(PathString path, string root) => path.StartsWithSegments(root, StringComparison.OrdinalIgnoreCase);

    static IResult Text(int status, string body) => Results.Text(body, "text/plain; charset=utf-8", statusCode: status);

    /// <summary>
    /// フォームの送信が自分のところからかを、Origin で確かめる (SvelteKit の CSRF の確認と同じ)。
    /// Origin が無いリクエスト (古いブラウザ・curl) は通す。クッキーは SameSite=Lax なので、他所からは付かない
    /// </summary>
    public static bool SameOrigin(HttpContext http) =>
        http.Request.Headers.Origin.FirstOrDefault() is not { } origin || origin == $"{http.Request.Scheme}://{http.Request.Host}";

    static CookieOptions CookieOptions(HttpContext http, TimeSpan maxAge) => new()
    {
        Path = "/",
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = http.Request.IsHttps,
        MaxAge = maxAge,
    };

    /// <summary>クッキーからログイン中の人を読み、/admin と /staff を守る</summary>
    public static void UseAuthGate(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var sessions = http.RequestServices.GetRequiredService<Sessions>();
            if (sessions.Find(http.Request.Cookies[Sessions.Cookie]) is { } session) http.Items[UserKey] = session;

            var path = http.Request.Path;
            var admin = Under(path, "/admin");
            if (admin || Under(path, "/staff"))
            {
                var oidc = http.RequestServices.GetRequiredService<Oidc>();
                if (!oidc.Config.Enabled)
                {
                    await Text(404, "管理画面とスタッフ画面は OIDC を設定すると開きます").ExecuteAsync(http);
                    return;
                }
                var user = http.User();
                if (user is null)
                {
                    // 画面の読み込みだけログインへ送る。fetch やフォームは 401 のほうが分かる
                    var wantsHtml = http.Request.Headers.Accept.ToString().Contains("text/html", StringComparison.Ordinal);
                    if (!HttpMethods.IsGet(http.Request.Method) || !wantsHtml)
                    {
                        await Text(401, "login required").ExecuteAsync(http);
                        return;
                    }
                    http.Response.Redirect($"/login?to={Uri.EscapeDataString(path + http.Request.QueryString)}");
                    return;
                }
                if (admin && user.Role != "admin")
                {
                    await Text(403, "管理者のロールが要ります").ExecuteAsync(http);
                    return;
                }
            }
            await next(http);
        });
    }

    public static void MapAuth(this WebApplication app)
    {
        // ログインを始める。IdP へ送るだけで、こちらでは何も決めない
        app.MapGet("/login", async (HttpContext http, Oidc oidc) =>
        {
            if (!oidc.Config.Enabled) return Text(404, "OIDC が設定されていません");
            var (url, pending) = await oidc.Start(Oidc.RedirectUri(Site.Origin(http.Request)), Oidc.SafeReturn(http.Request.Query["to"].FirstOrDefault()));
            http.Response.Cookies.Append(Sessions.PendingCookie, Oidc.PendingToCookie(pending), CookieOptions(http, Sessions.PendingTtl));
            return Results.Redirect(url);
        });

        // IdP から戻ってくるところ。state が合うことが「自分が始めたログイン」の証拠
        app.MapGet("/login/callback", async (HttpContext http, Oidc oidc, Sessions sessions, ILogger<Oidc> log) =>
        {
            // 人が見る画面。何が起きたか読めないと、設定のどこが悪いのか追えない
            static IResult Failed(string message) => Text(403, $"ログインできませんでした: {message}");

            if (!oidc.Config.Enabled) return Text(404, "OIDC が設定されていません");
            var pending = Oidc.ReadPending(http.Request.Cookies[Sessions.PendingCookie]);
            http.Response.Cookies.Delete(Sessions.PendingCookie, new CookieOptions { Path = "/" });
            var q = http.Request.Query;
            if (q["error"].FirstOrDefault() is { } error) return Failed($"{error} {q["error_description"].FirstOrDefault() ?? ""}".Trim());
            if (pending is null) return Failed("ログインの途中の控えがありません。もう一度お試しください");
            if (q["state"].FirstOrDefault() != pending.State) return Failed("state が合いません");
            if (q["code"].FirstOrDefault() is not { Length: > 0 } code) return Failed("code がありません");

            (string Subject, string Name, string Role) who;
            try
            {
                who = await oidc.Complete(code, Oidc.RedirectUri(Site.Origin(http.Request)), pending);
            }
            catch (Exception e) when (e is OidcException or HttpRequestException or TaskCanceledException)
            {
                log.LogWarning("ログインを断りました: {Reason}", e.Message);
                return Failed(e.Message);
            }
            var session = sessions.Create(who.Subject, who.Name, who.Role);
            log.LogInformation("ログイン: {Name} ({Role})", who.Name == "" ? who.Subject : who.Name, who.Role);
            http.Response.Cookies.Append(Sessions.Cookie, session.Id, CookieOptions(http, Sessions.Ttl));
            // 戻る先が決まっていなければ、ロールに合った画面へ
            var to = pending.To == "/" ? (who.Role == "admin" ? "/admin" : "/staff") : pending.To;
            return Results.Redirect(to, permanent: false, preserveMethod: false);
        });

        // POST だけ。リンクを踏ませてログアウトさせられないように
        app.MapPost("/logout", (HttpContext http, Sessions sessions) =>
        {
            if (!SameOrigin(http)) return Text(403, "origin が違います");
            sessions.Destroy(http.Request.Cookies[Sessions.Cookie]);
            http.Response.Cookies.Delete(Sessions.Cookie, new CookieOptions { Path = "/" });
            return Results.Redirect("/");
        }).DisableAntiforgery();

        // 送るファイルのアップロード。multipart ではなく本文そのものを PUT で受け、そのままディスクに流す。
        // 数百 MB のカタログをメモリに載せないため。管理画面の upload.js が呼ぶ (門番がログインを確かめている)
        app.MapPut("/admin/{slug}/files/{name}", async (string slug, string name, HttpContext http, Products products) =>
        {
            if (!SameOrigin(http)) return Text(403, "origin が違います");
            try
            {
                await products.SaveFile(slug, name, http.Request.Body, http.RequestAborted);
            }
            catch (ProductException e)
            {
                return Text(400, e.Message);
            }
            return Results.Json(new { ok = true });
        });
    }
}
