using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>買う人のメールのログイン (Data/Buyers.cs、docs/saas.md の「PR 6」)。</summary>
[TestClass]
public class BuyersTests
{
    sealed class Control : IDisposable
    {
        public Fixture F { get; } = new();
        public Db Db { get; }
        public Buyers Buyers { get; }

        public Control()
        {
            Db = new Db(Path.Combine(F.Dir, "control.db"), Migrations.Control);
            Buyers = new Buyers(Db);
        }

        public long Scalar(string sql, Sql.SqlArgs? args = null)
        {
            using var c = Db.Open();
            return c.ExecuteScalar<long>(sql, args);
        }

        public void Exec(string sql, Sql.SqlArgs? args = null)
        {
            using var c = Db.Open();
            c.Execute(sql, args);
        }

        public void Dispose() => F.Dispose();
    }

    [TestMethod]
    [DataRow(" Taro@Example.COM ", "taro@example.com")]
    [DataRow("victim@gmaİl.com", null)]
    [DataRow("a@b", null)]
    [DataRow("a@@b.c", null)]
    [DataRow("a b@c.d", null)]
    [DataRow("", null)]
    public async Task アドレスはASCIIだけを受けて小文字にする(string input, string? expected) =>
        Assert.AreEqual(expected, Buyers.Normalize(input));

