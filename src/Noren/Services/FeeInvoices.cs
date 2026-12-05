using System.Globalization;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// 手数料の適格請求書 (saas。docs/saas.md の「PR 15b」)。連結アカウントごとに月 1 枚、集めた手数料の請求書を Stripe の Invoicing と決まった税率で出し、
/// 返した手数料は元の月の請求書への credit note にする。請求書と credit note は Stripe だけが持ち、noren が持つのは済んだ (アカウント, 月) (fee_invoice) だけ。
/// 何度回しても Stripe の状態を見て足りないものだけを作る
/// </summary>
public sealed class FeeInvoices(Shops shops, StripePlatform stripe, (string TaxId, string TaxRate) config, ILogger<FeeInvoices> log)
{
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    const string FeeMonthKey = "noren_fee_month";
    const string RefundMonthKey = "noren_refund_month";

    readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>このアカウント・月で続けられない (ログに出して、その (アカウント, 月) を済みにしない)</summary>
    sealed class Stop(string message) : Exception(message);

    /// <summary>日本時間の月の初め</summary>
    static DateTimeOffset MonthStart(int year, int month) => new(year, month, 1, 0, 0, 0, Jst);

    static string Name(DateTimeOffset start) => start.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// アカウントの扱う月 (古い順)。行を入れた月の前の月 (時計のずれの守り) から、扱える最後の月まで。月 M は M の次の月の 2 日 0 時 (日本時間) から扱える
    /// </summary>
    public static List<DateTimeOffset> Months(long accountCreatedAt, DateTimeOffset now)
    {
        var months = new List<DateTimeOffset>();
        var f = DateTimeOffset.FromUnixTimeMilliseconds(accountCreatedAt).ToOffset(Jst);
        var lastDay = now.ToOffset(Jst).AddDays(-1);
        var last = MonthStart(lastDay.Year, lastDay.Month).AddMonths(-1);
        for (var m = MonthStart(f.Year, f.Month).AddMonths(-1); m <= last; m = m.AddMonths(1)) months.Add(m);
        return months;
    }

