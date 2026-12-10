using Microsoft.Data.Sqlite;
using Noren.Data;

namespace Noren.Tests;

/// <summary>Sql の小さな道具 (反射の要らない引数の渡し方)</summary>
public class SqlTests
{
    [Test]
    public async Task 包んだ引数をExecuteに渡しても包み直さない()
    {
        using var c = new SqliteConnection("Data Source=:memory:");
        c.Open();
        c.Execute("CREATE TABLE t (a INTEGER, b TEXT)");
        // 型引数の版が選ばれても、SqlArgs の Value と Props を引数にしない
        await Assert.That(c.Execute("INSERT INTO t VALUES (@a, @b)", Sql.Args(new { a = 1, b = "x" }))).IsEqualTo(1);
        await Assert.That(c.Execute("INSERT INTO t VALUES (@a, @b)", new { a = 2, b = "y" })).IsEqualTo(1);
        await Assert.That(c.ExecuteScalar<long>("SELECT sum(a) FROM t")).IsEqualTo(3);
        await Assert.That(Sql.Args(Sql.Args(new { a = 1 })).Props.Select(p => p.Name)).IsEquivalentTo(["a"]);
    }
}