    [TestMethod]
    public void 頼んだブラウザのリンクでだけ入れて_二度は使えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        Assert.IsTrue(s.Send);
        Assert.AreEqual(Buyers.LinkResult.OtherBrowser, t.Buyers.VerifyLink(s.Link, null).Result);
        Assert.AreEqual(Buyers.LinkResult.OtherBrowser, t.Buyers.VerifyLink(s.Link, "other").Result);
        Assert.AreEqual((Buyers.LinkResult.Ok, new Buyers.Verified("a@example.com", null)), t.Buyers.VerifyLink(s.Link, s.Bind));
        Assert.AreEqual(Buyers.LinkResult.Invalid, t.Buyers.VerifyLink(s.Link, s.Bind).Result);
        // リンクで使った確認のコードも使えない
        Assert.AreEqual(Buyers.CodeResult.Invalid, t.Buyers.VerifyCode(s.Bind, s.Code).Result);
    }

    [TestMethod]
    public void 期限の切れた確認は使えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        t.Exec("UPDATE login_challenge SET expiresAt = 1");
        Assert.AreEqual(Buyers.LinkResult.Invalid, t.Buyers.VerifyLink(s.Link, s.Bind).Result);
        Assert.AreEqual(Buyers.CodeResult.Invalid, t.Buyers.VerifyCode(s.Bind, s.Code).Result);
    }

    [TestMethod]
    public void コードは頼んだブラウザの確認にだけ試せて_合っていれば数えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        Assert.AreEqual(Buyers.CodeResult.Invalid, t.Buyers.VerifyCode("other", s.Code).Result);
        Assert.AreEqual(Buyers.CodeResult.Wrong, t.Buyers.VerifyCode(s.Bind, "000000x").Result);
        Assert.AreEqual((Buyers.CodeResult.Ok, new Buyers.Verified("a@example.com", null)), t.Buyers.VerifyCode(s.Bind, s.Code));
        Assert.AreEqual(1, t.Scalar("SELECT failures FROM login_challenge"));
        Assert.AreEqual(Buyers.CodeResult.Invalid, t.Buyers.VerifyCode(s.Bind, s.Code).Result);
    }

    static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    [TestMethod]
    public async Task コードは1つの確認で5回まで_同時に送っても()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => t.Buyers.VerifyCode(s.Bind, Wrong(s.Code)).Result)));
        Assert.AreEqual(5, results.Count(r => r == Buyers.CodeResult.Wrong));
        Assert.AreEqual(15, results.Count(r => r == Buyers.CodeResult.Locked));
        // 正しいコードでも、もう受けない (リンクは使える)
        Assert.AreEqual(Buyers.CodeResult.Locked, t.Buyers.VerifyCode(s.Bind, s.Code).Result);
        Assert.AreEqual(Buyers.LinkResult.Ok, t.Buyers.VerifyLink(s.Link, s.Bind).Result);
    }

    [TestMethod]
    public void アドレスの24時間のまちがいは送り直しても10回まで()
    {
        using var t = new Control();
        var tried = 0;
        for (var i = 0; i < 3; i++)
        {
            var s = t.Buyers.Start("a@example.com", null);
            for (var j = 0; j < 5; j++)
                if (t.Buyers.VerifyCode(s.Bind, Wrong(s.Code)).Result == Buyers.CodeResult.Wrong) tried++;
        }
        Assert.AreEqual(10, tried);
        // 別のアドレスは数えない
        var other = t.Buyers.Start("b@example.com", null);
        Assert.AreEqual(Buyers.CodeResult.Ok, t.Buyers.VerifyCode(other.Bind, other.Code).Result);
    }

    [TestMethod]
    public void アドレスへは1時間5通まで_超えても前の確認は使える()
    {
        using var t = new Control();
        Buyers.Started last = null!;
        for (var i = 0; i < 5; i++)
        {
            last = t.Buyers.Start("a@example.com", null);
            Assert.IsTrue(last.Send);
        }
        var over = t.Buyers.Start("A@example.com".ToLowerInvariant(), null);
        Assert.IsFalse(over.Send);
        Assert.IsNull(over.Bind);
        Assert.AreEqual(5, t.Scalar("SELECT COUNT(*) FROM login_challenge"));
        Assert.AreEqual(Buyers.CodeResult.Ok, t.Buyers.VerifyCode(last.Bind, last.Code).Result);
    }

    [TestMethod]
    public void アドレスへは24時間で10通まで()
    {
        using var t = new Control();
        for (var i = 0; i < 10; i++)
        {
            Assert.IsTrue(t.Buyers.Start("a@example.com", null).Send);
            // 1 時間の上限に当たらないように、送った分を 1 時間前にずらす
            t.Exec("UPDATE login_challenge SET createdAt = createdAt - 3600001");
        }
        Assert.IsFalse(t.Buyers.Start("a@example.com", null).Send);
    }

    [TestMethod]
    public void 他人が同じアドレスで頼んでも_前の確認は生きる()
    {
        using var t = new Control();
        var mine = t.Buyers.Start("a@example.com", null);
        var other = t.Buyers.Start("a@example.com", null);
        // 同じブラウザで送り直せばクッキーが替わるので、前の確認は (クッキーが合わず) 使えない
        Assert.AreEqual(Buyers.LinkResult.OtherBrowser, t.Buyers.VerifyLink(mine.Link, other.Bind).Result);
        Assert.AreEqual(Buyers.CodeResult.Ok, t.Buyers.VerifyCode(mine.Bind, mine.Code).Result);
        Assert.AreEqual(Buyers.LinkResult.Ok, t.Buyers.VerifyLink(other.Link, other.Bind).Result);
    }

    [TestMethod]
    public void IPの上限はIPがあるときだけ_店全体は1時間100通()
    {
        using var t = new Control();
        for (var i = 0; i < 20; i++) Assert.IsTrue(t.Buyers.Start($"ip{i}@example.com", "203.0.113.1").Send);
        Assert.IsFalse(t.Buyers.Start("ip-over@example.com", "203.0.113.1").Send);
        Assert.IsTrue(t.Buyers.Start("ip-other@example.com", "203.0.113.2").Send);
        for (var i = 0; i < 79; i++) Assert.IsTrue(t.Buyers.Start($"n{i}@example.com", null).Send);
        Assert.IsFalse(t.Buyers.Start("over@example.com", null).Send);
        // 1 時間たてば送れる
        t.Exec("UPDATE login_challenge SET createdAt = createdAt - 3600001");
        Assert.IsTrue(t.Buyers.Start("later@example.com", null).Send);
    }

    [TestMethod]
    public void 控えはその店でだけ引けて_DBにはハッシュだけ()
    {
        using var t = new Control();
        var token = t.Buyers.SignIn("a@example.com", "default");
        Assert.AreEqual("a@example.com", t.Buyers.Find(token, "default")?.Email);
        Assert.IsNull(t.Buyers.Find(token, "other"));
        Assert.IsNull(t.Buyers.Find("nope", "default"));
        Assert.AreEqual(0, t.Scalar("SELECT COUNT(*) FROM session WHERE tokenHash = @token", Sql.Args(new { token })));
        // 2 度目のログインは同じ買う人
        var again = t.Buyers.SignIn("a@example.com", "default");
        Assert.AreEqual(t.Buyers.Find(token, "default")?.Id, t.Buyers.Find(again, "default")?.Id);
        t.Buyers.SignOut(token);
        Assert.IsNull(t.Buyers.Find(token, "default"));
        t.Exec("UPDATE session SET expiresAt = 1");
        Assert.IsNull(t.Buyers.Find(again, "default"));
    }

    [TestMethod]
    public void 買う人の控えは管理者の控えとして通らない()
    {
        using var t = new Control();
        var token = t.Buyers.SignIn("a@example.com", "default");
        Assert.IsNull(new Sessions(t.F.Db).Find(token));
        var admin = new Sessions(t.F.Db).Create("u", "n", "admin");
        Assert.IsNull(t.Buyers.Find(admin.Id, "default"));
    }

    [TestMethod]
    public async Task 一覧は同じアドレスの1年以内の注文だけで_決済前は出さない()
    {
        using var t = new Control();
        var o = t.F.Orders;
        var p = await t.F.ReadyProduct();
        Order Make(string email, string status)
        {
            var order = o.Create(new Orders.NewOrder { Channel = Channel.Online, Method = "card", Status = status, Email = email, Items = [new Orders.NewItem(p.Slug, p.Name, p.Kind, null, null, p.Price, 1)] });
            return order;
        }
        var mine = Make("A@Example.com", Status.Paid);
        Make("a@example.com", Status.Open);
        Make("b@example.com", Status.Paid);
        var old = Make("a@example.com", Status.Paid);
        using (var c = t.F.Db.Open()) c.Execute("UPDATE purchase SET createdAt = 1 WHERE id = @id", new { id = old.Id });
        Assert.AreEqual(mine.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Join.Of(o.ForBuyer("a@example.com", []).Select(x => x.Id)));
    }

    // ここから PR 7 (買う人の OIDC とアドレスをつなぐ)

    [TestMethod]
    public void OIDCは同じissuerとsubなら同じ人で_別のissuerなら別の人()
    {
        using var t = new Control();
        var a = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var again = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var other = t.Buyers.Find(t.Buyers.SignInOidc("https://other.test", "u1", "default"), "default")!;
        Assert.AreEqual(a.Id, again.Id);
        Assert.AreNotEqual(a.Id, other.Id);
        // アドレスは持たない (IdP のアドレスは読まない)
        Assert.IsNull(a.Email);
        Assert.IsGreaterThanOrEqualTo(32, a.Key.Length);
    }

    [TestMethod]
    public void アドレスの無い人にアドレスをつなぐ_いればまとめる()
    {
        using var t = new Control();
        var mailOnly = t.Buyers.Find(t.Buyers.SignIn("b@example.com", "default"), "default")!;
        var first = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var second = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u2", "default"), "default")!;

        // いなければ、その人にアドレスを書く
        var linked = t.Buyers.Find(t.Buyers.Link(first.Id, "a@example.com", "default"), "default")!;
        Assert.AreEqual(first.Id, linked.Id);
        Assert.AreEqual("a@example.com", linked.Email);
        Assert.AreEqual(first.Id, t.Buyers.Find(t.Buyers.SignIn("a@example.com", "default"), "default")!.Id);
        // つないだアドレスは替えない
        Assert.IsNull(t.Buyers.Link(first.Id, "c@example.com", "default"));

        // いれば、そちらへまとめる (消さない)。OIDC でもまとめ先になり、注文の key は両方
        var merged = t.Buyers.Find(t.Buyers.Link(second.Id, "b@example.com", "default"), "default")!;
        Assert.AreEqual(mailOnly.Id, merged.Id);
        Assert.AreEqual(Join.Of(new[] { mailOnly.Key, second.Key }.Order()), Join.Of(merged.Keys.Order()));
        Assert.AreEqual(mailOnly.Id, t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u2", "default"), "default")!.Id);
    }

    [TestMethod]
    public void まとめた人の古い控えはまとめ先になり_つなぎ直せない()
    {
        using var t = new Control();
        t.Buyers.SignIn("b@example.com", "default");
        var oldToken = t.Buyers.SignInOidc("https://idp.test", "u1", "default");
        var before = t.Buyers.Find(oldToken, "default")!;
        Assert.IsTrue(Buyers.CanLink(before));
        t.Buyers.Link(before.Id, "b@example.com", "default");
        var after = t.Buyers.Find(oldToken, "default")!;
        Assert.AreEqual("b@example.com", after.Email);
        Assert.IsFalse(Buyers.CanLink(after));
        Assert.IsNull(t.Buyers.Link(before.Id, "c@example.com", "default"));
    }

    [TestMethod]
    public void つなげるのはOIDCから10分のうちだけ()
    {
        using var t = new Control();
        var token = t.Buyers.SignInOidc("https://idp.test", "u1", "default");
        Assert.IsTrue(Buyers.CanLink(t.Buyers.Find(token, "default")!));
        t.Exec("UPDATE session SET createdAt = createdAt - 600001");
        Assert.IsFalse(Buyers.CanLink(t.Buyers.Find(token, "default")!));
        // アドレスのある人はつながない
        Assert.IsFalse(Buyers.CanLink(t.Buyers.Find(t.Buyers.SignIn("a@example.com", "default"), "default")!));
    }

    [TestMethod]
    public void 確認につなぐ人を書き_通ったら返す()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null, 42);
        Assert.AreEqual(new Buyers.Verified("a@example.com", 42), t.Buyers.VerifyCode(s.Bind, s.Code).Verified);
    }

    [TestMethod]
    public async Task 一覧はkeyの注文も出し_他人のkeyの注文は出さない()
    {
        using var t = new Control();
        var o = t.F.Orders;
        var p = await t.F.ReadyProduct();
        Order Make(string? email, string key) =>
            o.Create(new Orders.NewOrder { Channel = Channel.Online, Method = "card", Status = Status.Paid, Email = email, BuyerKey = key, Items = [new Orders.NewItem(p.Slug, p.Name, p.Kind, null, null, p.Price, 1)] });
        var mine = Make("other-address@example.com", "k-mine");
        Make("x@example.com", "k-other");
        var old = Make("y@example.com", "k-mine");
        // key で結んだ注文は 1 年で切らない
        using (var c = t.F.Db.Open()) c.Execute("UPDATE purchase SET createdAt = 1 WHERE id = @id", new { id = old.Id });
        Assert.AreEqual(Join.Of(new[] { mine.Id, old.Id }.Order()), Join.Of(o.ForBuyer(null, ["k-mine"]).Select(x => x.Id).Order()));
    }

    [TestMethod]
    public void 版2のDBに前の版の書き方でbuyerを作れてkeyが入る()
    {
        using var t = new Control();
        t.Exec("INSERT INTO buyer (email, createdAt) VALUES ('old@example.com', 1) ON CONFLICT(email) DO NOTHING");
        Assert.AreEqual(32, t.Scalar("SELECT length(key) FROM buyer WHERE email = 'old@example.com'"));
    }

    [TestMethod]
    public void 版1のbuyerは版2でも残る()
    {
        using var f = new Fixture();
        var path = Path.Combine(f.Dir, "c.db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Foreign Keys=True"))
        {
            c.Open();
            Migrations.Run(c, Migrations.Control.Take(1).ToList());
            c.Execute("INSERT INTO buyer (email, createdAt) VALUES ('a@example.com', 1)");
        }
        var db = new Db(path, Migrations.Control);
        using var d = db.Open();
        Assert.AreEqual(1, d.ExecuteScalar<long>("SELECT COUNT(*) FROM buyer WHERE email = 'a@example.com' AND length(key) = 32"));
    }
}
