using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>店の独自ドメイン (docs/saas.md の「PR 18」)。偽の Cloudflare と偽の DNS over HTTPS で</summary>
[TestClass]
public class DomainsTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>偽の Cloudflare の Custom Hostnames (名前ごとに 1 つ) と DNS over HTTPS の TXT</summary>
    internal sealed class FakeCloudflare : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, JsonObject> Hostnames { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> Txt { get; } = new(StringComparer.Ordinal);
        public List<string> Calls { get; } = [];
        /// <summary>作ったときの状態</summary>
        public string NewStatus { get; set; } = "active";
        /// <summary>要求を受けたとき、答える前に呼ぶ (その間に起きることを差し込む)</summary>
        public Action<HttpRequestMessage>? OnRequest { get; set; }
        int next;

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(body is JsonNode n ? n.ToJsonString() : System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        static JsonObject Ok(JsonNode? result) => new() { ["success"] = true, ["errors"] = new JsonArray(), ["result"] = result };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
            lock (Calls) Calls.Add($"{request.Method} {uri.AbsolutePath}");
            OnRequest?.Invoke(request);
            if (uri.AbsolutePath == "/dns-query")
            {
                var name = System.Web.HttpUtility.ParseQueryString(uri.Query)["name"]!;
                var answers = new JsonArray();
                foreach (var t in Txt.GetValueOrDefault(name, [])) answers.Add(new JsonObject { ["name"] = name, ["type"] = 16, ["TTL"] = 60, ["data"] = t });
                return Json(new JsonObject { ["Status"] = 0, ["Answer"] = answers });
            }
            if (request.Headers.Authorization?.ToString() != "Bearer cf-token") return Json(new { success = false }, HttpStatusCode.Forbidden);
            const string root = "/client/v4/zones/zone-1/custom_hostnames";
            var id = uri.AbsolutePath.StartsWith(root + "/", StringComparison.Ordinal) ? uri.AbsolutePath[(root.Length + 1)..] : null;
            var byId = id is null ? null : Hostnames.Values.FirstOrDefault(h => h.Str("id") == id);
            switch (request.Method.Method)
            {
                case "GET":
                    var exact = System.Web.HttpUtility.ParseQueryString(uri.Query)["hostname.exact"];
                    return Json(Ok(new JsonArray(Hostnames.Values.Where(h => h.Str("hostname") == exact).Select(h => (JsonNode)h.DeepClone()).ToArray())));
                case "POST":
                    var hostname = body!["hostname"]!.GetValue<string>();
                    if (Hostnames.ContainsKey(hostname)) return Json(new { success = false, errors = new[] { new { code = 1406, message = "Duplicate custom hostname found." } } }, HttpStatusCode.Conflict);
                    var created = new JsonObject
                    {
                        ["id"] = $"ch-{++next}",
                        ["hostname"] = hostname,
                        ["status"] = NewStatus,
                        ["ssl"] = new JsonObject { ["status"] = NewStatus, ["method"] = body["ssl"]!["method"]!.GetValue<string>(), ["type"] = body["ssl"]!["type"]!.GetValue<string>() },
                        ["verification_errors"] = new JsonArray(),
                    };
                    Hostnames[hostname] = created;
                    return Json(Ok(created.DeepClone()));
                case "PATCH" when byId is not null:
                    byId["status"] = "pending";
                    return Json(Ok(byId.DeepClone()));
                case "DELETE" when byId is not null:
                    Hostnames.Remove(byId.Str("hostname")!);
                    return Json(Ok(new JsonObject { ["id"] = id }));
                default:
                    return Json(new { success = false }, HttpStatusCode.NotFound);
            }
        }

        public void Set(string hostname, string status) => Hostnames[hostname]["status"] = status;
    }

    sealed class World : IDisposable
    {
        public AdminLoginTests.Platform P { get; } = new(PlatformTests.Admin);
        public FakeCloudflare Cf { get; } = new();
        public CustomDomains Domains { get; }
        public string Owner { get; }
        public string Staff { get; }

        public World()
        {
            var config = new CustomDomainConfig("cf-token", "zone-1", "shops.saas.test", "https://cf.test/client/v4", "https://dns.test/dns-query");
            Domains = new CustomDomains(P.Shops, new Cloudflare(config, Cf), config, NullLogger<CustomDomains>.Instance);
            Owner = Session("owner", "owner-1");
            Staff = Session("admin", "admin-1");
        }

        string Session(string role, string subject)
        {
            var user = P.Admins.SignedIn(AdminLogin.Google, subject, subject);
            P.Admins.AddMember(P.A, user, role);
            return P.Admins.CreateSession(P.A, user)!;
        }

        public string TokenOf(string hostname) => P.Shops.Domains.Of(P.A).Single(r => r.Hostname == hostname).Token;

        /// <summary>TXT を置き、正式にする</summary>
        public async Task<Admins.Outcome> Canonical(string hostname)
        {
            Cf.Txt[CustomDomains.TxtName(hostname)] = [$"\"{TokenOf(hostname)}\""];
            return (await Domains.MakeCanonical(Owner, P.A, hostname)).Outcome;
        }

        public void Dispose() => P.Dispose();
    }

    [TestMethod]
    public void 設定は3つそろえば開き_一部だけや本番での偽の向き先は起動しない()
    {
        var saas = new SaasConfig("shop.test", "c.db", "s");
        Func<string, string?> Env(params (string, string)[] values) => n => values.FirstOrDefault(v => v.Item1 == n).Item2;
        Assert.IsNull(CustomDomainConfig.From(Env(), saas));
        var full = CustomDomainConfig.From(Env(("CLOUDFLARE_API_TOKEN", "t"), ("CLOUDFLARE_ZONE_ID", "z"), ("CUSTOM_DOMAIN_TARGET", "shops.saas.test")), saas)!;
        Assert.AreEqual(CustomDomainConfig.DefaultApiUrl, full.ApiUrl);
        Assert.Throws<InvalidOperationException>(() => CustomDomainConfig.From(Env(("CLOUDFLARE_API_TOKEN", "t")), saas));
        Assert.Throws<InvalidOperationException>(() => CustomDomainConfig.From(Env(("CLOUDFLARE_API_TOKEN", "t"), ("CLOUDFLARE_ZONE_ID", "z"), ("CUSTOM_DOMAIN_TARGET", "https://x")), saas));
        Assert.Throws<InvalidOperationException>(() => CustomDomainConfig.From(Env(("CLOUDFLARE_API_TOKEN", "t"), ("CLOUDFLARE_ZONE_ID", "z"), ("CUSTOM_DOMAIN_TARGET", "shops.saas.test"), ("DNS_JSON_URL", "http://fake")), saas));
        var local = new SaasConfig("localhost:4176", "c.db", "s");
        Assert.AreEqual("http://fake", CustomDomainConfig.From(Env(("CLOUDFLARE_API_TOKEN", "t"), ("CLOUDFLARE_ZONE_ID", "z"), ("CUSTOM_DOMAIN_TARGET", "shops.saas.test"), ("CLOUDFLARE_API_URL", "http://fake/")), local)!.ApiUrl);
    }

    [TestMethod]
    public void 名前はASCIIの小文字のhostだけ()
    {
        foreach (var ok in new[] { "shop.example.com", "a.b", "xn--eckwd4c7c.example.jp", "1shop.example.com" })
            Assert.IsTrue(Data.Domains.ValidName(ok), ok);
        foreach (var bad in new[] { "example", "ショップ.example.jp", "Shop.example.com", "1.2.3.4", "-a.example.com", "a-.example.com", "a..b", "*.example.com", "a.example.com:443", "_x.example.com", new string('a', 64) + ".com", "" })
            Assert.IsFalse(Data.Domains.ValidName(bad), bad);
        Assert.AreEqual("abcdef", Cloudflare.Unquote("\"abc\" \"def\""));
        Assert.AreEqual("abc", Cloudflare.Unquote("abc"));
        Assert.AreEqual(@"a\b""c", Cloudflare.Unquote(@"""a\\b\""c"""));
    }

    [TestMethod]
    public async Task 足すと行とCloudflareができ_決まりに合わないものは断る()
    {
        using var w = new World();
        Assert.AreEqual(Admins.Outcome.Done, (await w.Domains.Add(w.Owner, w.P.A, " Shop.Example.com ")).Outcome);
        Assert.IsTrue(w.Cf.Hostnames.ContainsKey("shop.example.com"));
        Assert.AreEqual("http", w.Cf.Hostnames["shop.example.com"]["ssl"]!.Str("method"));
        Assert.MatchesRegex("^[0-9a-f]{32}$", w.TokenOf("shop.example.com"));
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'domain.add'"));

        // owner でない・使えない名前・別の店の行
        Assert.AreEqual(Admins.Outcome.Forbidden, (await w.Domains.Add(w.Staff, w.P.A, "x.example.com")).Outcome);
        foreach (var bad in new[] { "a.shop.test", "shop.test", "x.mail.invalid", "shops.saas.test", "ショップ.jp" })
            Assert.AreEqual(Admins.Outcome.Invalid, (await w.Domains.Add(w.Owner, w.P.A, bad)).Outcome, bad);
        var bUser = w.P.Admins.SignedIn(AdminLogin.Google, "b-owner", "");
        w.P.Admins.AddMember(w.P.B, bUser, "owner");
        var (other, message) = await w.Domains.Add(w.P.Admins.CreateSession(w.P.B, bUser), w.P.B, "shop.example.com");
        Assert.AreEqual(Admins.Outcome.Invalid, other);
        Assert.Contains("他の店", message!);

        // 3 つまで。自分の行の足し直しは数えない
        await w.Domains.Add(w.Owner, w.P.A, "two.example.com");
        await w.Domains.Add(w.Owner, w.P.A, "three.example.com");
        Assert.AreEqual(Admins.Outcome.Invalid, (await w.Domains.Add(w.Owner, w.P.A, "four.example.com")).Outcome);
        Assert.AreEqual(Admins.Outcome.Done, (await w.Domains.Add(w.Owner, w.P.A, "two.example.com")).Outcome);
        Assert.AreEqual(3, w.P.Scalar("SELECT COUNT(*) FROM shop_domain"));
    }

    [TestMethod]
    public async Task 足し直すとCloudflareに無ければ作り_残ったものは使い_movedはPATCHする()
    {
        using var w = new World();
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        var id = w.Cf.Hostnames["shop.example.com"].Str("id");
        // 残ったもの (同じ名前) はそのまま使う
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        Assert.AreEqual(id, w.Cf.Hostnames["shop.example.com"].Str("id"));
        // moved は PATCH で確かめ直させる (仕事も同じ)
        w.Cf.Set("shop.example.com", "moved");
        await w.Domains.RefreshAll(TestContext.CancellationToken);
        Assert.AreEqual("pending", w.Cf.Hostnames["shop.example.com"].Str("status"));
        Assert.Contains($"PATCH /client/v4/zones/zone-1/custom_hostnames/{id}", w.Cf.Calls);
        // Cloudflare から消えていれば作り直す
        w.Cf.Hostnames.Clear();
        await w.Domains.RefreshAll(TestContext.CancellationToken);
        Assert.IsTrue(w.Cf.Hostnames.ContainsKey("shop.example.com"));
    }

    [TestMethod]
    public async Task 正式にするにはCloudflareが有効でTXTが合う()
    {
        using var w = new World();
        w.Cf.NewStatus = "pending";
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        var (outcome, message) = await w.Domains.MakeCanonical(w.Owner, w.P.A, "shop.example.com");
        Assert.AreEqual(Admins.Outcome.Invalid, outcome);
        Assert.Contains("有効", message!);

        w.Cf.Set("shop.example.com", "active");
        w.Cf.Hostnames["shop.example.com"]["ssl"]!["status"] = "active";
        // TXT が無い・違う
        (outcome, message) = await w.Domains.MakeCanonical(w.Owner, w.P.A, "shop.example.com");
        Assert.Contains("_noren.shop.example.com", message!);
        w.Cf.Txt["_noren.shop.example.com"] = ["\"other\""];
        Assert.AreEqual(Admins.Outcome.Invalid, (await w.Domains.MakeCanonical(w.Owner, w.P.A, "shop.example.com")).Outcome);
        // owner でない (正式にしてから)
        Assert.AreEqual(Admins.Outcome.Done, await w.Canonical("shop.example.com"));
        Assert.AreEqual("https://shop.example.com", w.P.Shops.OriginOf(w.P.A));
        Assert.AreEqual(Admins.Outcome.Forbidden, (await w.Domains.MakeCanonical(w.Staff, w.P.A, "shop.example.com")).Outcome);
    }

    [TestMethod]
    public async Task 入口は正式なドメインで店を開き_サブドメインと前のドメインは301_確かめていない行は店にしない()
    {
        using var w = new World();
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        await w.Domains.Add(w.Owner, w.P.A, "new.example.com");
        // 確かめていない行は店にならない
        Assert.IsNull(w.P.Shops.Find("shop.example.com", "/").Shop);
        Assert.IsNull(w.P.Shops.Find("shop.example.com", "/").RedirectTo);

        Assert.AreEqual(Admins.Outcome.Done, await w.Canonical("shop.example.com"));
        var shop = w.P.Shops.Find("Shop.Example.com:443", "/").Shop!;
        Assert.AreEqual(w.P.A, shop.Id);
        Assert.AreEqual("https://shop.example.com", shop.Origin);
        Assert.AreEqual("https://shop.example.com", w.P.Shops.ForBackground(w.P.A, "test").Origin);
        Assert.AreEqual("https://shop.example.com/items/x?y=1", w.P.Shops.Find("a.shop.test", "/items/x?y=1").RedirectTo);

        // 替えると前のドメインは新しいドメインへ
        Assert.AreEqual(Admins.Outcome.Done, await w.Canonical("new.example.com"));
        Assert.AreEqual("https://new.example.com/o", w.P.Shops.Find("shop.example.com", "/o").RedirectTo);

        // 外すとサブドメインに戻り、そのドメインは店にならない。古い TXT は次の行に効かない
        Assert.AreEqual(Admins.Outcome.Done, await w.Domains.Remove(w.Owner, w.P.A, "new.example.com"));
        Assert.IsFalse(w.Cf.Hostnames.ContainsKey("new.example.com"));
        Assert.AreEqual("https://a.shop.test", w.P.Shops.OriginOf(w.P.A));
        Assert.IsNull(w.P.Shops.Find("new.example.com", "/").Shop);
        Assert.AreEqual(w.P.A, w.P.Shops.Find("a.shop.test", "/").Shop?.Id);
        var old = w.Cf.Txt["_noren.new.example.com"];
        await w.Domains.Add(w.Owner, w.P.A, "new.example.com");
        Assert.AreSequenceEqual(old, w.Cf.Txt["_noren.new.example.com"], SequenceOrder.InAnyOrder);
        Assert.AreEqual(Admins.Outcome.Invalid, (await w.Domains.MakeCanonical(w.Owner, w.P.A, "new.example.com")).Outcome);
    }

    [TestMethod]
    public async Task 放すとCloudflareと行を消してサブドメインに戻す()
    {
        using var w = new World();
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        await w.Canonical("shop.example.com");
        var user = w.P.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var token = w.P.Shops.Platform.SignIn(w.P.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), bind).Token!;

        Assert.AreEqual(Platform.Outcome.Forbidden, (await w.Domains.Release(null, "shop.example.com")).Outcome);
        Assert.IsTrue(w.Cf.Hostnames.ContainsKey("shop.example.com"));
        Assert.AreEqual(Platform.Outcome.Invalid, (await w.Domains.Release(token, "nothing.example.com")).Outcome);
        Assert.AreEqual(Platform.Outcome.Done, (await w.Domains.Release(token, "Shop.Example.com")).Outcome);
        Assert.IsFalse(w.Cf.Hostnames.ContainsKey("shop.example.com"));
        Assert.AreEqual(0, w.P.Scalar("SELECT COUNT(*) FROM shop_domain"));
        Assert.AreEqual("https://a.shop.test", w.P.Shops.OriginOf(w.P.A));
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.domain.release'"));
    }

    [TestMethod]
    public async Task 放す間に外されて別の店が同じ名前を足したら_その店の行は消さない()
    {
        using var w = new World();
        await w.Domains.Add(w.Owner, w.P.A, "shop.example.com");
        var user = w.P.Admins.SignedIn(AdminLogin.Google, "user-1", "運営");
        var bind = Rand.Token();
        var token = w.P.Shops.Platform.SignIn(w.P.Shops.Platform.IssueTicket(Sessions.Hash(bind), user), bind).Token!;
        // 放す口が Cloudflare を引く間に、A の owner が外し、B が同じ名前を足す
        w.Cf.OnRequest = _ =>
        {
            w.Cf.OnRequest = null;
            w.P.Exec("DELETE FROM shop_domain WHERE hostname = 'shop.example.com'");
            w.P.Exec($"INSERT INTO shop_domain (hostname, shopId, token, createdAt) VALUES ('shop.example.com', '{w.P.B}', 'b-token', 1)");
        };

        Assert.AreEqual(Platform.Outcome.Invalid, (await w.Domains.Release(token, "shop.example.com")).Outcome);
        Assert.AreEqual(w.P.B, w.P.Shops.Domains.ShopOf("shop.example.com"));
        Assert.AreEqual(0, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'platform.domain.release'"));
    }

    [TestMethod]
    public async Task 確かめないまま期限を過ぎた行は正式にも足し直しもできず_仕事がCloudflareと行を消す()
    {
        using var w = new World();
        await w.Domains.Add(w.Owner, w.P.A, "old.example.com");
        await w.Domains.Add(w.Owner, w.P.A, "kept.example.com");
        await w.Canonical("kept.example.com");
        await w.Domains.Add(w.Owner, w.P.A, "new.example.com");
        var row = w.P.Shops.Domains.Of(w.P.A).Single(r => r.Hostname == "new.example.com");
        Assert.IsFalse(w.Domains.Expired(row));
        Assert.AreEqual(row.CreatedAt + (long)TimeSpan.FromDays(7).TotalMilliseconds, w.Domains.Deadline(row));
        // 7 日より前に足したことにする (確かめた行も)
        w.P.Exec($"UPDATE shop_domain SET createdAt = createdAt - {(long)TimeSpan.FromDays(7).TotalMilliseconds + 1} WHERE hostname IN ('old.example.com', 'kept.example.com')");
        var old = w.P.Shops.Domains.Of(w.P.A).Single(r => r.Hostname == "old.example.com");
        Assert.IsTrue(w.Domains.Expired(old));
        Assert.IsNull(w.Domains.Deadline(w.P.Shops.Domains.Of(w.P.A).Single(r => r.Hostname == "kept.example.com")));

        // 正式にも、足し直し (確かめ直す) もできず、期限は延びない。Cloudflare にも触れない
        w.Cf.Txt[CustomDomains.TxtName("old.example.com")] = [w.TokenOf("old.example.com")];
        var calls = w.Cf.Calls.Count;
        var (outcome, message) = await w.Domains.MakeCanonical(w.Owner, w.P.A, "old.example.com");
        Assert.AreEqual(Admins.Outcome.Invalid, outcome);
        Assert.AreEqual(Data.Domains.ExpiredMessage, message);
        (outcome, message) = await w.Domains.Add(w.Owner, w.P.A, "Old.example.com");
        Assert.AreEqual(Admins.Outcome.Invalid, outcome);
        Assert.AreEqual(Data.Domains.ExpiredMessage, message);
        Assert.AreEqual(calls, w.Cf.Calls.Count);
        Assert.IsTrue(w.Domains.Expired(w.P.Shops.Domains.Of(w.P.A).Single(r => r.Hostname == "old.example.com")));

        // 仕事は期限切れの行を Cloudflare と行から消し (audit は人無し)、確かめた行と期限の内の行は残す
        await w.Domains.RefreshAll(TestContext.CancellationToken);
        Assert.AreSequenceEqual(new[] { "kept.example.com", "new.example.com" }, w.P.Shops.Domains.Of(w.P.A).Select(r => r.Hostname), SequenceOrder.InAnyOrder);
        Assert.AreSequenceEqual(new[] { "kept.example.com", "new.example.com" }, w.Cf.Hostnames.Keys, SequenceOrder.InAnyOrder);
        Assert.AreEqual(1, w.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'domain.expire' AND userId IS NULL"));
        Assert.AreEqual("https://kept.example.com", w.P.Shops.OriginOf(w.P.A));

        // 足し直すと新しい行 (新しい TXT の値) で続けられる
        var oldToken = w.Cf.Txt[CustomDomains.TxtName("old.example.com")][0];
        await w.Domains.Add(w.Owner, w.P.A, "old.example.com");
        Assert.AreNotEqual(oldToken, w.TokenOf("old.example.com"));
        Assert.AreEqual(Admins.Outcome.Done, await w.Canonical("old.example.com"));
    }

    [TestMethod]
    public void 手元のドメインのoriginはSAAS_BASE_DOMAINのportを付ける()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        var shops = Shops.Open(new SaasConfig("localhost:4176", Path.Combine(dir, "control.db"), Path.Combine(dir, "shops")), NullLogger<Shops>.Instance);
        Assert.AreEqual("http://shop.e2e.test:4176", shops.Origin("a", "shop.e2e.test"));
        Assert.AreEqual("http://a.localhost:4176", shops.Origin("a", null));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(dir, recursive: true);
    }
}
