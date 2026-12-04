using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

[NotInParallel("env")]
public class SettingsTests
{
    [Test]
    public async Task 何も設定していなければ見本の値_個人の情報は入っていない()
    {
        using var f = new Fixture();
        var s = f.Settings.Shop();
        await Assert.That(s.Name).IsEqualTo(ShopDefaults.Value.Name);
        await Assert.That(s.AboutHtml).IsEqualTo(ShopDefaults.Value.AboutHtml);
        await Assert.That(s.Email).IsEqualTo("");
        await Assert.That(s.Owner).IsEqualTo("");
        await Assert.That(s.Links.Count).IsEqualTo(0);
        await Assert.That(s.Tokushoho["returns"]).IsEqualTo(ShopDefaults.Value.Tokushoho["returns"]);
    }

    [Test]
    public async Task リンクは1行にラベルとURL_httpだけ()
    {
        var links = Settings.ParseLinks("サイト https://example.com\n\n X  https://x.example/a ");
        await Assert.That(Join.Of(links)).IsEqualTo(Join.Of(new ShopLink[]
        {
            new("サイト", "https://example.com"),
            new("X", "https://x.example/a"),
        }));
        await Assert.That(() => Settings.ParseLinks("悪い javascript:alert(1)")).Throws<SettingsException>();
        await Assert.That(() => Settings.ParseLinks("ラベルだけ")).Throws<SettingsException>();
    }

    static Func<string, string?> Form(Dictionary<string, string> fields) => k => fields.GetValueOrDefault(k);

    [Test]
    public async Task 保存すると読める_お店についてのHTMLはsanitizeする()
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
        await Assert.That(s.Name).IsEqualTo("見本の店");
        await Assert.That(s.Email).IsEqualTo("info@example.test");
        await Assert.That(s.Owner).IsEqualTo("見本 太郎");
        await Assert.That(Join.Of(s.Links)).IsEqualTo(Join.Of(new ShopLink[] { new("サイト", "https://example.com") }));
        await Assert.That(s.AboutHtml).IsEqualTo("<p>本文</p>");
        await Assert.That(s.Tokushoho["seller"]).IsEqualTo("見本の店");
        // 空にした行は空のまま (画面では出さない)
        await Assert.That(s.Tokushoho["phone"]).IsEqualTo("");

        var before = Environment.GetEnvironmentVariable("SHOP_MAIL_TO");
        try
        {
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", "");
            await Assert.That(f.Settings.ShopMailTo()).IsEqualTo("info@example.test");
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", "shop@example.test");
            await Assert.That(f.Settings.ShopMailTo()).IsEqualTo("shop@example.test");
        }
        finally
        {
            Environment.SetEnvironmentVariable("SHOP_MAIL_TO", before);
        }

        await Assert.That(() => f.Settings.Save(Form(new() { ["name"] = "" })))
            .Throws<SettingsException>().WithMessageContaining("店の名前");
        await Assert.That(() => f.Settings.Save(Form(new() { ["name"] = "x", ["email"] = "nope" })))
            .Throws<SettingsException>().WithMessageContaining("メールアドレス");
        // 失敗したときは何も変わらない
        await Assert.That(f.Settings.Shop().Name).IsEqualTo("見本の店");
    }

    [Test]
    public async Task 壊れたリンクのJSONは空として読む()
    {
        using var f = new Fixture();
        using (var c = f.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO setting (key, value) VALUES ('links', '{broken')";
            cmd.ExecuteNonQuery();
        }
        await Assert.That(f.Settings.Shop().Links.Count).IsEqualTo(0);
    }

    [Test]
    public async Task SvelteKitのアプリが書いたリンクのJSONを読める()
    {
        using var f = new Fixture();
        using (var c = f.Db.Open())
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = """INSERT INTO setting (key, value) VALUES ('links', '[{"label":"サイト","href":"https://example.com"}]')""";
            cmd.ExecuteNonQuery();
        }
        await Assert.That(Join.Of(f.Settings.Shop().Links)).IsEqualTo(Join.Of(new ShopLink[] { new("サイト", "https://example.com") }));
    }
}
