using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Services;

namespace Noren.Tests;

/// <summary>手数料の適格請求書 (docs/saas.md の「PR 15b」)。請求書と credit note は偽の Stripe だけが持ち、noren は済んだ月だけを書く</summary>
public class FeeInvoicesTests
{
    static readonly TimeSpan Jst = TimeSpan.FromHours(9);

    /// <summary>日本時間の日時の UNIX 秒</summary>
    static long At(int y, int m, int d, int h = 0) => new DateTimeOffset(y, m, d, h, 0, 0, Jst).ToUnixTimeSeconds();

    /// <summary>請求書・credit note・手数料・返金を覚える小さな偽の Stripe</summary>
    internal sealed class Fake : HttpMessageHandler, IHttpClientFactory
    {
        readonly Lock gate = new();
        public List<JsonObject> Fees { get; } = [];
        public List<JsonObject> Refunds { get; } = [];
        public List<JsonObject> Invoices { get; } = [];
        public List<JsonObject> Notes { get; } = [];
        public List<(string Method, string Path, string? Body, string? Key)> Requests { get; } = [];
        public Dictionary<string, JsonObject> Keys { get; } = [];
        /// <summary>この文字列で始まる要求に 500 を返す</summary>
        public HashSet<string> Fail { get; } = [];
        public bool ChargeFromBalance { get; set; }
        public JsonObject TaxId { get; set; } = new() { ["id"] = "txi_1", ["type"] = "jp_trn", ["owner"] = new JsonObject { ["type"] = "self" } };
        public JsonObject TaxRate { get; set; } = new() { ["id"] = "txr_1", ["active"] = true, ["inclusive"] = true, ["percentage"] = 10, ["country"] = "JP", ["tax_type"] = "jct" };
        int next;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        public void Fee(string account, long amount, long created, string id = "") =>
            Fees.Add(new() { ["id"] = id.Length > 0 ? id : $"fee_{Fees.Count}", ["account"] = account, ["amount"] = amount, ["currency"] = "jpy", ["created"] = created });

        public void Refund(string feeId, long amount, long created)
        {
            var fee = Fees.Single(f => f["id"]!.GetValue<string>() == feeId);
            Refunds.Add(new() { ["id"] = $"txn_{Refunds.Count}", ["amount"] = -amount, ["currency"] = "jpy", ["created"] = created, ["source"] = new JsonObject { ["object"] = "fee_refund", ["fee"] = fee.DeepClone() } });
        }

        static string Q(Dictionary<string, string> q, string k) => q.TryGetValue(k, out var v) ? v : "";

        static JsonObject List(IEnumerable<JsonObject> items) =>
            new() { ["object"] = "list", ["has_more"] = false, ["data"] = new JsonArray([.. items.Select(i => (JsonNode)i.DeepClone())]) };

