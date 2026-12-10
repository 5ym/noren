using System.Text.Json.Nodes;
using System.Net;
using Microsoft.AspNetCore.StaticAssets;
using Noren.Services;

namespace Noren.Data;

/// <summary>
/// 今のリクエストの店。商品・注文・設定・ログインの控え・ファイルは、みなこの店の DB とフォルダから読む (docs/saas.md の 1)。
/// DI ではリクエストごと (scoped) にだけ入れ、<see cref="Db"/> そのものは DI に入れない。
/// こうしておくと、店のデータのクラスは DI の上で「今の店」の DB しか受け取れない。
/// </summary>
public sealed class ShopContext(string id, Db db, string productsDir, string? origin = null, string? slug = null, bool paused = false)
{
    /// <summary>セルフホスト (single) の店の id。</summary>
    public const string DefaultId = "default";

    /// <summary>入口 (<see cref="ShopServices.UseShop"/>) が店を置く HttpContext.Items のキー</summary>
    const string ItemKey = "noren.shop";

    public string Id { get; } = id;
    public Db Db { get; } = db;
    /// <summary>商品のファイルと画像の置き場 (PRODUCTS_DIR)。</summary>
    public string ProductsDir { get; } = productsDir;
    /// <summary>店の正式な origin (saas)。single は null で、今の PUBLIC_URL の道を使う (<see cref="Site.Origin(HttpRequest)"/>)</summary>
    public string? Origin { get; } = origin;
    /// <summary>店の今の正式な slug (saas)。single は null</summary>
    public string? Slug { get; } = slug;
    /// <summary>プラットフォームの管理者が止めた店 (saas。docs/saas.md の「PR 17a」)。入口の次の門番 (<see cref="ShopServices.UsePauseGate"/>) が見る</summary>
    public bool Paused { get; } = paused;

    /// <summary>入口が決めた、このリクエストの店。決まっていなければ null</summary>
    public static ShopContext? Of(HttpContext? http) => http?.Items[ItemKey] as ShopContext;

    internal void Attach(HttpContext http) => http.Items[ItemKey] = this;
}

/// <summary>Host から引いた結果。Shop も RedirectTo も無ければ、店にならない Host (404)</summary>
public readonly record struct ShopLookup(ShopContext? Shop, string? RedirectTo);

/// <summary>リクエストの店を決める。入口の 1 か所だけがこれを使う (docs/saas.md の 1「店をまたいで見えないことの守り方」)。</summary>
public interface IShopResolver
{
    /// <summary>リクエストの Host から店を引く。入口 (<see cref="ShopServices.UseShop"/>) だけが呼ぶ</summary>
    ShopLookup Find(HttpRequest request);

    /// <summary>
    /// Host 以外で店を開く唯一の道 (docs/saas.md の「PR 8」)。shopId は control の信頼できる行から引いたものだけを渡し、
    /// リクエストの値から作らない。知らない店は例外。呼んでよい型はテスト (ShopContextTests) の一覧で縛る
    /// </summary>
    ShopContext ForBackground(string shopId, string reason);
}

/// <summary>セルフホスト (single)。いつも同じ 1 つの店 (DB_PATH と PRODUCTS_DIR)。</summary>
public sealed class SingleShop(Db db, string productsDir) : IShopResolver
{
    readonly ShopContext shop = new(ShopContext.DefaultId, db, productsDir);

    public ShopContext Current => shop;

    public ShopLookup Find(HttpRequest request) => new(shop, null);

    public ShopContext ForBackground(string shopId, string reason) =>
        shopId == ShopContext.DefaultId ? shop : throw new ShopException($"店が見つかりません: {shopId}");

    /// <summary>環境変数 DB_PATH・PRODUCTS_DIR の店。</summary>
    public static SingleShop FromEnvironment() => new(Db.FromEnvironment(), Products.DirFromEnvironment());
}

public static class ShopServices
{
    /// <summary>
    /// 店のデータと、それを使うサービスを DI に入れる。店のデータを使うものは全部 scoped (リクエストごと) で、
    /// 入口が決めた今の店 (<see cref="ShopContext.Of"/>) から作る。店に依らないもの (Stripe の API・メールの送り手・通知) は singleton。
    /// </summary>
    public static IServiceCollection AddNorenShop(this IServiceCollection services, IShopResolver resolver) =>
        services.AddNorenShop(_ => resolver);