    /// <summary>1 回まわす。済んだ (アカウント, 月) の数を返す (テスト)。同時には 1 つだけ</summary>
    public async Task<int> Run(DateTimeOffset now, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct);
        try
        {
            return await RunLocked(now, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    static bool Failed(Exception e, CancellationToken ct) =>
        e is Stop or StripeException or HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested;

    async Task<int> RunLocked(DateTimeOffset now, CancellationToken ct)
    {
        // 登録番号や税率のまちがった請求書を出さない
        try
        {
            var taxId = await stripe.Get($"v1/tax_ids/{Uri.EscapeDataString(config.TaxId)}", ct);
            var rate = await stripe.Get($"v1/tax_rates/{Uri.EscapeDataString(config.TaxRate)}", ct);
            if (taxId.Str("type") != "jp_trn" || taxId["owner"].Str("type") != "self")
                throw new Stop("STRIPE_INVOICE_TAX_ID が自分の登録番号 (jp_trn) ではありません");
            if (rate["active"]?.GetValue<bool>() != true || rate["inclusive"]?.GetValue<bool>() != true
                || rate["percentage"]?.GetValue<decimal>() != 10m || rate.Str("country") != "JP" || rate.Str("tax_type") != "jct")
                throw new Stop("STRIPE_INVOICE_TAX_RATE が日本の消費税 10% の税込みの税率 (有効) ではありません");
        }
        catch (Exception e) when (Failed(e, ct))
        {
            log.LogError("[fee-invoice] 設定を確かめられないので請求書を出しません: {Message}", e.Message);
            return 0;
        }
        var live = StripeApi.LiveKey;
        // 済んだ印は回のはじめに読む (重なったプロセスが後で書いた印は次の回で効く)
        var done = shops.FeeInvoicesDone(live);
        var accounts = shops.AllStripeAccounts();
        var known = accounts.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var months = new Dictionary<string, Collected>(StringComparer.Ordinal);
        var invoices = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        var marked = 0;
        foreach (var (account, createdAt) in accounts)
        {
            foreach (var start in Months(createdAt, now))
            {
                var month = Name(start);
                if (done.Contains((account, month))) continue;
                try
                {
                    if (!months.TryGetValue(month, out var collected)) months[month] = collected = await Collect(start, known, ct);
                    await Account(account, month, start, collected, invoices, ct);
                }
                catch (Exception e) when (Failed(e, ct))
                {
                    // このアカウントの後の月は次の回 (ほかのアカウントは続ける)
                    log.LogError("[fee-invoice] {Account} の {Month} を出せませんでした: {Message}", account, month, e.Message);
                    break;
                }
                shops.MarkFeeInvoiceDone(account, month, live);
                marked++;
            }
        }
        return marked;
    }

    /// <summary>月の手数料 (アカウントごとの元の額の和) と、月に返した手数料 (アカウントと手数料の月ごとの和)。noren の連結アカウントでない・円でないものは飛ばす</summary>
    sealed record Collected(Dictionary<string, long> Fees, Dictionary<(string Account, string Month), long> Refunds);

    async Task<Collected> Collect(DateTimeOffset start, HashSet<string> known, CancellationToken ct)
    {
        var range = $"created[gte]={start.ToUnixTimeSeconds()}&created[lt]={start.AddMonths(1).ToUnixTimeSeconds()}";
        var fees = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var fee in await stripe.ListAll("v1/application_fees", range, ct))
        {
            if (fee.Str("account") is not { } account || !known.Contains(account) || fee.Str("currency") != "jpy") continue;
            fees[account] = fees.GetValueOrDefault(account) + (fee.Long("amount") ?? 0);
        }
        var refunds = new Dictionary<(string, string), long>();
        foreach (var bt in await stripe.ListAll("v1/balance_transactions", $"type=application_fee_refund&{range}&expand[]=data.source.fee", ct))
        {
            // source は手数料の返金 (fee_refund)、その fee が手数料
            var fee = bt["source"]?["fee"] as JsonObject ?? throw new StripeException($"Stripe: 返金の手数料を読めません ({bt.Str("id")})", 200);
            if (fee.Str("account") is not { } account || !known.Contains(account) || fee.Str("currency") != "jpy") continue;
            var created = DateTimeOffset.FromUnixTimeSeconds(fee.Long("created") ?? 0).ToOffset(Jst);
            var key = (account, Name(MonthStart(created.Year, created.Month)));
            refunds[key] = refunds.GetValueOrDefault(key) + Math.Abs(bt.Long("amount") ?? 0);
        }
        return new(fees, refunds);
    }

    /// <summary>(アカウント, 月) の請求書・残高・credit note。例外なら済みにしない</summary>
    async Task Account(string account, string month, DateTimeOffset start, Collected collected, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        var fee = collected.Fees.GetValueOrDefault(account);
        var refunds = collected.Refunds.Where(r => r.Key.Account == account && r.Value > 0).OrderBy(r => r.Key.Month, StringComparer.Ordinal).ToList();
        if (fee <= 0 && refunds.Count == 0) return;
        await stripe.AddCustomerConfiguration(account, ct);
        if (fee > 0)
        {
            await Invoice(account, month, start, fee, cache, ct);
            await ResetBalance(account, ct);
        }
        foreach (var ((_, feeMonth), amount) in refunds) await Credit(account, feeMonth, month, amount, cache, ct);
    }

    /// <summary>アカウントの請求書 (回ごとに 1 回読み、この回で作った・進めたものは手元で替える)</summary>
    async Task<List<JsonObject>> InvoicesOf(string account, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        if (!cache.TryGetValue(account, out var list))
            cache[account] = list = await stripe.ListAll("v1/invoices", $"customer_account={Uri.EscapeDataString(account)}", ct);
        return list;
    }

    static string? MetaOf(JsonObject o, string key) => o["metadata"].Str(key);

    static void Replace(List<JsonObject> list, JsonObject invoice)
    {
        list.RemoveAll(i => i.Str("id") == invoice.Str("id"));
        list.Add(invoice);
    }

    /// <summary>
    /// 月の請求書 (draft・open・paid。void・uncollectible は無いものとみなす)。2 枚以上なら paid の中で、無ければ全部の中で一番古いもの
    /// (重なった 2 つのプロセスが同じものを選ぶ)
    /// </summary>
    static JsonObject? Pick(List<JsonObject> list, string month)
    {
        var found = list.Where(i => MetaOf(i, FeeMonthKey) == month && i.Str("status") is "draft" or "open" or "paid").ToList();
        var paid = found.Where(i => i.Str("status") == "paid").ToList();
        return (paid.Count > 0 ? paid : found).OrderBy(i => i.Long("created") ?? 0).ThenBy(i => i.Str("id"), StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>アカウントの月の請求書を、Stripe の今の状態から続けて支払い済み (paid_out_of_band) まで進める</summary>
    async Task Invoice(string account, string month, DateTimeOffset start, long amount, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        var list = await InvoicesOf(account, cache, ct);
        var invoice = Pick(list, month);
        if (invoice is null)
        {
            invoice = await stripe.Post("v1/invoices", [
                new("customer_account", account),
                new("currency", "jpy"),
                new("collection_method", "charge_automatically"),
                new("auto_advance", "false"),
                new("account_tax_ids[0]", config.TaxId),
                new("discounts", ""),
                new($"metadata[{FeeMonthKey}]", month),
                new("footer", "この手数料は決済のときにお支払い済みです。"),
            ], $"noren-fee-invoice-v1-{account}-{month}", ct);
            Replace(list, invoice);
        }
        var id = Uri.EscapeDataString(invoice.Str("id") ?? throw new StripeException("Stripe: 請求書の id がありません", 200));
        if (invoice.Str("status") == "draft" && (invoice["lines"]?["data"] as JsonArray)?.Count is null or 0)
        {
            invoice = await stripe.Post($"v1/invoices/{id}/add_lines", [
                new("lines[0][price_data][currency]", "jpy"),
                new("lines[0][price_data][product_data][name]", $"プラットフォーム手数料 ({month})"),
                new("lines[0][price_data][unit_amount]", amount.ToString(CultureInfo.InvariantCulture)),
                new("lines[0][quantity]", "1"),
                new("lines[0][tax_rates][0]", config.TaxRate),
                new("lines[0][period][start]", start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                new("lines[0][period][end]", (start.AddMonths(1).ToUnixTimeSeconds() - 1).ToString(CultureInfo.InvariantCulture)),
            ], $"noren-fee-lines-v1-{invoice.Str("id")}", ct);
            Replace(list, invoice);
        }
        if (invoice.Str("status") == "draft")
        {
            invoice = await stripe.Post($"v1/invoices/{id}/finalize", [new("auto_advance", "false")], ct: ct);
            Replace(list, invoice);
        }
        // 手数料は決済のときに取ってあるので、Stripe の外で払ったことにする (お金は動かない)
        if (invoice.Str("status") == "open")
        {
            invoice = await stripe.Post($"v1/invoices/{id}/pay", [new("paid_out_of_band", "true")], ct: ct);
            Replace(list, invoice);
        }
        // 支払いは status だけで見る (今の API の版の請求書には paid_out_of_band が無い。内訳は残高を 0 に戻して揃える)
        if (invoice.Str("status") != "paid")
            throw new Stop($"請求書 {invoice.Str("id")} が {invoice.Str("status")} のままです");
    }

    /// <summary>
    /// 顧客の残高を 0 に戻す (¥50 未満の請求書は確定のときに Stripe が残高の借りで払ったことにし、その額が次の請求書に載るため)。
    /// 鍵は読んだ取引の数 (並び順に依らない。重なった 2 つのプロセスは同じ鍵になる)
    /// </summary>
    async Task ResetBalance(string account, CancellationToken ct)
    {
        var path = $"v1/customers/{Uri.EscapeDataString(account)}/balance_transactions";
        var all = await stripe.ListAll(path, "", ct);
        var balance = all.Sum(t => t.Long("amount") ?? 0);
        if (balance == 0) return;
        await stripe.Post(path, [
            new("amount", (-balance).ToString(CultureInfo.InvariantCulture)),
            new("currency", "jpy"),
            new("description", "手数料の請求書の残高を戻す (noren)"),
        ], $"noren-fee-balance-v1-{account}-{all.Count}", ct);
    }

    /// <summary>月 K の手数料のうち月 M に返した分の credit note を、K の支払い済みの請求書に 1 枚 (まだ無ければ)</summary>
    async Task Credit(string account, string feeMonth, string month, long amount, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        var list = await InvoicesOf(account, cache, ct);
        var invoice = Pick(list, feeMonth) is { } i && i.Str("status") == "paid" ? i : throw new Stop($"{feeMonth} の支払い済みの請求書がありません");
        var id = invoice.Str("id")!;
        var notes = await stripe.ListAll("v1/credit_notes", $"invoice={Uri.EscapeDataString(id)}", ct);
        if (notes.Any(n => MetaOf(n, RefundMonthKey) == month && n.Str("status") != "void")) return;
        var amountText = amount.ToString(CultureInfo.InvariantCulture);
        await stripe.Post("v1/credit_notes", [
            new("invoice", id),
            new("amount", amountText),
            new("out_of_band_amount", amountText),
            new("email_type", "none"),
            new($"metadata[{RefundMonthKey}]", month),
        ], $"noren-fee-credit-v1-{id}-{month}", ct);
    }

    /// <summary>店に見せる請求書と credit note の 1 行</summary>
    public sealed record Statement(string Kind, string Label, long Amount, long Created, string? Pdf);

    /// <summary>
    /// 店の全部の連結アカウント (替えた前のものも) の、支払い済みの請求書と credit note (取り消したものは出さない。直近 24 件ずつ)。新しい順。
    /// 画面を開いたときだけ Stripe から読む。取れなかったアカウントの数も返す (そのアカウントだけを飛ばす。キーを替えて引けない古いアカウントで一覧が止まらないため)
    /// </summary>
    public async Task<(List<Statement> Rows, int Failed)> Statements(string shopId, CancellationToken ct = default)
    {
        var rows = new List<Statement>();
        var failed = 0;
        foreach (var account in shops.StripeAccountsOf(shopId))
        {
            try
            {
                rows.AddRange(await StatementsOf(account, ct));
            }
            catch (Exception e) when (Failed(e, ct))
            {
                log.LogWarning("[fee-invoice] {Account} の請求書を Stripe から取れませんでした: {Message}", account, e.Message);
                failed++;
            }
        }
        return ([.. rows.OrderByDescending(r => r.Created)], failed);
    }

    async Task<List<Statement>> StatementsOf(string account, CancellationToken ct)
    {
        var rows = new List<Statement>();
        var a = Uri.EscapeDataString(account);
        var invoices = await stripe.Get($"v1/invoices?customer_account={a}&status=paid&limit=24", ct);
        foreach (var i in (invoices["data"] as JsonArray ?? []).OfType<JsonObject>())
            rows.Add(new("請求書", MetaOf(i, FeeMonthKey) ?? i.Str("number") ?? "", i.Long("total") ?? 0, i.Long("created") ?? 0, i.Str("invoice_pdf")));
        var notes = await stripe.Get($"v1/credit_notes?customer_account={a}&limit=24", ct);
        foreach (var n in (notes["data"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (n.Str("status") == "void") continue;
            rows.Add(new("返還", MetaOf(n, RefundMonthKey) ?? n.Str("number") ?? "", n.Long("total") ?? 0, n.Long("created") ?? 0, n.Str("pdf")));
        }
        return rows;
    }
}

/// <summary>手数料の請求書の仕事。起動の 1 分後と、そのあと 24 時間ごとに回す (docs/saas.md の「PR 15b」)</summary>
public sealed class FeeInvoiceJob(FeeInvoices invoices, ILogger<FeeInvoiceJob> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            while (true)
            {
                try
                {
                    await invoices.Run(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception e) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogError(e, "[fee-invoice] 手数料の請求書の仕事が落ちました");
                }
                await Task.Delay(TimeSpan.FromHours(24), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