        static IEnumerable<JsonObject> InRange(IEnumerable<JsonObject> items, Dictionary<string, string> q) =>
            items.Where(i => i["created"]!.GetValue<long>() >= long.Parse(Q(q, "created[gte]")) && i["created"]!.GetValue<long>() < long.Parse(Q(q, "created[lt]")));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p.Length > 1 ? p[1] : ""));
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var form = (body ?? "").Split('&', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2))
                .Where(p => p.Length == 2).ToDictionary(p => Uri.UnescapeDataString(p[0].Replace('+', ' ')), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            var key = request.Headers.TryGetValues("Idempotency-Key", out var k) ? k.Single() : null;
            JsonObject answer;
            lock (gate)
            {
                Requests.Add((request.Method.Method, path, body, key));
                if (Fail.Any(f => path.StartsWith(f, StringComparison.Ordinal)))
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":{"message":"boom"}}""", Encoding.UTF8, "application/json") };
                if (key is not null && Keys.TryGetValue(key, out var saved)) answer = saved;
                else
                {
                    answer = Handle(request.Method.Method, path, query, form);
                    if (key is not null) Keys[key] = (JsonObject)answer.DeepClone();
                }
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        JsonObject Invoice(string id) => Invoices.Single(i => i["id"]!.GetValue<string>() == id);

        JsonObject Handle(string method, string path, Dictionary<string, string> q, Dictionary<string, string> f)
        {
            var parts = path.Trim('/').Split('/');
            switch (method, parts)
            {
                case ("GET", ["v1", "tax_ids", _]): return TaxId;
                case ("GET", ["v1", "tax_rates", _]): return TaxRate;
                case ("POST", ["v2", "core", "accounts", var acct]): return new() { ["id"] = acct };
                case ("GET", ["v1", "application_fees"]): return List(InRange(Fees, q));
                case ("GET", ["v1", "balance_transactions"]): return List(InRange(Refunds, q));
                case ("GET", ["v1", "invoices"]):
                    return List(Invoices.Where(i => i["customer_account"]!.GetValue<string>() == Q(q, "customer_account")
                        && (Q(q, "status") == "" || i["status"]!.GetValue<string>() == Q(q, "status"))));
                case ("POST", ["v1", "invoices"]):
                    {
                        var inv = new JsonObject
                        {
                            ["id"] = $"in_{++next}",
                            ["customer_account"] = f["customer_account"],
                            ["status"] = "draft",
                            ["total"] = 0L,
                            ["account_tax_ids"] = new JsonArray(f["account_tax_ids[0]"]),
                            ["collection_method"] = f["collection_method"],
                            ["metadata"] = new JsonObject { ["noren_fee_month"] = f["metadata[noren_fee_month]"] },
                            ["lines"] = new JsonObject { ["data"] = new JsonArray() },
                            ["created"] = 1,
                            ["invoice_pdf"] = $"https://pay.stripe.test/in_{next}.pdf",
                        };
                        Invoices.Add(inv);
                        return inv;
                    }
                case ("POST", ["v1", "invoices", var id, "add_lines"]):
                    {
                        var inv = Invoice(id);
                        var amount = long.Parse(f["lines[0][price_data][unit_amount]"]);
                        ((JsonArray)inv["lines"]!["data"]!).Add(new JsonObject { ["id"] = $"il_{id}", ["amount"] = amount, ["tax_rate"] = f["lines[0][tax_rates][0]"] });
                        inv["total"] = inv["total"]!.GetValue<long>() + amount;
                        return inv;
                    }
                case ("POST", ["v1", "invoices", var id, "finalize"]):
                    {
                        var inv = Invoice(id);
                        if (inv["status"]!.GetValue<string>() != "draft") throw new InvalidOperationException("not draft");
                        inv["status"] = "open";
                        return inv;
                    }
                case ("POST", ["v1", "invoices", var id, "pay"]):
                    {
                        var inv = Invoice(id);
                        // 偽物の決まり: Stripe の外での支払いは顧客の残高に触れない (ChargeFromBalance なら ¥50 未満の確定のように残高から払ったことにする)
                        inv["status"] = "paid";
                        inv["paid_out_of_band"] = f["paid_out_of_band"] == "true" && !ChargeFromBalance;
                        inv["starting_balance"] = 0L;
                        inv["ending_balance"] = ChargeFromBalance ? inv["total"]!.GetValue<long>() : 0L;
                        return inv;
                    }
                case ("GET", ["v1", "credit_notes"]):
                    return List(Notes.Where(n => (Q(q, "invoice") == "" || n["invoice"]!.GetValue<string>() == Q(q, "invoice"))
                        && (Q(q, "customer_account") == "" || n["customer_account"]!.GetValue<string>() == Q(q, "customer_account"))));
                case ("POST", ["v1", "credit_notes"]):
                    {
                        var inv = Invoice(f["invoice"]);
                        var note = new JsonObject
                        {
                            ["id"] = $"cn_{++next}",
                            ["invoice"] = f["invoice"],
                            ["customer_account"] = inv["customer_account"]!.GetValue<string>(),
                            ["status"] = "issued",
                            ["total"] = long.Parse(f["amount"]),
                            ["out_of_band_amount"] = long.Parse(f["out_of_band_amount"]),
                            ["email_type"] = f["email_type"],
                            ["metadata"] = new JsonObject { ["noren_refund_month"] = f["metadata[noren_refund_month]"] },
                            ["created"] = 2,
                            ["pdf"] = $"https://pay.stripe.test/cn_{next}.pdf",
                        };
                        Notes.Add(note);
                        return note;
                    }
                default:
                    throw new InvalidOperationException($"偽の Stripe が知らない要求: {method} {path}");
            }
        }

        public int Count(string method, string pathStart) => Requests.Count(r => r.Method == method && r.Path.StartsWith(pathStart, StringComparison.Ordinal));
    }

    /// <summary>店 a・b と、2026-09 に作った連結アカウント (a は acct_a、b は acct_b)</summary>
    sealed class World : IDisposable
    {
        public AdminLoginTests.Platform P { get; } = new();
        public Fake Stripe { get; } = new();
        public FeeInvoices Invoices { get; }

        public World()
        {
            var created = At(2026, 9, 15) * 1000;
            P.Exec($"INSERT INTO stripe_account (id, shopId, createdAt) VALUES ('acct_a', '{P.A}', {created}), ('acct_b', '{P.B}', {created + 1})");
            Invoices = new FeeInvoices(P.Shops, new StripePlatform(Stripe), ("txi_1", "txr_1"), NullLogger<FeeInvoices>.Instance);
        }

        public long Done() => P.Scalar("SELECT COUNT(*) FROM fee_invoice_month");

        public bool IsDone(string month) => P.Scalar($"SELECT COUNT(*) FROM fee_invoice_month WHERE month = 'test:{month}'") == 1;

        public void Dispose() => P.Dispose();
    }

    // 2026-12-02 の朝 (11 月まで扱える)
    static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, Jst);

    [Test]
    public async Task 扱う月は一番古いアカウントの月から_次の月の2日になった月まで()
    {
        var first = At(2026, 9, 30, 23) * 1000;
        await Assert.That(FeeInvoices.Months(first, new DateTimeOffset(2026, 12, 1, 23, 59, 0, Jst)).Select(m => m.ToString("yyyy-MM")))
            .IsEquivalentTo(["2026-09", "2026-10"]);
        await Assert.That(FeeInvoices.Months(first, new DateTimeOffset(2026, 12, 2, 0, 0, 0, Jst)).Select(m => m.ToString("yyyy-MM")))
            .IsEquivalentTo(["2026-09", "2026-10", "2026-11"]);
        await Assert.That(FeeInvoices.Months(null, Now)).IsEmpty();
        // 月の境目は日本時間 (UTC では 9/30 の 15 時)
        await Assert.That(FeeInvoices.Months(At(2026, 10, 1, 0) * 1000, Now)[0].ToString("yyyy-MM")).IsEqualTo("2026-10");
    }

    [Test]
    public async Task 月の手数料をアカウントごとに足し_確定して支払い済みにし_月を済みにする()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 300, At(2026, 11, 1));
        w.Stripe.Fee("acct_a", 200, At(2026, 11, 30, 23));
        w.Stripe.Fee("acct_b", 1000, At(2026, 11, 10));
        // 12 月の手数料・noren の店でないアカウントは入らない
        w.Stripe.Fee("acct_a", 999, At(2026, 12, 1));
        w.Stripe.Fee("acct_other", 5000, At(2026, 11, 10));

        await Assert.That(await w.Invoices.Run(Now)).IsEqualTo(3);

        await Assert.That(w.Stripe.Invoices.Count).IsEqualTo(2);
        var a = w.Stripe.Invoices.Single(i => i["customer_account"]!.GetValue<string>() == "acct_a");
        await Assert.That(a["status"]!.GetValue<string>()).IsEqualTo("paid");
        await Assert.That(a["total"]!.GetValue<long>()).IsEqualTo(500);
        await Assert.That(a["metadata"]!["noren_fee_month"]!.GetValue<string>()).IsEqualTo("2026-11");
        await Assert.That(a["account_tax_ids"]![0]!.GetValue<string>()).IsEqualTo("txi_1");
        await Assert.That(a["collection_method"]!.GetValue<string>()).IsEqualTo("charge_automatically");
        await Assert.That(a["lines"]!["data"]![0]!["tax_rate"]!.GetValue<string>()).IsEqualTo("txr_1");
        var b = w.Stripe.Invoices.Single(i => i["customer_account"]!.GetValue<string>() == "acct_b");
        await Assert.That(b["total"]!.GetValue<long>()).IsEqualTo(1000);
        // customer の構成を付けてから。鍵は取り消した数つき
        await Assert.That(w.Stripe.Count("POST", "/v2/core/accounts/acct_a")).IsEqualTo(1);
        await Assert.That(w.Stripe.Requests.Any(r => r.Key == "noren-fee-invoice-v1-acct_a-2026-11-0")).IsTrue();
        var pay = w.Stripe.Requests.Single(r => r.Path == $"/v1/invoices/{a["id"]}/pay");
        await Assert.That(pay.Body).Contains("paid_out_of_band=true");
        // 9・10・11 月が済む (9・10 月は手数料が無い)
        await Assert.That(w.IsDone("2026-09") && w.IsDone("2026-10") && w.IsDone("2026-11")).IsTrue();

        // 二度目は済んだ月の Stripe を呼ばない
        var before = w.Stripe.Requests.Count;
        await Assert.That(await w.Invoices.Run(Now)).IsEqualTo(0);
        await Assert.That(w.Stripe.Requests.Skip(before).Count(r => r.Path.StartsWith("/v1/application_fees", StringComparison.Ordinal))).IsEqualTo(0);
        await Assert.That(w.Stripe.Invoices.Count).IsEqualTo(2);
    }

    [Test]
    public async Task 月の行を消しても_見つけた請求書から続きだけをして2枚にしない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5));
        // 確定のところで落ちる
        w.Stripe.Fail.Add("/v1/invoices/in_1/pay");
        await w.Invoices.Run(Now);
        await Assert.That(w.IsDone("2026-11")).IsFalse();
        await Assert.That(w.Stripe.Invoices.Single()["status"]!.GetValue<string>()).IsEqualTo("draft");

        w.Stripe.Fail.Clear();
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Invoices.Count).IsEqualTo(1);
        await Assert.That(w.Stripe.Invoices.Single()["status"]!.GetValue<string>()).IsEqualTo("paid");
        await Assert.That(w.Stripe.Count("POST", "/v1/invoices/in_1/add_lines")).IsEqualTo(1);
        await Assert.That(w.IsDone("2026-11")).IsTrue();

        w.P.Exec("DELETE FROM fee_invoice_month");
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Invoices.Count).IsEqualTo(1);
        // 落ちた 1 回と通った 1 回だけ (行を消したあとは支払い済みを見つけて呼ばない)
        await Assert.That(w.Stripe.Count("POST", "/v1/invoices/in_1/pay")).IsEqualTo(2);
        await Assert.That(w.IsDone("2026-11")).IsTrue();
    }

    [Test]
    public async Task 取り消した請求書は作り直し_新しい鍵を使う()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5));
        w.Stripe.Fail.Add("/v1/invoices/in_1/pay");
        await w.Invoices.Run(Now);
        w.Stripe.Invoices.Single()["status"] = "void";
        w.Stripe.Fail.Clear();

        await w.Invoices.Run(Now);

        await Assert.That(w.Stripe.Invoices.Count).IsEqualTo(2);
        await Assert.That(w.Stripe.Invoices[1]["status"]!.GetValue<string>()).IsEqualTo("paid");
        await Assert.That(w.Stripe.Requests.Any(r => r.Key == "noren-fee-invoice-v1-acct_a-2026-11-1")).IsTrue();
        await Assert.That(w.IsDone("2026-11")).IsTrue();
    }

    [Test]
    public async Task 総額の違う下書き_取り立てられない請求書_2枚ある月はエラーで済まない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5));
        w.Stripe.Fail.Add("/v1/invoices/in_1/pay");
        await w.Invoices.Run(Now);
        w.Stripe.Fail.Clear();
        w.Stripe.Invoices.Single()["total"] = 499;
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Invoices.Single()["status"]!.GetValue<string>()).IsEqualTo("draft");
        await Assert.That(w.IsDone("2026-11")).IsFalse();

        w.Stripe.Invoices.Single()["status"] = "uncollectible";
        await w.Invoices.Run(Now);
        await Assert.That(w.IsDone("2026-11")).IsFalse();

        w.Stripe.Invoices.Single()["status"] = "paid";
        w.Stripe.Invoices.Add((JsonObject)w.Stripe.Invoices.Single().DeepClone());
        w.Stripe.Invoices[1]["id"] = "in_copy";
        await w.Invoices.Run(Now);
        await Assert.That(w.IsDone("2026-11")).IsFalse();
    }


    [Test]
    public async Task 顧客の残高から払ったことになった請求書はエラーで_月は済まない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 25, At(2026, 11, 5));
        w.Stripe.ChargeFromBalance = true;
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Invoices.Single()["status"]!.GetValue<string>()).IsEqualTo("paid");
        await Assert.That(w.IsDone("2026-11")).IsFalse();
        // 確定と支払いは 1 回の pay で (確定だけを呼ばない)
        await Assert.That(w.Stripe.Count("POST", "/v1/invoices/in_1/finalize")).IsEqualTo(0);
    }
    [Test]
    public async Task 税IDと税率がまちがっていれば何も作らない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5));
        w.Stripe.TaxRate["inclusive"] = false;
        await Assert.That(await w.Invoices.Run(Now)).IsEqualTo(0);
        w.Stripe.TaxRate["inclusive"] = true;
        w.Stripe.TaxId["type"] = "eu_vat";
        await Assert.That(await w.Invoices.Run(Now)).IsEqualTo(0);
        await Assert.That(w.Stripe.Invoices).IsEmpty();
        await Assert.That(w.Done()).IsEqualTo(0);
    }

    [Test]
    public async Task 返した手数料は元の月の請求書へのcredit_noteにし_二度目は作らない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 300, At(2026, 10, 5), "fee_oct");
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5), "fee_nov");
        // 10 月の手数料を 11 月に返し、11 月の手数料を同じ月に返す
        w.Stripe.Refund("fee_oct", 300, At(2026, 11, 6));
        w.Stripe.Refund("fee_nov", 500, At(2026, 11, 7));

        await w.Invoices.Run(Now);

        var oct = w.Stripe.Invoices.Single(i => i["metadata"]!["noren_fee_month"]!.GetValue<string>() == "2026-10");
        var nov = w.Stripe.Invoices.Single(i => i["metadata"]!["noren_fee_month"]!.GetValue<string>() == "2026-11");
        // 請求書は元の額
        await Assert.That(oct["total"]!.GetValue<long>()).IsEqualTo(300);
        await Assert.That(nov["total"]!.GetValue<long>()).IsEqualTo(500);
        await Assert.That(w.Stripe.Notes.Count).IsEqualTo(2);
        var octNote = w.Stripe.Notes.Single(n => n["invoice"]!.GetValue<string>() == oct["id"]!.GetValue<string>());
        await Assert.That(octNote["total"]!.GetValue<long>()).IsEqualTo(300);
        await Assert.That(octNote["out_of_band_amount"]!.GetValue<long>()).IsEqualTo(300);
        await Assert.That(octNote["email_type"]!.GetValue<string>()).IsEqualTo("none");
        await Assert.That(octNote["metadata"]!["noren_refund_month"]!.GetValue<string>()).IsEqualTo("2026-11");
        // 同じ月に取って返した分も同じ回で出る
        var novNote = w.Stripe.Notes.Single(n => n["invoice"]!.GetValue<string>() == nov["id"]!.GetValue<string>());
        await Assert.That(novNote["total"]!.GetValue<long>()).IsEqualTo(500);
        await Assert.That(w.IsDone("2026-11")).IsTrue();

        w.P.Exec("DELETE FROM fee_invoice_month");
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Notes.Count).IsEqualTo(2);

        // 取り消した credit note は作り直す (新しい鍵)
        w.P.Exec("DELETE FROM fee_invoice_month");
        octNote = w.Stripe.Notes.Single(n => n["invoice"]!.GetValue<string>() == oct["id"]!.GetValue<string>());
        octNote["status"] = "void";
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Notes.Count).IsEqualTo(3);
        await Assert.That(w.Stripe.Requests.Any(r => r.Key == $"noren-fee-credit-v1-{oct["id"]}-2026-11-1")).IsTrue();
    }

    [Test]
    public async Task 元の請求書が無い返金はエラーで_その月は済まない()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 300, At(2026, 10, 5), "fee_oct");
        w.Stripe.Refund("fee_oct", 300, At(2026, 11, 6));
        // 10 月を済みにしたが、請求書が無い (運用者が消したなど)
        w.P.Exec("INSERT INTO fee_invoice_month (month, doneAt) VALUES ('test:2026-09', 0), ('test:2026-10', 0)");

        await w.Invoices.Run(Now);

        await Assert.That(w.Stripe.Notes).IsEmpty();
        await Assert.That(w.IsDone("2026-11")).IsFalse();
    }

    [Test]
    public async Task ひとつのアカウントの失敗で他は止まらず_そのアカウントの後の月と後の月の済みは止まる()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 300, At(2026, 10, 5));
        w.Stripe.Fee("acct_b", 400, At(2026, 10, 5));
        w.Stripe.Fee("acct_a", 500, At(2026, 11, 5));
        w.Stripe.Fee("acct_b", 600, At(2026, 11, 5));
        w.Stripe.Fail.Add("/v2/core/accounts/acct_a");

        await w.Invoices.Run(Now);

        // b は 10・11 月とも出る。a は何も出ない
        await Assert.That(w.Stripe.Invoices.Count(i => i["customer_account"]!.GetValue<string>() == "acct_b" && i["status"]!.GetValue<string>() == "paid")).IsEqualTo(2);
        await Assert.That(w.Stripe.Invoices.Any(i => i["customer_account"]!.GetValue<string>() == "acct_a")).IsFalse();
        // a の 10 月のエラーで、a の 11 月は扱わない (customer の構成を 1 回しか呼ばない)
        await Assert.That(w.Stripe.Count("POST", "/v2/core/accounts/acct_a")).IsEqualTo(1);
        await Assert.That(w.IsDone("2026-09")).IsTrue();
        await Assert.That(w.IsDone("2026-10") || w.IsDone("2026-11")).IsFalse();

        // 直せば次の回で出る
        w.Stripe.Fail.Clear();
        await w.Invoices.Run(Now);
        await Assert.That(w.Stripe.Invoices.Count(i => i["status"]!.GetValue<string>() == "paid")).IsEqualTo(4);
        await Assert.That(w.IsDone("2026-10") && w.IsDone("2026-11")).IsTrue();
    }

    [Test]
    public async Task 手数料を読めなければその月から後は次の回()
    {
        using var w = new World();
        w.Stripe.Fee("acct_a", 300, At(2026, 11, 5));
        w.Stripe.Fail.Add("/v1/application_fees");
        await Assert.That(await w.Invoices.Run(Now)).IsEqualTo(0);
        await Assert.That(w.Done()).IsEqualTo(0);
        await Assert.That(w.Stripe.Invoices).IsEmpty();
    }

    [Test]
    public async Task 店に見せる一覧は店の全部のアカウントの支払い済みの請求書と取り消していないcredit_note()
    {
        using var w = new World();
        // a はアカウントを替えた
        w.P.Exec($"INSERT INTO stripe_account (id, shopId, createdAt) VALUES ('acct_a2', '{w.P.A}', {At(2026, 11, 20) * 1000})");
        w.Stripe.Fee("acct_a", 300, At(2026, 10, 5), "fee_oct");
        w.Stripe.Fee("acct_a2", 500, At(2026, 11, 25));
        w.Stripe.Fee("acct_b", 700, At(2026, 11, 5));
        w.Stripe.Refund("fee_oct", 300, At(2026, 11, 6));
        await w.Invoices.Run(Now);
        w.Stripe.Notes.Add(new JsonObject { ["id"] = "cn_void", ["invoice"] = "in_x", ["customer_account"] = "acct_a", ["status"] = "void", ["total"] = 1, ["created"] = 3 });

        var rows = await w.Invoices.Statements(w.P.A);

        await Assert.That(rows.Count(r => r.Kind == "請求書")).IsEqualTo(2);
        await Assert.That(rows.Where(r => r.Kind == "請求書").Sum(r => r.Amount)).IsEqualTo(800);
        await Assert.That(rows.Single(r => r.Kind == "返還").Amount).IsEqualTo(300);
        await Assert.That(rows.All(r => r.Pdf!.StartsWith("https://", StringComparison.Ordinal))).IsTrue();

        w.Stripe.Fail.Add("/v1/invoices");
        await Assert.That(async () => await w.Invoices.Statements(w.P.A)).Throws<StripeException>();
    }

    [Test]
    public async Task 設定は2つとも入れるか_どちらも入れない()
    {
        await Assert.That(Noren.Data.SaasConfig.ParseFeeInvoice(null, null)).IsNull();
        await Assert.That(Noren.Data.SaasConfig.ParseFeeInvoice("txi_1", "txr_1")).IsEqualTo(("txi_1", "txr_1"));
        await Assert.That(() => Noren.Data.SaasConfig.ParseFeeInvoice("txi_1", null)).Throws<InvalidOperationException>();
        await Assert.That(() => Noren.Data.SaasConfig.ParseFeeInvoice(null, "txr_1")).Throws<InvalidOperationException>();
        await Assert.That(() => Noren.Data.SaasConfig.ParseFeeInvoice("T1234567890123", "txr_1")).Throws<InvalidOperationException>();
        await Assert.That(() => Noren.Data.SaasConfig.ParseFeeInvoice("txi_1", "txr_1 ")).Throws<InvalidOperationException>();
    }
}
