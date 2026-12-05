using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Tokens;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// 買う人の OIDC の設定 (docs/saas.md の「PR 7」)。BUYER_OIDC_ISSUER・CLIENT_ID・CLIENT_SECRET がそろい、
/// BUYER_LOGIN=email (メールで確かめる道) のときだけ開く。ボタンの名前は BUYER_OIDC_NAME
/// </summary>
public sealed record BuyerOidcConfig(string Issuer, string ClientId, string ClientSecret, string Name, bool Configured, bool Enabled)
{
    public static BuyerOidcConfig FromEnvironment(BuyerLoginConfig login)
    {
        var issuer = (Env.Get("BUYER_OIDC_ISSUER") ?? "").TrimEnd('/');
        var id = Env.Get("BUYER_OIDC_CLIENT_ID") ?? "";
        var secret = Env.Get("BUYER_OIDC_CLIENT_SECRET") ?? "";
        var configured = issuer != "" && id != "" && secret != "";
        return new(issuer, id, secret, Env.Get("BUYER_OIDC_NAME") ?? "外部のアカウント", configured, configured && login.Enabled);
    }
}

/// <summary>
/// 買う人の OIDC。プロトコルと署名の確かめ方は管理者と同じ (<see cref="Oidc.Protocol"/>)。
/// 通った人は issuer と sub だけで買う人を引き (IdP のアドレスもロールも読まない)、noren_buyer を付けてここで止める。
/// 管理者の控え (SessionAuthHandler) には決して渡さない
/// </summary>
public static class BuyerOidc
{
    public const string Scheme = "buyer-oidc";
    public const string CallbackPath = "/me/oidc/callback";

    public static IServiceCollection AddBuyerOidc(this IServiceCollection services, BuyerOidcConfig config)
    {
        services.AddSingleton(config);
        if (!config.Enabled) return services;
        services.AddAuthentication().AddOpenIdConnect(Scheme, o =>
        {
            Oidc.Protocol(o, config.Issuer, config.ClientId, config.ClientSecret, "openid", CallbackPath);
            o.Events.OnTokenValidated = ctx =>
            {
                if (!Oidc.Signed(ctx))
                {
                    ctx.Fail("署名の無い ID トークンは受けません");
                    return Task.CompletedTask;
                }
                var sub = JsonNode.Parse(Base64UrlEncoder.Decode(ctx.SecurityToken.RawPayload))?["sub"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
                if (sub == "")
                {
                    ctx.Fail("sub がありません");
                    return Task.CompletedTask;
                }
                var http = ctx.HttpContext;
                var shop = http.RequestServices.GetRequiredService<ShopContext>();
                var token = http.RequestServices.GetRequiredService<Buyers>().SignInOidc(config.Issuer, sub, shop.Id);
                http.Response.Cookies.Append(Buyers.Cookie, token, Sessions.CookieOptions(http.Request, Buyers.Ttl));
                http.Response.Redirect("/me");
                // ここで止める。ハンドラのサインイン (管理者の控え) へは進ませない
                ctx.HandleResponse();
                return Task.CompletedTask;
            };
            o.Events.OnRemoteFailure = async ctx =>
            {
                ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Buyers>>().LogWarning("買う人のログインを断りました: {Reason}", ctx.Failure?.Message ?? "不明な理由");
                ctx.HandleResponse();
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync("ログインできませんでした。もう一度お試しください");
            };
        });
        return services;
    }

    public static void MapBuyerOidc(this WebApplication app) =>
        app.MapGet("/me/oidc", (BuyerOidcConfig config) =>
            config.Enabled
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/me" }, [Scheme])
                : Results.NotFound());
}
