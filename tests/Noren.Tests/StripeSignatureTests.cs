using Noren.Services;

namespace Noren.Tests;

/// <summary>
/// Webhook の署名の確かめ方 (StripeSignature)。Stripe.net 53.2.1 の EventUtility.ValidateSignature と同じに通す・断ることを確かめる
/// (Webhook を通した確かめは WebhookTests の「署名が無い_合わないものは400」など)
/// </summary>
[TestClass]
public class StripeSignatureTests
{
    const string Secret = "whsec_test_secret";
    const string Payload = """{"id":"evt_1","object":"event"}""";
    const long T = 1_700_000_000;

    static string? Verify(string header, string secret = Secret, long now = T, string payload = Payload) =>
        StripeSignature.Verify(payload, header, secret, 300, now);

    [TestMethod]
    public void 正しい署名は通る_前後300秒まで()
    {
        var header = StripeHeader.Sign(Payload, Secret, T);
        Assert.IsNull(Verify(header));
        Assert.IsNull(Verify(header, now: T + 300));
        Assert.IsNull(Verify(header, now: T - 300));
        // 前にも後ろにも 301 秒ずれたら断る (先の時刻の署名も断る)
        Assert.IsNotNull(Verify(header, now: T + 301));
        Assert.IsNotNull(Verify(header, now: T - 301));
        // 極端な t は桁あふれせずに断る
        Assert.IsNotNull(Verify(StripeHeader.Sign(Payload, Secret, long.MinValue)));
        Assert.IsNotNull(Verify(StripeHeader.Sign(Payload, Secret, long.MaxValue)));
    }

    [TestMethod]
    public void 項目の前後の空白と知らない項目は無視する()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T);
        Assert.IsNull(Verify($" t={T}, v0=abc , v1={v1} "));
    }

    [TestMethod]
    public void v1が無い_v0だけ_tが無いものは断る()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T);
        Assert.IsNotNull(Verify($"t={T}"));
        Assert.IsNotNull(Verify($"t={T},v0={v1}"));
        Assert.IsNotNull(Verify($"v1={v1}"));
        Assert.IsNotNull(Verify($"t=abc,v1={v1}"));
    }

    [TestMethod]
    public void 形の違うヘッダと空の秘密は断る()
    {
        var header = StripeHeader.Sign(Payload, Secret, T);
        Assert.IsNotNull(Verify("garbage"));
        Assert.IsNotNull(Verify(header + ",x"));
        Assert.IsNotNull(Verify(header, secret: ""));
        Assert.IsNotNull(Verify(header, secret: " \t"));
    }

    [TestMethod]
    public void 大文字の16進は合わない()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T).ToUpperInvariant();
        Assert.IsNotNull(Verify($"t={T},v1={v1}"));
    }

    [TestMethod]
    public void 正しくないUTF16の本文は断る()
    {
        const string broken = "{\"x\":\"\ud800\"}";
        Assert.IsNotNull(Verify(StripeHeader.Sign(broken, Secret, T), payload: broken));
    }
}
