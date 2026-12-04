using Noren.Data;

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
