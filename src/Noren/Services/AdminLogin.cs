using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// 今ログインしている店の管理者・スタッフ (docs/saas.md の「PR 10a」)。門番・/logout・画面の名前はここから読む。
/// single は今の OIDC_* のロールと店の DB の控え、saas は control の控えと店ごとの member
/// </summary>
public interface IMembership
{
    /// <summary>管理画面とスタッフ画面を開けるか (ログインの手段が設定されている)</summary>
    bool Enabled { get; }

    /// <summary>今の店でログインしている人。役は admin か staff</summary>
    Session? Current(HttpContext http);

    void SignOut(HttpContext http);
}

/// <summary>single: 今のまま (OIDC_* の IdP のロールと、店の DB の控え)</summary>
public sealed class SingleMembership(OidcConfig config) : IMembership
{
    public bool Enabled => config.Enabled;

    public Session? Current(HttpContext http) => http.RequestServices.GetRequiredService<Sessions>().Find(http.ReadCookie(Sessions.Cookie));

    public void SignOut(HttpContext http)
    {
        http.RequestServices.GetRequiredService<Sessions>().Destroy(http.ReadCookie(Sessions.Cookie));
        http.DeleteCookie(Sessions.Cookie);
    }
}

/// <summary>saas: control の控えを今の店で引き、役は毎回 member から</summary>
public sealed class SaasMembership(Admins admins, GoogleConfig? google) : IMembership
{
    public bool Enabled => google is not null;

    public Session? Current(HttpContext http) => admins.Find(http.ReadCookie(Sessions.Cookie), ShopContext.Of(http)!.Id);

    public void SignOut(HttpContext http)
    {
        admins.Destroy(http.ReadCookie(Sessions.Cookie));
        http.DeleteCookie(Sessions.Cookie);
    }
}

/// <summary>
/// saas の管理者の Google。GOOGLE_CLIENT_ID と GOOGLE_CLIENT_SECRET がそろえば開く。
/// GOOGLE_ISSUER は偽の IdP のためだけ (既定は本物の Google)
/// </summary>
public sealed record GoogleConfig(string Issuer, string ClientId, string ClientSecret)
{
    public const string DefaultIssuer = "https://accounts.google.com";

    /// <summary>
    /// 人の鍵は (google, sub) なので、偽の発行元が本番に残ると好きな sub で既にいる人になれる。
    /// 既定でない GOOGLE_ISSUER は、SAAS_BASE_DOMAIN が localhost (手元と e2e) のときだけ受ける
    /// </summary>
    public static GoogleConfig? From(Func<string, string?> env, SaasConfig saas)
    {
        if (env("GOOGLE_CLIENT_ID") is not { Length: > 0 } id || env("GOOGLE_CLIENT_SECRET") is not { Length: > 0 } secret) return null;
        var issuer = (env("GOOGLE_ISSUER") ?? DefaultIssuer).TrimEnd('/');
        if (issuer != DefaultIssuer && saas.Scheme != "http")
            throw new InvalidOperationException("GOOGLE_ISSUER を替えられるのは SAAS_BASE_DOMAIN が localhost のときだけです (偽の IdP のため)");
        return new(issuer, id, secret);
    }
}

/// <summary>
/// saas の管理者のログインの窓口 (docs/saas.md の「PR 10a」)。
/// 店は bind のクッキーを付けて auth.&lt;SAAS_BASE_DOMAIN&gt; へ送り、auth は IdP で確かめて 60 秒・1 回きりの引換券を作り、
/// control から組んだ店の正式な origin へ送る。店はクッキーのハッシュが券と合うときだけ控えを作る
/// </summary>
public static partial class AdminLogin
{
    /// <summary>IdP の名前。admin_user.provider とスキームと戻りのパスに使う</summary>
    public const string Google = "google";

    /// <summary>auth の Host だけが受ける IdP の戻り。店の Host では 404</summary>
    public const string CallbackRoot = "/oidc";

    public static string CallbackPath(string provider) => $"{CallbackRoot}/{provider}";

    /// <summary>店のブラウザに結ぶクッキー (10 分)。値は 256 ビットの乱数で、auth にはハッシュだけを渡す</summary>
    public const string HandoffCookie = "noren_handoff";

