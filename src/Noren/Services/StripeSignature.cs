using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Noren.Services;

/// <summary>
/// Stripe の Webhook の署名 (Stripe-Signature: t=&lt;秒&gt;,v1=&lt;HMAC-SHA256 の 16 進&gt;,…) を確かめる。
/// 前は公式の Stripe.net の EventUtility.ValidateSignature に任せていたが、Stripe.net は Native AOT に対応しない
/// (Newtonsoft.Json に依る。stripe/stripe-dotnet#2967) ので、同じ確かめ方をここに写した
/// (https://docs.stripe.com/webhooks/signature の「Verify manually」、Stripe.net 53.2.1 の EventUtility と同じ):
///
///   1. ヘッダを , で分け、各項目を最初の = で名前と値に分ける (= の無い項目があれば断る)
///   2. 秘密が空なら断る
///   3. 「t の値 . 本文」を秘密で HMAC-SHA256 にし、小文字の 16 進にする。v1 のどれかと時間が一定の比較で同じなら通る (v0 などは見ない)
///   4. t と今の差 (前後どちらも) が許容幅より大きければ断る
///
/// 本文と秘密は UTF-8 にする。正しくない UTF-16 (片方だけのサロゲート) を含めば断る (Stripe.net と同じ)
/// </summary>
public static class StripeSignature
{
    static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static readonly char[] Whitespace = [' ', '\t', '\r', '\n', '\f', '\v'];

    /// <summary>通れば null。通らなければ理由 (ログに出す。秘密や署名そのものは入れない)</summary>
    public static string? Verify(string payload, string header, string secret, long toleranceSeconds, long utcNow)
    {
        var timestamps = new List<string>();
        var signatures = new List<string>();
        foreach (var item in header.Trim().Split(','))
        {
            var parts = item.Trim().Split('=', 2);
            if (parts.Length != 2) return "The signature header format is unexpected.";
            if (parts[0] == "t") timestamps.Add(parts[1]);
            else if (parts[0] == "v1") signatures.Add(parts[1]);
        }
        if (string.IsNullOrEmpty(secret) || secret.Trim(Whitespace).Length == 0)
            return "No webhook secret value was provided.";
        // Stripe.net と同じく、t が何度あっても最初のものを使う
        var t = timestamps.FirstOrDefault();
        if (t is null || !long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signedAt))
            return "The signature header has no valid timestamp.";
        byte[] expected;
        try
        {
            expected = Encoding.ASCII.GetBytes(Convert.ToHexStringLower(HMACSHA256.HashData(Strict.GetBytes(secret), Strict.GetBytes($"{t}.{payload}"))));
        }
        catch (EncoderFallbackException)
        {
            return "The signature cannot be safely calculated.";
        }
        var found = false;
        foreach (var signature in signatures)
            found |= CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(signature), expected);
        if (!found) return "The expected signature was not found in the Stripe-Signature header.";
        // 引き算で桁があふれないよう、t を許す幅 [now - tolerance, now + tolerance] と比べる
        if (signedAt < utcNow - toleranceSeconds || signedAt > utcNow + toleranceSeconds)
            return "The current timestamp is outside of the allowed tolerance.";
        return null;
    }
}
