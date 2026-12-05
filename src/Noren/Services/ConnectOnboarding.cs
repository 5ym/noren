using Noren.Data;

namespace Noren.Services;

/// <summary>
/// saas の店の連結アカウントを作る・登録を続ける (docs/saas.md の「PR 14」)。「決済できるか」は noren に写さず、画面を開いたときだけ Stripe に聞く。
/// 書き込みはどれも owner を control の member で確かめる (Admins)。owner でなければ Stripe を呼ばない
/// </summary>
public sealed class ConnectOnboarding(Shops shops, StripePlatform platform, ILogger<ConnectOnboarding> log)
{
    /// <summary>フォームの replaces で「今のアカウントが無い」を表す値</summary>
    public const string None = "none";

    /// <summary>店の今のアカウント。無ければ null</summary>
    public string? Current(string shopId) => shops.StripeAccountOf(shopId);

    /// <summary>カードの決済を受け付けているか。Stripe から取れなければ null (画面に「取れませんでした」)</summary>
    public async Task<bool?> AcceptsPayments(string account)
    {
        try
        {
            return await platform.AcceptsPayments(account);
        }
        catch (Exception e) when (e is StripeException or HttpRequestException or TaskCanceledException)
        {
            log.LogWarning(e, "連結アカウントの状態を Stripe から取れませんでした");
            return null;
        }
    }

    bool IsOwner(string? session, string shopId) => shops.Admins.Find(session, shopId)?.Owner == true;

    /// <summary>
    /// アカウントを作り (今のがあれば替える)、登録のリンクを返す。replaces は画面を出したときの今のアカウント (無ければ <see cref="None"/>) で、
    /// 今のと違えば何もしない (古い画面・送り直しで、別のアカウントを黙って作らない)。
    /// 鍵は店と replaces で決まるので、同じ画面から 2 回押しても同じアカウントが返る。v1 は本文の版 (本文を替えたら上げる)
    /// </summary>
    public async Task<(Admins.Outcome Outcome, string? Url)> Create(string? session, string shopId, string? replaces, string origin)
    {
        if (!IsOwner(session, shopId)) return (Admins.Outcome.Forbidden, null);
        if (replaces is null || replaces != (Current(shopId) ?? None)) return (Admins.Outcome.Invalid, null);
        var account = await platform.CreateAccount(shopId, $"noren-account-v1-{shopId}-{replaces}");
        var outcome = shops.Admins.AddStripeAccount(session, shopId, account, replaces == None ? null : replaces);
        return outcome == Admins.Outcome.Done ? await Link(session, shopId, origin) : (outcome, null);
    }

    /// <summary>今のアカウントの登録のリンク (戻りは <c>/admin/payments</c>。戻りでは何も決めない)</summary>
    public async Task<(Admins.Outcome Outcome, string? Url)> Link(string? session, string shopId, string origin)
    {
        if (!IsOwner(session, shopId)) return (Admins.Outcome.Forbidden, null);
        if (shops.StripeAccountOf(shopId) is not { } account) return (Admins.Outcome.Invalid, null);
        var url = await platform.CreateOnboardingLink(account, origin + "/admin/payments");
        // owner をもう一度確かめて記録してから渡す (リンクを作るあいだに降ろされた人には渡さない)
        var outcome = shops.Admins.AuditStripeLink(session, shopId, account);
        return outcome == Admins.Outcome.Done ? (outcome, url) : (outcome, null);
    }
}