    static readonly TimeSpan HandoffTtl = TimeSpan.FromMinutes(10);

    /// <summary>SHA-256 の base64url (Sessions.Hash の形)</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_-]{43}\z")]
    private static partial Regex BindShape();

    public static IServiceCollection AddAdminLogin(this IServiceCollection services, SaasConfig? saas, OidcConfig single, GoogleConfig? google)
    {
        if (saas is null)
        {
            services.AddSingleton<IMembership>(new SingleMembership(single));
            return services;
        }
        services.AddSingleton(sp => ((Shops)sp.GetRequiredService<IShopResolver>()).Admins);
        services.AddSingleton<IMembership>(sp => new SaasMembership(sp.GetRequiredService<Admins>(), google));
        if (google is null) return services;
        services.AddSingleton(google);
        services.AddAuthentication().AddOpenIdConnect(Google, o =>
        {
            Oidc.Protocol(o, google.Issuer, google.ClientId, google.ClientSecret, "openid profile", CallbackPath(Google));
            // 会場の共用の端末のため、毎回アカウントを選ばせる (auth は控えを持たない)
            o.Prompt = "select_account";
            // Google の ID トークンの iss は https の無い書き方のこともある
            if (google.Issuer == GoogleConfig.DefaultIssuer) o.TokenValidationParameters.ValidIssuers = [GoogleConfig.DefaultIssuer, "accounts.google.com"];
            // auth の Host のクッキー。兄弟の店から上書きされないよう __Host- で、要求が http でも Secure
            o.CorrelationCookie.Name = "__Host-noren_corr.";
            o.NonceCookie.Name = "__Host-noren_nonce.";
            foreach (var cookie in new[] { o.CorrelationCookie, o.NonceCookie })
            {
                cookie.Path = "/";
                cookie.SecurePolicy = CookieSecurePolicy.Always;
            }
            // 戻り先は設定から組む (Host から組まない)。コードの引き換えのときもこの値を使う
            o.Events.OnRedirectToIdentityProvider = ctx =>
            {
                ctx.ProtocolMessage.RedirectUri = saas.AuthOrigin + CallbackPath(Google);
                return Task.CompletedTask;
            };
            o.Events.OnTokenValidated = ctx =>
            {
                if (!Oidc.Signed(ctx))
                {
                    ctx.Fail("署名の無い ID トークンは受けません");
                    return Task.CompletedTask;
                }
                var payload = JsonNode.Parse(Base64UrlEncoder.Decode(ctx.SecurityToken.RawPayload));
                var sub = Str(payload, "sub") ?? "";
                var items = ctx.Properties?.Items;
                if (sub == "" || items is null || !items.TryGetValue("shop", out var shopId) || !items.TryGetValue("bind", out var bind) || shopId is null || bind is null)
                {
                    ctx.Fail("sub か state の店がありません");
                    return Task.CompletedTask;
                }
                var sp = ctx.HttpContext.RequestServices;
                // 券を送る先は state の店の、control の slug から組んだ正式な origin だけ (to や Host からは組まない)
                if (sp.GetRequiredService<IShopResolver>() is not Shops shops || shops.OriginOf(shopId) is not { } origin)
                {
                    ctx.Fail("店が見つかりません");
                    return Task.CompletedTask;
                }
                var admins = sp.GetRequiredService<Admins>();
                var userId = admins.SignedIn(Google, sub, Str(payload, "name") ?? "");
                var ticket = admins.IssueTicket(shopId, bind, userId);
                var to = Oidc.SafeReturn(items.TryGetValue("to", out var t) ? t : null);
                ctx.HttpContext.Response.Redirect($"{origin}/login/complete?t={ticket}&to={Uri.EscapeDataString(to)}");
                // ここで止める。auth には控えを作らない
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
            o.Events.OnRemoteFailure = async ctx =>
            {
                ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Admins>>().LogWarning("店の管理者のログインを断りました: {Reason}", ctx.Failure?.Message ?? "不明な理由");
                ctx.HandleResponse();
                await Text(ctx.HttpContext, 403, "ログインできませんでした。店のログインの画面からやり直してください");
            };
        });
        return services;
    }

    static string? Str(JsonNode? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    static Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    /// <summary>
    /// auth の Host の要求を、店の入口 (UseShop) より前の別の枝で扱う。/start と IdP の戻りのほかは 404。
    /// 店の Host の /oidc/* は 404 (IdP の戻りは auth でだけ受ける)
    /// </summary>
    public static void UseAuthHost(this WebApplication app, SaasConfig saas)
    {
        // /api/health は Host に依らず入口 (UseShop) が答える
        app.MapWhen(http => string.Equals(http.Request.Host.Value, saas.AuthHost, StringComparison.OrdinalIgnoreCase)
            && !http.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase), auth =>
        {
            // IdP の戻り (/oidc/google) はハンドラが受ける
            auth.UseAuthentication();
            auth.Run(async http =>
            {
                if (!http.Request.Path.Equals("/start", StringComparison.OrdinalIgnoreCase) || !HttpMethods.IsGet(http.Request.Method)
                    || http.RequestServices.GetService<GoogleConfig>() is null)
                {
                    await Text(http, 404, "Not Found");
                    return;
                }
                var q = http.Request.Query;
                var shopId = q["shop"].ToString();
                var bind = q["bind"].ToString();
                if (!BindShape().IsMatch(bind) || ((Shops)http.RequestServices.GetRequiredService<IShopResolver>()).OriginOf(shopId) is null)
                {
                    await Text(http, 400, "ログインを始められません。店のログインの画面からやり直してください");
                    return;
                }
                var props = new AuthenticationProperties();
                props.Items["shop"] = shopId;
                props.Items["bind"] = bind;
                props.Items["to"] = Oidc.SafeReturn(q["to"].FirstOrDefault());
                await http.ChallengeAsync(Google, props);
            });
        });
        app.Use((http, next) =>
            http.Request.Path.StartsWithSegments(CallbackRoot, StringComparison.OrdinalIgnoreCase) ? Text(http, 404, "Not Found") : next(http));
    }

    /// <summary>店の Host の口: ログインを始める (POST /login/start) と、引換券を受ける (GET /login/complete)</summary>
    public static void MapAdminLogin(this WebApplication app, SaasConfig saas)
    {
        app.MapPost("/login/start", async (HttpContext http, ShopContext shop, IMembership membership) =>
        {
            if (!membership.Enabled) return Results.NotFound();
            var form = await http.Request.ReadFormAsync();
            var value = Rand.Token();
            http.SetCookie(HandoffCookie, value, HandoffTtl);
            var to = Oidc.SafeReturn(form["to"].FirstOrDefault());
            // POST のあとの移動は 303 (GET で auth へ)
            http.Response.Headers.Location = $"{saas.AuthOrigin}/start?shop={shop.Id}&bind={Sessions.Hash(value)}&to={Uri.EscapeDataString(to)}";
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        }).DisableAntiforgery();

        app.MapGet("/login/complete", (HttpContext http, ShopContext shop, Admins admins) =>
        {
            var bind = http.ReadCookie(HandoffCookie);
            http.DeleteCookie(HandoffCookie);
            http.Response.Headers.CacheControl = "no-store";
            if (admins.Redeem(http.Request.Query["t"].FirstOrDefault(), shop.Id, bind) is not { } userId)
                return Results.Text("ログインをやり直してください", "text/plain; charset=utf-8", statusCode: 403);
            if (admins.CreateSession(shop.Id, userId) is not { } token)
                return Results.Text("この店のメンバーではありません", "text/plain; charset=utf-8", statusCode: 403);
            // 前の控えが残っていれば消す (同じ端末で人を替えてログインし直したとき。メンバーでない人のログインでは消さない)
            admins.Destroy(http.ReadCookie(Sessions.Cookie));
            http.SetCookie(Sessions.Cookie, token, Sessions.Ttl);
            var to = Oidc.SafeReturn(http.Request.Query["to"].FirstOrDefault());
            if (to == "/") to = admins.Find(token, shop.Id)?.Role == "admin" ? "/admin" : "/staff";
            return Results.Redirect(to);
        });
    }
}
