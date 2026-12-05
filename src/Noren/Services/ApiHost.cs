using Microsoft.AspNetCore.Http.Features;
using Noren.Data;
using Noren.Endpoints;

namespace Noren.Services;

/// <summary>
/// saas の Stripe の Webhook の送り先 (api.&lt;SAAS_BASE_DOMAIN&gt; の POST /stripe/webhook。docs/saas.md の「PR 13」)。
/// 店の入口 (UseShop) より前の別の枝。イベントは thin で、署名の通った context (連結アカウント) から control の行で店を引き、
/// その店だけを開いて扱う。ほかの口は 404
/// </summary>
public static class ApiHost
{
    static Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        return http.Response.WriteAsync(body);
    }

    public static void UseApiHost(this WebApplication app, SaasConfig saas)
    {
        // /api/health は Host に依らず入口 (UseShop) が答える
        app.MapWhen(http => string.Equals(http.Request.Host.Value, saas.ApiHost, StringComparison.OrdinalIgnoreCase)
            && !http.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase), branch => branch.Run(Handle));
    }

    static async Task Handle(HttpContext http)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsPost(http.Request.Method) || !http.Request.Path.Equals("/stripe/webhook", StringComparison.Ordinal))
        {
            await Text(http, 404, "Not Found");
            return;
        }
        // 本文の上限は店の Host の Webhook と同じ (1 MB)
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = PublicEndpoints.WebhookMaxBytes;
        if (http.Request.ContentLength > PublicEndpoints.WebhookMaxBytes)
        {
            await Text(http, 413, "本文が大きすぎます");
            return;
        }
        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync();
        var log = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ApiHost));
        var (status, text, ev) = Webhook.ReadThin(body, http.Request.Headers["Stripe-Signature"].FirstOrDefault(), log);
        if (ev is null)
        {
            await Text(http, status, text);
            return;
        }
        var shops = (Shops)http.RequestServices.GetRequiredService<IShopResolver>();
        // 店は署名の通った context の、control の行からだけ引く (知らないアカウントは捨てる)
        if (shops.ShopOfStripeAccount(ev.Context) is not { } shopId)
        {
            log.LogInformation("知らない連結アカウントのイベント: {Account} {Type}", ev.Context, ev.Type);
            await Text(http, 200, "unknown account");
            return;
        }
        var shop = shops.ForBackground(shopId, "stripe webhook");
        // 店のサービス (scoped) はこの要求の HttpContext.Items の店から作られる
        shop.Attach(http);
        var (s, b) = await http.RequestServices.GetRequiredService<Webhook>().HandleThin(ev, shop.Origin!);
        await Text(http, s, b);
    }
}