    public static IServiceCollection AddNorenShop(this IServiceCollection services, Func<IServiceProvider, IShopResolver> resolver)
    {
        services.AddSingleton(resolver);
        services.AddHttpContextAccessor();
        services.AddScoped(sp => ShopContext.Of(sp.GetRequiredService<IHttpContextAccessor>().HttpContext)
            ?? throw new InvalidOperationException("このリクエストの店が決まっていません (入口の UseShop を通っていない)"));
        services.AddSingleton(sp => sp.GetRequiredService<IShopResolver>() is Shops shops
            ? new ShopLimits(shops.Config.FreeBuyersPerMonth, shops.Config.StorageBytes)
            : new ShopLimits(null, null));
        services.AddScoped(sp => new Products(sp.GetRequiredService<ShopContext>().Db, sp.GetRequiredService<ShopContext>().ProductsDir)
        {
            MaxBytes = sp.GetRequiredService<ShopLimits>().StorageBytes,
        });
        services.AddScoped(sp => new Settings(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped(sp => new Orders(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped(sp => new Sessions(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped<Downloads>();
        services.AddScoped<Deliverer>();
        services.AddScoped<Checkout>();
        services.AddScoped<Webhook>();
        services.AddHttpClient();
        services.AddSingleton<Notifier>();
        // saas は呼び出しに店の連結アカウントが要る (docs/saas.md の「PR 13」)
        services.AddSingleton(sp => new StripeApi(sp.GetRequiredService<IHttpClientFactory>(), connected: sp.GetRequiredService<IShopResolver>() is Shops));
        // saas の連結アカウントを作る道 (docs/saas.md の「PR 14」)。single は null (画面は 404)
        services.AddSingleton(sp => new StripePlatform(sp.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton(sp => sp.GetRequiredService<IShopResolver>() is Shops shops
            ? new ConnectOnboarding(shops, sp.GetRequiredService<StripePlatform>(), sp.GetRequiredService<ILogger<ConnectOnboarding>>())
            : null!);
        services.AddScoped(sp =>
        {
            var root = sp.GetRequiredService<StripeApi>();
            if (sp.GetRequiredService<IShopResolver>() is not Shops shops) return new ShopStripe(root, saas: false, feeBp: 0);
            var account = StripeApi.Configured ? shops.StripeAccountOf(sp.GetRequiredService<ShopContext>().Id) : null;
            return new ShopStripe(account is null ? null : root.For(account), saas: true, shops.FeeBp);
        });
        // 差出人に店の問い合わせ先を使うので、店ごと
        services.AddScoped<IMailSender, SmtpSender>();
        return services;
    }

    /// <summary>
    /// 入口。Host から店を決め、HttpContext.Items に置く。認証より前に置く。
    /// /api/health だけは店を決めずにここで答える。正式でない Host は 301、店にならない Host は 404 (店を使う /not-found の画面は出さない)
    /// </summary>
    public static void UseShop(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        // 生きているかの確認は Host に依らずここで答える (後ろの門番は店を使うので通さない)
        if (http.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase))
        {
            http.Response.Headers.CacheControl = "no-store";
            await http.Response.WriteAsJsonAsync(new JsonObject { ["status"] = "ok" }, NorenJson.Default.JsonObject);
            return;
        }
        var found = http.RequestServices.GetRequiredService<IShopResolver>().Find(http.Request);
        if (found.RedirectTo is { } to)
        {
            // 店が古い slug に戻すことがあるので、ブラウザに 301 を覚えさせない (覚えた 301 と今の 301 が輪になる)
            http.Response.Headers.CacheControl = "no-store";
            http.Response.StatusCode = StatusCodes.Status301MovedPermanently;
            http.Response.Headers.Location = to;
            return;
        }
        if (found.Shop is not { } shop)
        {
            http.Response.StatusCode = StatusCodes.Status404NotFound;
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync("Not Found");
            return;
        }
        shop.Attach(http);
        await next(http);
    });

    /// <summary>止めた店でも通す下 (docs/saas.md の「PR 17a」)。管理・スタッフ・ログイン・もうある注文・特商法の表記・QR の読み取り</summary>
    static readonly string[] OpenWhilePaused =
        ["/admin", "/staff", "/login", "/logout", "/invite", "/orders", "/dl", "/thanks", "/tokushoho", Zxing.RequestPath];

    /// <summary>
    /// 止めた店 (saas) は、新しい注文を受けず、公開の画面を出さない。もうある注文と管理は今のとおり。
    /// 入口 (<see cref="UseShop"/>) の次の 1 か所で、通す下と静的なファイル (MapStaticAssets の口) のほかを 503 にする
    /// </summary>
    public static void UsePauseGate(this IApplicationBuilder app) => app.Use(async (http, next) =>
    {
        if (ShopContext.Of(http) is not { Paused: true } shop
            || OpenWhilePaused.Any(p => http.Request.Path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase))
            || http.GetEndpoint()?.Metadata.GetMetadata<StaticAssetDescriptor>() is not null)
        {
            await next(http);
            return;
        }
        http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        http.Response.Headers.CacheControl = "no-store";
        http.Response.ContentType = "text/html; charset=utf-8";
        var report = ReportIntake.Url(http.RequestServices, shop.Slug) is { } url
            ? $"<p><a href=\"{WebUtility.HtmlEncode(url)}\">この店について運営に知らせる・問い合わせる</a></p>"
            : "";
        await http.Response.WriteAsync($$"""
            <!DOCTYPE html>
            <html lang="ja">
            <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="robots" content="noindex"><title>この店は今、止まっています</title></head>
            <body style="font-family: system-ui, sans-serif; max-width: 40rem; margin: 2rem auto; padding: 0 1rem">
            <h1>この店は今、止まっています</h1>
            <p>ご注文済みの方は、メールの注文ページのリンクから注文を開けます。</p>
            {{report}}
            </body>
            </html>
            """);
    });
}
