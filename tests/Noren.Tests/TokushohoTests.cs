using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>特商法の表記の必須の欄と、公開しない所在地と電話番号 (docs/saas.md の「PR 17b」)</summary>
[TestClass]
public class TokushohoTests
{
    /// <summary>必須の欄を全部埋めて保存する (saas の店で注文を受けるテストの種)</summary>
    public static void Fill(Settings settings, bool contactPrivate = false) => settings.Save(k => k switch
    {
        "name" => "店",
        "email" => "shop@example.test",
        "tokushoho.private" => contactPrivate ? "on" : null,
        _ when k.StartsWith("tokushoho.", StringComparison.Ordinal) => $"本当の{k["tokushoho.".Length..]}",
        _ => null,
    });

    static Shop With(Shop shop, string key, string value) =>
        shop with { Tokushoho = new Dictionary<string, string>(shop.Tokushoho) { [key] = value } };

    [TestMethod]
    public void 見本のままと空と問い合わせ先の無いのは欠け_支払方法などの見本は埋まっている()
    {
        var sample = ShopDefaults.Value;
        Assert.AreEqual("問い合わせ先・販売業者・運営責任者・所在地・電話番号", string.Join("・", sample.MissingForSale()));
        var filled = sample with { Email = "shop@example.test" };
        filled = With(With(With(With(filled, "seller", "売り手"), "manager", "責任者"), "address", "東京都 1-2-3"), "phone", "03-0000-0000");
        Assert.IsEmpty(filled.MissingForSale());
        Assert.Contains("返品・キャンセル", With(filled, "returns", "  ").MissingForSale());
        Assert.Contains("電話番号", With(filled, "phone", ShopDefaults.DisclosureSample).MissingForSale());
        // 動作環境は任意
        Assert.IsEmpty(With(filled, "environment", "").MissingForSale());
    }

    [TestMethod]
    public void 公開しないは問い合わせ先が要り_保存と読み直しで残る()
    {
        using var f = new Fixture();
        Fill(f.Settings, contactPrivate: true);
        var shop = f.Settings.Shop();
        Assert.IsTrue(shop.ContactPrivate);
        Assert.AreEqual("本当のaddress", shop.Tokushoho["address"]);
        Assert.IsEmpty(shop.MissingForSale());
        // 公開しないのまま問い合わせ先を空にはできない (開示の請求の宛先が無くなる)
        Assert.Throws<SettingsException>(() => f.Settings.Save(k => k switch { "name" => "店", "tokushoho.private" => "on", _ => null }));
        Assert.AreEqual("shop@example.test", f.Settings.Shop().Email);
        Fill(f.Settings);
        Assert.IsFalse(f.Settings.Shop().ContactPrivate);
    }
}
