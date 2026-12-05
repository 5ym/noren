using System.Globalization;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>
/// 手数料の適格請求書 (saas。docs/saas.md の「PR 15b」)。連結アカウントごとに月 1 枚、集めた手数料の請求書を Stripe の Invoicing と税率で出し、
/// 返した手数料は元の月の請求書への credit note にする。請求書と credit note は Stripe だけが持ち、noren が持つのは済んだ月 (fee_invoice_month) だけ。
/// 何度回しても Stripe の状態を見て足りないものだけを作る
/// </summary>
public sealed class FeeInvoices(Shops shops, StripePlatform stripe, (string TaxId, string TaxRate) config, ILogger<FeeInvoices> log)
{
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    const string FeeMonthKey = "noren_fee_month";
    const string RefundMonthKey = "noren_refund_month";

    readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>このアカウント・月で続けられない (ログに出して、その月を済みにしない)</summary>
    sealed class Stop(string message) : Exception(message);

    /// <summary>日本時間の月の初め</summary>
    static DateTimeOffset MonthStart(int year, int month) => new(year, month, 1, 0, 0, 0, Jst);

    static string Name(DateTimeOffset start) => start.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>
    /// 扱う月 (古い順)。一番古い連結アカウントの月から、扱える最後の月まで。月 M は M の次の月の 2 日 0 時 (日本時間) から扱える
    /// </summary>
    public static List<DateTimeOffset> Months(long? firstAccountAt, DateTimeOffset now)
    {
        var months = new List<DateTimeOffset>();
        if (firstAccountAt is not { } first) return months;
        var f = DateTimeOffset.FromUnixTimeMilliseconds(first).ToOffset(Jst);
        var lastDay = now.ToOffset(Jst).AddDays(-1);
        var last = MonthStart(lastDay.Year, lastDay.Month).AddMonths(-1);
        for (var m = MonthStart(f.Year, f.Month); m <= last; m = m.AddMonths(1)) months.Add(m);
        return months;
    }

