using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>特商法の表記の必須の欄と、公開しない所在地と電話番号 (docs/saas.md の「PR 17b」)</summary>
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

    [Test]
    public async Task 見本のままと空と問い合わせ先の無いのは欠け_支払方法などの見本は埋まっている()
    {
        var sample = ShopDefaults.Value;
        await Assert.That(string.Join("・", sample.MissingForSale())).IsEqualTo("問い合わせ先・販売業者・運営責任者・所在地・電話番号");
        var filled = sample with { Email = "shop@example.test" };
        filled = With(With(With(With(filled, "seller", "売り手"), "manager", "責任者"), "address", "東京都 1-2-3"), "phone", "03-0000-0000");
        await Assert.That(filled.MissingForSale()).IsEmpty();
        await Assert.That(With(filled, "returns", "  ").MissingForSale()).Contains("返品・キャンセル");
        await Assert.That(With(filled, "phone", ShopDefaults.DisclosureSample).MissingForSale()).Contains("電話番号");
        // 動作環境は任意
        await Assert.That(With(filled, "environment", "").MissingForSale()).IsEmpty();
    }

    [Test]
    public async Task 公開しないは問い合わせ先が要り_保存と読み直しで残る()
    {
        using var f = new Fixture();
        Fill(f.Settings, contactPrivate: true);
        var shop = f.Settings.Shop();
        await Assert.That(shop.ContactPrivate).IsTrue();
        await Assert.That(shop.Tokushoho["address"]).IsEqualTo("本当のaddress");
        await Assert.That(shop.MissingForSale()).IsEmpty();
        // 公開しないのまま問い合わせ先を空にはできない (開示の請求の宛先が無くなる)
        await Assert.That(() => f.Settings.Save(k => k switch { "name" => "店", "tokushoho.private" => "on", _ => null })).Throws<SettingsException>();
        await Assert.That(f.Settings.Shop().Email).IsEqualTo("shop@example.test");
        Fill(f.Settings);
        await Assert.That(f.Settings.Shop().ContactPrivate).IsFalse();
    }
}
