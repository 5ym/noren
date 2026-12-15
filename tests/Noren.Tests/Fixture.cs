using Noren.Data;

// TUnit のときと同じく、テストどうしを並べて流す (Fixture でテストごとに DB とフォルダを分けている)。環境変数を変えるものは [DoNotParallelize]
[assembly: Parallelize(Scope = ExecutionScope.MethodLevel)]

namespace Noren.Tests;

/// <summary>テストごとの一時フォルダと DB。テストどうしで商品や注文が混ざらないように、毎回作る。</summary>
public sealed class Fixture : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
    public Db Db { get; }
    public Products Products { get; }
    public Settings Settings { get; }
    public Orders Orders { get; }

    public Fixture()
    {
        Directory.CreateDirectory(Dir);
        Db = new Db(Path.Combine(Dir, "noren.db"));
        Products = new Products(Db, Path.Combine(Dir, "products"));
        Settings = new Settings(Db);
        Orders = new Orders(Db);
    }

    /// <summary>ファイルを 1 つ入れて「販売中」にしたダウンロード商品。</summary>
    public async Task<Domain.ProductView> ReadyProduct(string slug = "ready", string name = "テスト商品")
    {
        if (Products.Get(slug) is { } existing) return existing;
        Products.Create(slug, name, "500", null);
        await Products.SaveFile(slug, "data.zip", new MemoryStream("dummy zip"u8.ToArray()), default);
        return Products.Get(slug)!;
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
            // 一時フォルダなので、消せなくても困らない
        }
    }
}

public static class Join
{
    /// <summary>並びも含めて比べるために 1 つの文字列にする。</summary>
    public static string Of<T>(IEnumerable<T> items) => string.Join(",", items);
}

/// <summary>環境変数はプロセスで 1 つなので、テストの前に 1 回だけ決める (テストの中では変えない)。</summary>
[TestClass]
public static class TestEnvironment
{
    [AssemblyInitialize]
    public static void Set(TestContext _)
    {
        System.Environment.SetEnvironmentVariable("STRIPE_WEBHOOK_SECRET", "whsec_test_secret");
        // Stripe の API は偽の HttpMessageHandler で受ける (StripeApiTests)。本物には向けない
        System.Environment.SetEnvironmentVariable("STRIPE_SECRET_KEY", "sk_test_dummy");
        System.Environment.SetEnvironmentVariable("STRIPE_API_URL", "http://stripe.test");
        System.Environment.SetEnvironmentVariable("SHOP_MAIL_TO", "shop@example.test");
        System.Environment.SetEnvironmentVariable("NOTIFY_WEBHOOK_URL", null);
        System.Environment.SetEnvironmentVariable("PUBLIC_URL", null);
        System.Environment.SetEnvironmentVariable("SMTP_HOST", null);
    }
}
