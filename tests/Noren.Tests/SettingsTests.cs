using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

[DoNotParallelize]
[TestClass]
public class SettingsTests
{
    [TestMethod]
    public void 何も設定していなければ見本の値_個人の情報は入っていない()
    {
        using var f = new Fixture();
        var s = f.Settings.Shop();
        Assert.AreEqual(ShopDefaults.Value.Name, s.Name);
        Assert.AreEqual(ShopDefaults.Value.AboutHtml, s.AboutHtml);
        Assert.AreEqual("", s.Email);
        Assert.AreEqual("", s.Owner);
        Assert.AreEqual(0, s.Links.Count);
        Assert.AreEqual(ShopDefaults.Value.Tokushoho["returns"], s.Tokushoho["returns"]);
    }

    [TestMethod]
    public void リンクは1行にラベルとURL_httpだけ()
    {
        var links = Settings.ParseLinks("サイト https://example.com\n\n X  https://x.example/a ");
        Assert.AreEqual(Join.Of(new ShopLink[]
        {
            new("サイト", "https://example.com"),
            new("X", "https://x.example/a"),
        }), Join.Of(links));
        Assert.Throws<SettingsException>(() => Settings.ParseLinks("悪い javascript:alert(1)"));
        Assert.Throws<SettingsException>(() => Settings.ParseLinks("ラベルだけ"));
    }

    static Func<string, string?> Form(Dictionary<string, string> fields) => k => fields.GetValueOrDefault(k);

    [TestMethod]
    public void 保存すると読める_お店についてのHTMLはsanitizeする()
    {
        using var f = new Fixture();
        f.Settings.Save(Form(new()
        {
            ["name"] = "見本の店",
            ["tagline"] = "一言",
            ["email"] = "info@example.test",
            ["owner"] = "見本 太郎",
            ["links"] = "サイト https://example.com",
            ["aboutHtml"] = "<p onclick=\"x\">本文</p><script>alert(1)</script>",
            ["tokushoho.seller"] = "見本の店",
            ["tokushoho.phone"] = "",
        }));
        var s = f.Settings.Shop();
        Assert.AreEqual("見本の店", s.Name);
        Assert.AreEqual("info@example.test", s.Email);
        Assert.AreEqual("見本 太郎", s.Owner);
        Assert.AreEqual(Join.Of(new ShopLink[] { new("サイト", "https://example.com") }), Join.Of(s.Links));
        Assert.AreEqual("<p>本文</p>", s.AboutHtml);
        Assert.AreEqual("見本の店", s.Tokushoho["seller"]);
        // 空にした行は空のまま (画面では出さない)
        Assert.AreEqual("", s.Tokushoho["phone"]);

        var before = Environment.GetEnvironmentVariable("SHOP_MAIL_TO");
        try
        {
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", "");
            Assert.AreEqual("info@example.test", f.Settings.ShopMailTo());
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", "shop@example.test");
            Assert.AreEqual("shop@example.test", f.Settings.ShopMailTo());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", before);
        }

        Assert.Contains("店の名前", Assert.Throws<SettingsException>(() => f.Settings.Save(Form(new() { ["name"] = "" }))).Message);
        Assert.Contains("メールアドレス", Assert.Throws<SettingsException>(() => f.Settings.Save(Form(new() { ["name"] = "x", ["email"] = "nope" }))).Message);
        // 失敗したときは何も変わらない
        Assert.AreEqual("見本の店", f.Settings.Shop().Name);
    }

    [TestMethod]
    public void 壊れたリンクのJSONは空として読む()
    {
        using var f = new Fixture();
        using (var c = f.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO setting (key, value) VALUES ('links', '{broken')";
            cmd.ExecuteNonQuery();
        }
        Assert.AreEqual(0, f.Settings.Shop().Links.Count);
    }

    [TestMethod]
    public void SvelteKitのアプリが書いたリンクのJSONを読める()
    {
        using var f = new Fixture();
        using (var c = f.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """INSERT INTO setting (key, value) VALUES ('links', '[{"label":"サイト","href":"https://example.com"}]')""";
            cmd.ExecuteNonQuery();
        }
        Assert.AreEqual(Join.Of(new ShopLink[] { new("サイト", "https://example.com") }), Join.Of(f.Settings.Shop().Links));
    }
}
