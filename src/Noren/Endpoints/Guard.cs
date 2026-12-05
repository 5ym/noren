using Noren.Data;
using Noren.Services;

namespace Noren.Endpoints;

/// <summary>
/// クッキーの名前と属性、枠の禁止、他所からの要求を断る門 (docs/saas.md の「PR 9」)。
/// saas は店どうしが same-site なので、SameSite=Lax だけでは兄弟の店からの要求を防げない
/// </summary>
public static class Guard
{
    const string SaasMark = "noren.saas";

    /// <summary>saas の要求か (入口が店の正式な origin を置いたか、auth. の枝が印を置いた)。single は false</summary>
    public static bool Saas(HttpContext http) => ShopContext.Of(http)?.Origin is not null || http.Items.ContainsKey(SaasMark);

    /// <summary>auth. の枝の要求に saas の印を置く (店は無いが、クッキーは店と同じ形にする。docs/saas.md の「PR 11a」)</summary>
    public static void MarkSaas(HttpContext http) => http.Items[SaasMark] = true;

    /// <summary>
    /// 状態を変える要求が origin からか。Origin があればそれと同じとき、無ければ Sec-Fetch-Site が same-origin のときだけ
    /// (Origin: null も断る)
    /// </summary>
    public static bool FromOrigin(HttpRequest req, string origin) =>
        req.Headers.Origin.Count > 0
            ? string.Equals(req.Headers.Origin.ToString(), origin, StringComparison.OrdinalIgnoreCase)
            : req.Headers["Sec-Fetch-Site"] == "same-origin";

    /// <summary>トップレベルの画面の読み込みでないと分かる要求 (Sec-Fetch-Dest があって document でない)</summary>
    public static bool NotDocument(HttpRequest req) => req.Headers["Sec-Fetch-Dest"] is { Count: > 0 } dest && dest != "document";

    /// <summary>
    /// アプリのクッキーの名前。saas は __Host- を付ける (兄弟のサブドメインから上書きされない)。single は今の名前のまま
    /// </summary>
    public static string CookieName(HttpContext http, string name) => Saas(http) ? "__Host-" + name : name;

    /// <summary>
    /// アプリのクッキーの属性。JS から読めず、他所からの POST や埋め込みには付かない (Lax)。
    /// saas は要求が http でも Secure (本番は前段で https。*.localhost のブラウザは http でも受ける)。
    /// 消すときも同じ属性で消す (__Host- は Secure と Path=/ が無いと消えない)
    /// </summary>
    public static CookieOptions CookieOptions(HttpContext http, TimeSpan? maxAge = null) => new()
    {
        Path = "/",
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = Saas(http) || http.Request.IsHttps,
        MaxAge = maxAge,
    };

    public static string? ReadCookie(this HttpContext http, string name) => http.Request.Cookies[CookieName(http, name)];

    public static void SetCookie(this HttpContext http, string name, string value, TimeSpan maxAge) =>
        http.Response.Cookies.Append(CookieName(http, name), value, CookieOptions(http, maxAge));

    public static void DeleteCookie(this HttpContext http, string name) =>
        http.Response.Cookies.Delete(CookieName(http, name), CookieOptions(http));

    /// <summary>フォームの改ざん防止のクッキーの名前 (saas)。single は ASP.NET Core の既定のまま</summary>
    public const string AntiforgeryCookie = "__Host-noren_af";

    /// <summary>
    /// saas の改ざん防止のクッキー。要求が http でも Secure にする。
    /// SecurePolicy を Always にすると、改ざん防止は http の要求で例外を出すので、ここで付ける
    /// </summary>
    public sealed class SecureCookie : CookieBuilder
    {
        public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
        {
            var options = base.Build(context, expiresFrom);
            options.Secure = true;
            return options;
        }
    }

    /// <summary>他所からでも受ける状態を変える口 (サーバーからの要求で、中で署名を確かめる)。saas の Origin の確かめを外す一覧はここだけ</summary>
    public static readonly IReadOnlyList<string> CrossOriginAllowed = ["/api/stripe/webhook"];

    /// <summary>GET で状態を変える口。saas はトップレベルの画面の読み込み (Sec-Fetch-Dest: document) だけ通す</summary>
    public static readonly IReadOnlyList<string> StateChangingGets = ["/staff/square"];

    /// <summary>
    /// GET で状態を変えるログインの戻り (OIDC の戻りと、saas の引換券を受ける /login/complete)。Sec-Fetch-Dest があって document でないときだけ断る。
    /// 戻りは state・nonce・PKCE (引換券は 1 回きりと bind のクッキー) でも結ばれているので、Fetch Metadata を送らない古いブラウザ (Safari 16.4 より前) のために、無いときは通す
    /// </summary>
    public static readonly IReadOnlyList<string> OidcCallbacks = [Oidc.CallbackPath, BuyerOidc.CallbackPath, "/login/complete", BuyerAuth.CompletePath];

    /// <summary>ルーティングと同じく、大文字と小文字と末尾の / を区別しない</summary>
    static bool In(IReadOnlyList<string> paths, PathString path) =>
        paths.Any(p => string.Equals(p, path.Value?.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

    static Task Forbid(HttpContext http, string body)
    {
        http.Response.StatusCode = 403;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    /// <summary>全部の応答を枠に入れさせない (single でも)。入口の 404 と /api/health にも付くよう、入口より前に置く</summary>
    public static void UseFrameDeny(this WebApplication app) =>
        app.Use((http, next) =>
        {
            http.Response.Headers.ContentSecurityPolicy = "frame-ancestors 'none'";
            http.Response.Headers.XFrameOptions = "DENY";
            return next(http);
        });

    /// <summary>
    /// saas の要求を、他所からの状態の変更として断る。入口 (UseShop) のすぐ後に置く (店の origin が要る)。single は何もしない
    /// </summary>
    public static void UseCrossOriginGuard(this WebApplication app) =>
        app.Use((http, next) =>
        {
            if (ShopContext.Of(http)?.Origin is not { } origin) return next(http);
            var req = http.Request;
            if ((In(StateChangingGets, req.Path) && req.Headers["Sec-Fetch-Dest"] != "document") || (In(OidcCallbacks, req.Path) && NotDocument(req)))
                return Forbid(http, "このページは、ブラウザで直接開いたときだけ使えます");
            if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method) && !In(CrossOriginAllowed, req.Path) && !FromOrigin(req, origin))
                return Forbid(http, "origin が違います");
            return next(http);
        });
}
