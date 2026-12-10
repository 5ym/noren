using Noren.Services;

namespace Noren.Tests;

/// <summary>
/// Webhook の署名の確かめ方 (StripeSignature)。Stripe.net 53.2.1 の EventUtility.ValidateSignature と同じに通す・断ることを確かめる
/// (Webhook を通した確かめは WebhookTests の「署名が無い_合わないものは400」など)
/// </summary>
public class StripeSignatureTests
{
    const string Secret = "whsec_test_secret";
    const string Payload = """{"id":"evt_1","object":"event"}""";
    const long T = 1_700_000_000;

    static string? Verify(string header, string secret = Secret, long now = T, string payload = Payload) =>
        StripeSignature.Verify(payload, header, secret, 300, now);

    [Test]
    public async Task 正しい署名は通る_前後300秒まで()
    {
        var header = StripeHeader.Sign(Payload, Secret, T);
        await Assert.That(Verify(header)).IsNull();
        await Assert.That(Verify(header, now: T + 300)).IsNull();
        await Assert.That(Verify(header, now: T - 300)).IsNull();
        // 前にも後ろにも 301 秒ずれたら断る (先の時刻の署名も断る)
        await Assert.That(Verify(header, now: T + 301)).IsNotNull();
        await Assert.That(Verify(header, now: T - 301)).IsNotNull();
        // 極端な t は桁あふれせずに断る
        await Assert.That(Verify(StripeHeader.Sign(Payload, Secret, long.MinValue))).IsNotNull();
        await Assert.That(Verify(StripeHeader.Sign(Payload, Secret, long.MaxValue))).IsNotNull();
    }

    [Test]
    public async Task 項目の前後の空白と知らない項目は無視する()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T);
        await Assert.That(Verify($" t={T}, v0=abc , v1={v1} ")).IsNull();
    }

    [Test]
    public async Task v1が無い_v0だけ_tが無いものは断る()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T);
        await Assert.That(Verify($"t={T}")).IsNotNull();
        await Assert.That(Verify($"t={T},v0={v1}")).IsNotNull();
        await Assert.That(Verify($"v1={v1}")).IsNotNull();
        await Assert.That(Verify($"t=abc,v1={v1}")).IsNotNull();
    }

    [Test]
    public async Task 形の違うヘッダと空の秘密は断る()
    {
        var header = StripeHeader.Sign(Payload, Secret, T);
        await Assert.That(Verify("garbage")).IsNotNull();
        await Assert.That(Verify(header + ",x")).IsNotNull();
        await Assert.That(Verify(header, secret: "")).IsNotNull();
        await Assert.That(Verify(header, secret: " \t")).IsNotNull();
    }

    [Test]
    public async Task 大文字の16進は合わない()
    {
        var v1 = StripeHeader.V1(Payload, Secret, T).ToUpperInvariant();
        await Assert.That(Verify($"t={T},v1={v1}")).IsNotNull();
    }

    [Test]
    public async Task 正しくないUTF16の本文は断る()
    {
        const string broken = "{\"x\":\"\ud800\"}";
        await Assert.That(Verify(StripeHeader.Sign(broken, Secret, T), payload: broken)).IsNotNull();
    }
}
