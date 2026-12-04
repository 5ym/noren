using System.Security.Cryptography;

namespace Noren.Data;

public static class Rand
{
    /// <summary>推測できない文字列 (base64url)。state・セッション ID・注文ページの鍵に使う。</summary>
    public static string Token(int bytes = 32) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>受け取り・入場の番号に使う文字。読み違えやすい 0 O 1 I l を除く (OrderCode.Pattern と同じ)</summary>
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    /// <summary>QR に入れる番号。12 文字で約 70 ビット。偏りが出ないよう、余りの出る値は捨てて引き直す</summary>
    public static string Code(int length = 12)
    {
        var chars = new char[length];
        var n = 0;
        var limit = 256 - 256 % Alphabet.Length;
        while (n < length)
        {
            foreach (var b in RandomNumberGenerator.GetBytes(length * 2))
            {
                if (b < limit && n < length) chars[n++] = Alphabet[b % Alphabet.Length];
            }
        }
        return new string(chars);
    }
}
