using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Noren.Data;
using Noren.Services;

namespace Noren.Endpoints;

/// <summary>
/// ログイン (OIDC) と、管理画面・スタッフ画面の門番。IdP とのやり取りは OpenIdConnect ハンドラ (Services/Oidc.cs)。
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
    /// フォームの送信が自分のところからかを、Origin で確かめる。
    /// 比べる相手は <see cref="Site.Origin(HttpRequest)"/> (saas は店の正式な origin、single は PUBLIC_URL の origin で、無ければリクエストの origin)。Host ヘッダは信じない。
    /// Origin が無いリクエスト (古いブラウザ・curl) は通す。クッキーは SameSite=Lax なので、他所からの POST には付かない。
    /// saas は店どうしが same-site なので、その前に門 (Guard.UseCrossOriginGuard) が Origin の無い要求も Sec-Fetch-Site で断る
    /// </summary>
    public static bool SameOrigin(HttpContext http) => Matches(http, Site.Origin(http.Request));

    public static bool SameOrigin(HttpContext http, string? publicUrl) => Matches(http, Site.Origin(http.Request, publicUrl));

    static bool Matches(HttpContext http, string expected) =>
        http.Request.Headers.Origin.FirstOrDefault() is not { } origin || string.Equals(origin, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>クッキーからログイン中の人を読み、/admin と /staff を守る</summary>
    public static void UseAuthGate(this WebApplication app)
    {
        app.Use(async (http, next) =>
        {
            var membership = http.RequestServices.GetRequiredService<IMembership>();
            if (membership.Current(http) is { } session) http.Items[UserKey] = session;

            var path = http.Request.Path;
            var admin = Under(path, "/admin");
            if (admin || Under(path, "/staff"))
            {
                if (!membership.Enabled)
                {
                    await Text(404, "管理画面とスタッフ画面は、ログインの手段 (OIDC) を設定すると開きます").ExecuteAsync(http);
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

    public static void MapAuth(this WebApplication app, SaasConfig? saas)
    {
        // ログインを始める。IdP へ送るのはハンドラ (state・nonce・PKCE もハンドラが作って確かめる)。
        // 戻り (/login/callback) もハンドラが受け、ロールを見て DB の控えを作る (Services/Oidc.cs)
        // saas は Google のボタンの画面 (Components/Pages/Login.razor) が受ける。single はここが先に受ける (WithOrder)
        if (saas is null)
        {
            app.MapGet("/login", (HttpContext http, IMembership membership) =>
                !membership.Enabled
                    ? Text(404, "OIDC が設定されていません")
                    : Results.Challenge(new AuthenticationProperties { RedirectUri = Oidc.SafeReturn(http.Request.Query["to"].FirstOrDefault()) }, [Oidc.Scheme])).WithOrder(-1);
        }
        else
        {
            app.MapAdminLogin(saas);
        }

        // POST だけ。リンクを踏ませてログアウトさせられないように
        app.MapPost("/logout", (HttpContext http, IMembership membership) =>
        {
            if (!SameOrigin(http)) return Text(403, "origin が違います");
            membership.SignOut(http);
            return Results.Redirect("/");
        }).DisableAntiforgery();

        // 送るファイルのアップロード。multipart ではなく本文そのものを PUT で受け、そのままディスクに流す。
        // 数百 MB のカタログをメモリに載せないため。管理画面の admin.js が呼ぶ (門番がログインを確かめている)
        app.MapPut("/admin/{slug}/files/{name}", async (string slug, string name, HttpContext http, Products products) =>
        {
            if (!SameOrigin(http)) return Text(403, "origin が違います");
            try
            {
                await products.SaveFile(slug, name, http.Request.Body, http.RequestAborted, http.Request.ContentLength);
            }
            catch (ProductException e)
            {
                return Text(e.Status, e.Message);
            }
            return Results.Json(new JsonObject { ["ok"] = true }, NorenJson.Default.JsonObject);
        });
    }
}
