using Noren.Services;

namespace Noren.Data;

/// <summary>
/// 今のリクエストの店。商品・注文・設定・ログインの控え・ファイルは、みなこの店の DB とフォルダから読む (docs/saas.md の 1)。
/// DI ではリクエストごと (scoped) にだけ入れ、<see cref="Db"/> そのものは DI に入れない。
/// こうしておくと、店のデータのクラスは DI の上で「今の店」の DB しか受け取れない。
/// </summary>
public sealed class ShopContext(string id, Db db, string productsDir)
{
    /// <summary>セルフホスト (single) の店の id。</summary>
    public const string DefaultId = "default";

    public string Id { get; } = id;
    public Db Db { get; } = db;
    /// <summary>商品のファイルと画像の置き場 (PRODUCTS_DIR)。</summary>
    public string ProductsDir { get; } = productsDir;
}

/// <summary>リクエストの店を決める。入口の 1 か所だけがこれを使う (docs/saas.md の 1「店をまたいで見えないことの守り方」)。</summary>
public interface IShopResolver
{
    /// <summary>今のリクエストの店。決まらないときは例外 (店の DB に触らせない)。</summary>
    ShopContext Current();
}

/// <summary>セルフホスト (single)。いつも同じ 1 つの店 (DB_PATH と PRODUCTS_DIR)。</summary>
public sealed class SingleShop(Db db, string productsDir) : IShopResolver
{
    readonly ShopContext shop = new(ShopContext.DefaultId, db, productsDir);

    public ShopContext Current() => shop;

    /// <summary>環境変数 DB_PATH・PRODUCTS_DIR の店。</summary>
    public static SingleShop FromEnvironment() => new(Db.FromEnvironment(), Products.DirFromEnvironment());
}

public static class ShopServices
{
    /// <summary>
    /// 店のデータと、それを使うサービスを DI に入れる。店のデータを使うものは全部 scoped (リクエストごと) で、
    /// 今の店 (<see cref="IShopResolver.Current"/>) から作る。店に依らないもの (Stripe の API・メールの送り手・通知) は singleton。
    /// </summary>
    public static IServiceCollection AddNorenShop(this IServiceCollection services, IShopResolver resolver)
    {
        services.AddSingleton(resolver);
        services.AddScoped(sp => sp.GetRequiredService<IShopResolver>().Current());
        services.AddScoped(sp => new Products(sp.GetRequiredService<ShopContext>().Db, sp.GetRequiredService<ShopContext>().ProductsDir));
        services.AddScoped(sp => new Settings(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped(sp => new Orders(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped(sp => new Sessions(sp.GetRequiredService<ShopContext>().Db));
        services.AddScoped<Downloads>();
        services.AddScoped<Deliverer>();
        services.AddScoped<Checkout>();
        services.AddScoped<Webhook>();
        services.AddHttpClient();
        services.AddSingleton<Notifier>();
        services.AddSingleton<StripeApi>();
        // 差出人に店の問い合わせ先を使うので、店ごと
        services.AddScoped<IMailSender, SmtpSender>();
        return services;
    }
}