    /// <summary>1 回まわす。済んだ月の数を返す (テスト)。同時には 1 つだけ</summary>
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
        catch (Exception e) when (e is Stop or StripeException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogError("[fee-invoice] 設定を確かめられないので請求書を出しません: {Message}", e.Message);
            return 0;
        }
        var done = shops.FeeMonthsDone();
        var known = shops.AllStripeAccounts();
        var invoices = new Dictionary<string, List<JsonObject>>(StringComparer.Ordinal);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var earlierDone = true;
        var marked = 0;
        foreach (var start in Months(shops.FirstStripeAccountAt(), now))
        {
            var month = Name(start);
            // 本番とテストのキーで別の月 (キーを替えても、別の側の月を済みにしない)
            var row = StripeApi.LiveKey ? month : "test:" + month;
            if (done.Contains(row)) continue;
            Dictionary<string, long> fees;
            Dictionary<(string Account, string Month), long> refunds;
            try
            {
                (fees, refunds) = await Collected(start, known, ct);
            }
            catch (Exception e) when (e is StripeException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // 月の手数料を読めなければ、その月から後は次の回
                log.LogError("[fee-invoice] {Month} の手数料を Stripe から読めませんでした: {Message}", month, e.Message);
                return marked;
            }
            var ok = true;
            foreach (var account in fees.Keys.Concat(refunds.Keys.Select(k => k.Account)).Distinct().Order(StringComparer.Ordinal))
            {
                // 前の月でエラーになったアカウントは、後の月を扱わない (その月は済みにしない)
                if (failed.Contains(account))
                {
                    ok = false;
                    continue;
                }
                var stage = "請求書";
                try
                {
                    if (fees.GetValueOrDefault(account) > 0) await Invoice(account, month, start, fees[account], invoices, ct);
                    stage = "credit note";
                    foreach (var ((a, k), amount) in refunds.OrderBy(r => r.Key.Month, StringComparer.Ordinal))
                    {
                        if (a == account) await Credit(account, k, month, amount, invoices, ct);
                    }
                }
                catch (Exception e) when (e is Stop or StripeException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    log.LogError("[fee-invoice] {Account} の {Month} の{Stage}を出せませんでした: {Message}", account, month, stage, e.Message);
                    failed.Add(account);
                    ok = false;
                }
            }
            // 前の月が全部済んでいて、この月の全部のアカウントが済んだときだけ (止まっていた月は、直せば次の回で出る)
            if (ok && earlierDone)
            {
                shops.MarkFeeMonthDone(row);
                marked++;
            }
            else earlierDone = false;
        }
        return marked;
    }

    /// <summary>
    /// 月の手数料 (アカウントごとの元の額の和) と、月に返した手数料 (アカウントと手数料の月ごとの和)。noren の連結アカウントでないものは飛ばす
    /// </summary>
    async Task<(Dictionary<string, long>, Dictionary<(string, string), long>)> Collected(DateTimeOffset start, HashSet<string> known, CancellationToken ct)
    {
        var range = $"created[gte]={start.ToUnixTimeSeconds()}&created[lt]={start.AddMonths(1).ToUnixTimeSeconds()}";
        var fees = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var fee in await stripe.ListAll("v1/application_fees", range, ct))
        {
            if (fee.Str("account") is not { } account || !known.Contains(account)) continue;
            if (fee.Str("currency") != "jpy") throw new StripeException($"Stripe: 円でない手数料があります ({fee.Str("id")})", 200);
            fees[account] = fees.GetValueOrDefault(account) + (fee.Long("amount") ?? 0);
        }
        var refunds = new Dictionary<(string, string), long>();
        foreach (var bt in await stripe.ListAll("v1/balance_transactions", $"type=application_fee_refund&{range}&expand[]=data.source.fee", ct))
        {
            // source は手数料の返金 (fee_refund)、その fee が手数料
            var fee = bt["source"]?["fee"] as JsonObject ?? throw new StripeException($"Stripe: 返金の手数料を読めません ({bt.Str("id")})", 200);
            if (fee.Str("account") is not { } account || !known.Contains(account)) continue;
            if (bt.Str("currency") != "jpy") throw new StripeException($"Stripe: 円でない返金があります ({bt.Str("id")})", 200);
            var created = DateTimeOffset.FromUnixTimeSeconds(fee.Long("created") ?? 0).ToOffset(Jst);
            var key = (account, Name(MonthStart(created.Year, created.Month)));
            refunds[key] = refunds.GetValueOrDefault(key) + Math.Abs(bt.Long("amount") ?? 0);
        }
        return (fees, refunds);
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

    /// <summary>アカウントの月の請求書を、Stripe の今の状態から続けて支払い済み (paid_out_of_band) まで進める</summary>
    async Task Invoice(string account, string month, DateTimeOffset start, long amount, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        await stripe.AddCustomerConfiguration(account, ct);
        var list = await InvoicesOf(account, cache, ct);
        var mine = list.Where(i => MetaOf(i, FeeMonthKey) == month).ToList();
        var found = mine.Where(i => i.Str("status") != "void").ToList();
        if (found.Count > 1) throw new Stop("同じ月の請求書が 2 枚以上あります (Stripe で直してください)");
        var invoice = found.SingleOrDefault();
        if (invoice is null)
        {
            invoice = await stripe.Post("v1/invoices", [
                new("customer_account", account),
                new("currency", "jpy"),
                new("collection_method", "charge_automatically"),
                new("auto_advance", "false"),
                new("account_tax_ids[0]", config.TaxId),
                new("pending_invoice_items_behavior", "exclude"),
                new($"metadata[{FeeMonthKey}]", month),
                new("footer", "この手数料は決済のときにお支払い済みです。"),
            ], $"noren-fee-invoice-v1-{account}-{month}-{mine.Count}", ct);
            Replace(list, invoice);
        }
        var id = invoice.Str("id") ?? throw new StripeException("Stripe: 請求書の id がありません", 200);
        if (invoice.Str("status") == "draft")
        {
            if ((invoice["lines"]?["data"] as JsonArray)?.Count is null or 0)
            {
                invoice = await stripe.Post($"v1/invoices/{Uri.EscapeDataString(id)}/add_lines", [
                    new("lines[0][price_data][currency]", "jpy"),
                    new("lines[0][price_data][product_data][name]", $"プラットフォーム手数料 ({month})"),
                    new("lines[0][price_data][unit_amount]", amount.ToString(CultureInfo.InvariantCulture)),
                    new("lines[0][quantity]", "1"),
                    new("lines[0][tax_rates][0]", config.TaxRate),
                    new("lines[0][period][start]", start.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
                    new("lines[0][period][end]", (start.AddMonths(1).ToUnixTimeSeconds() - 1).ToString(CultureInfo.InvariantCulture)),
                ], $"noren-fee-lines-v1-{id}", ct);
                Replace(list, invoice);
            }
            // 税込みの税率なので総額が手数料の和 (違う下書きは運用者が直す)
            if (invoice.Long("total") != amount)
                throw new Stop($"下書きの請求書 {id} の総額 ({invoice.Long("total")}) が手数料の和 ({amount}) と違います (Stripe で下書きを消してください)");
        }
        // 下書きは確定と支払い済み (paid_out_of_band) を 1 回で (確定だけをすると、¥50 未満の請求書を Stripe が顧客の残高から払ったことにする)
        if (invoice.Str("status") is "draft" or "open")
        {
            invoice = await stripe.Post($"v1/invoices/{Uri.EscapeDataString(id)}/pay", [new("paid_out_of_band", "true")], ct: ct);
            Replace(list, invoice);
        }
        if (invoice.Str("status") != "paid")
            throw new Stop($"請求書 {id} が {invoice.Str("status")} です (Stripe で直してください)");
        // Stripe の外で払ったことになっていて、顧客の残高に触れていないこと (違えば運用者が確かめて月の行を足す)
        if (invoice["paid_out_of_band"]?.GetValue<bool>() != true || invoice.Long("starting_balance") != invoice.Long("ending_balance"))
            throw new Stop($"請求書 {id} が Stripe の外での支払いになっていないか、顧客の残高が動いています (Stripe で確かめてください)");
    }

    /// <summary>月 K の手数料のうち月 M に返した分の credit note を、K の請求書に 1 枚 (まだ無ければ)</summary>
    async Task Credit(string account, string feeMonth, string month, long amount, Dictionary<string, List<JsonObject>> cache, CancellationToken ct)
    {
        if (amount <= 0) return;
        var list = await InvoicesOf(account, cache, ct);
        var invoice = list.SingleOrDefault(i => MetaOf(i, FeeMonthKey) == feeMonth && i.Str("status") == "paid")
            ?? throw new Stop($"{feeMonth} の支払い済みの請求書がありません");
        var id = invoice.Str("id")!;
        var notes = await stripe.ListAll("v1/credit_notes", $"invoice={Uri.EscapeDataString(id)}", ct);
        var mine = notes.Where(n => MetaOf(n, RefundMonthKey) == month).ToList();
        if (mine.Any(n => n.Str("status") != "void")) return;
        var amountText = amount.ToString(CultureInfo.InvariantCulture);
        await stripe.Post("v1/credit_notes", [
            new("invoice", id),
            new("amount", amountText),
            new("out_of_band_amount", amountText),
            new("email_type", "none"),
            new($"metadata[{RefundMonthKey}]", month),
        ], $"noren-fee-credit-v1-{id}-{month}-{mine.Count}", ct);
    }

    /// <summary>店に見せる請求書と credit note の 1 行</summary>
    public sealed record Statement(string Kind, string Label, long Amount, long Created, string? Pdf);

    /// <summary>
    /// 店の全部の連結アカウント (替えた前のものも) の、支払い済みの請求書と credit note (取り消したものは出さない)。新しい順。
    /// 画面を開いたときだけ Stripe から読む
    /// </summary>
    public async Task<List<Statement>> Statements(string shopId, CancellationToken ct = default)
    {
        var rows = new List<Statement>();
        foreach (var account in shops.StripeAccountsOf(shopId))
        {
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
        }
        return [.. rows.OrderByDescending(r => r.Created)];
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
