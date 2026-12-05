namespace Noren.Data;

/// <summary>
/// 店ごとの上限 (saas。docs/saas.md の「PR 17c」)。single は両方 null で数えない。
/// FreeBuyers は手数料の無い注文の月 (日本時間) のアドレスの数、StorageBytes は店のファイルの合計
/// </summary>
public sealed record ShopLimits(int? FreeBuyers, long? StorageBytes)
{
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>今月 (日本時間) の始まりの UNIX ミリ秒</summary>
    public static long MonthStart(long now)
    {
        var t = DateTimeOffset.FromUnixTimeMilliseconds(now).ToOffset(Jst);
        return new DateTimeOffset(t.Year, t.Month, 1, 0, 0, 0, Jst).ToUnixTimeMilliseconds();
    }
}
