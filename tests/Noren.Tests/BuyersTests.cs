using Noren.Data;
using Noren.Domain;

namespace Noren.Tests;

/// <summary>買う人のメールのログイン (Data/Buyers.cs、docs/saas.md の「PR 6」)。</summary>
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

    [Test]
    [Arguments(" Taro@Example.COM ", "taro@example.com")]
    [Arguments("victim@gmaİl.com", null)]
    [Arguments("a@b", null)]
    [Arguments("a@@b.c", null)]
    [Arguments("a b@c.d", null)]
    [Arguments("", null)]
    public async Task アドレスはASCIIだけを受けて小文字にする(string input, string? expected) =>
        await Assert.That(Buyers.Normalize(input)).IsEqualTo(expected);

    [Test]
    public async Task 頼んだブラウザのリンクでだけ入れて_二度は使えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        await Assert.That(s.Send).IsTrue();
        await Assert.That(t.Buyers.VerifyLink(s.Link, null).Result).IsEqualTo(Buyers.LinkResult.OtherBrowser);
        await Assert.That(t.Buyers.VerifyLink(s.Link, "other").Result).IsEqualTo(Buyers.LinkResult.OtherBrowser);
        await Assert.That(t.Buyers.VerifyLink(s.Link, s.Bind)).IsEqualTo((Buyers.LinkResult.Ok, new Buyers.Verified("a@example.com", null)));
        await Assert.That(t.Buyers.VerifyLink(s.Link, s.Bind).Result).IsEqualTo(Buyers.LinkResult.Invalid);
        // リンクで使った確認のコードも使えない
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code).Result).IsEqualTo(Buyers.CodeResult.Invalid);
    }

    [Test]
    public async Task 期限の切れた確認は使えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        t.Exec("UPDATE login_challenge SET expiresAt = 1");
        await Assert.That(t.Buyers.VerifyLink(s.Link, s.Bind).Result).IsEqualTo(Buyers.LinkResult.Invalid);
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code).Result).IsEqualTo(Buyers.CodeResult.Invalid);
    }

    [Test]
    public async Task コードは頼んだブラウザの確認にだけ試せて_合っていれば数えない()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        await Assert.That(t.Buyers.VerifyCode("other", s.Code).Result).IsEqualTo(Buyers.CodeResult.Invalid);
        await Assert.That(t.Buyers.VerifyCode(s.Bind, "000000x").Result).IsEqualTo(Buyers.CodeResult.Wrong);
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code)).IsEqualTo((Buyers.CodeResult.Ok, new Buyers.Verified("a@example.com", null)));
        await Assert.That(t.Scalar("SELECT failures FROM login_challenge")).IsEqualTo(1);
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code).Result).IsEqualTo(Buyers.CodeResult.Invalid);
    }

    static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    [Test]
    public async Task コードは1つの確認で5回まで_同時に送っても()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null);
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => t.Buyers.VerifyCode(s.Bind, Wrong(s.Code)).Result)));
        await Assert.That(results.Count(r => r == Buyers.CodeResult.Wrong)).IsEqualTo(5);
        await Assert.That(results.Count(r => r == Buyers.CodeResult.Locked)).IsEqualTo(15);
        // 正しいコードでも、もう受けない (リンクは使える)
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code).Result).IsEqualTo(Buyers.CodeResult.Locked);
        await Assert.That(t.Buyers.VerifyLink(s.Link, s.Bind).Result).IsEqualTo(Buyers.LinkResult.Ok);
    }

    [Test]
    public async Task アドレスの24時間のまちがいは送り直しても10回まで()
    {
        using var t = new Control();
        var tried = 0;
        for (var i = 0; i < 3; i++)
        {
            var s = t.Buyers.Start("a@example.com", null);
            for (var j = 0; j < 5; j++)
                if (t.Buyers.VerifyCode(s.Bind, Wrong(s.Code)).Result == Buyers.CodeResult.Wrong) tried++;
        }
        await Assert.That(tried).IsEqualTo(10);
        // 別のアドレスは数えない
        var other = t.Buyers.Start("b@example.com", null);
        await Assert.That(t.Buyers.VerifyCode(other.Bind, other.Code).Result).IsEqualTo(Buyers.CodeResult.Ok);
    }

    [Test]
    public async Task アドレスへは1時間5通まで_超えても前の確認は使える()
    {
        using var t = new Control();
        Buyers.Started last = null!;
        for (var i = 0; i < 5; i++)
        {
            last = t.Buyers.Start("a@example.com", null);
            await Assert.That(last.Send).IsTrue();
        }
        var over = t.Buyers.Start("A@example.com".ToLowerInvariant(), null);
        await Assert.That(over.Send).IsFalse();
        await Assert.That(over.Bind).IsNull();
        await Assert.That(t.Scalar("SELECT COUNT(*) FROM login_challenge")).IsEqualTo(5);
        await Assert.That(t.Buyers.VerifyCode(last.Bind, last.Code).Result).IsEqualTo(Buyers.CodeResult.Ok);
    }

    [Test]
    public async Task アドレスへは24時間で10通まで()
    {
        using var t = new Control();
        for (var i = 0; i < 10; i++)
        {
            await Assert.That(t.Buyers.Start("a@example.com", null).Send).IsTrue();
            // 1 時間の上限に当たらないように、送った分を 1 時間前にずらす
            t.Exec("UPDATE login_challenge SET createdAt = createdAt - 3600001");
        }
        await Assert.That(t.Buyers.Start("a@example.com", null).Send).IsFalse();
    }

    [Test]
    public async Task 他人が同じアドレスで頼んでも_前の確認は生きる()
    {
        using var t = new Control();
        var mine = t.Buyers.Start("a@example.com", null);
        var other = t.Buyers.Start("a@example.com", null);
        // 同じブラウザで送り直せばクッキーが替わるので、前の確認は (クッキーが合わず) 使えない
        await Assert.That(t.Buyers.VerifyLink(mine.Link, other.Bind).Result).IsEqualTo(Buyers.LinkResult.OtherBrowser);
        await Assert.That(t.Buyers.VerifyCode(mine.Bind, mine.Code).Result).IsEqualTo(Buyers.CodeResult.Ok);
        await Assert.That(t.Buyers.VerifyLink(other.Link, other.Bind).Result).IsEqualTo(Buyers.LinkResult.Ok);
    }

    [Test]
    public async Task IPの上限はIPがあるときだけ_店全体は1時間100通()
    {
        using var t = new Control();
        for (var i = 0; i < 20; i++) await Assert.That(t.Buyers.Start($"ip{i}@example.com", "203.0.113.1").Send).IsTrue();
        await Assert.That(t.Buyers.Start("ip-over@example.com", "203.0.113.1").Send).IsFalse();
        await Assert.That(t.Buyers.Start("ip-other@example.com", "203.0.113.2").Send).IsTrue();
        for (var i = 0; i < 79; i++) await Assert.That(t.Buyers.Start($"n{i}@example.com", null).Send).IsTrue();
        await Assert.That(t.Buyers.Start("over@example.com", null).Send).IsFalse();
        // 1 時間たてば送れる
        t.Exec("UPDATE login_challenge SET createdAt = createdAt - 3600001");
        await Assert.That(t.Buyers.Start("later@example.com", null).Send).IsTrue();
    }

    [Test]
    public async Task 控えはその店でだけ引けて_DBにはハッシュだけ()
    {
        using var t = new Control();
        var token = t.Buyers.SignIn("a@example.com", "default");
        await Assert.That(t.Buyers.Find(token, "default")?.Email).IsEqualTo("a@example.com");
        await Assert.That(t.Buyers.Find(token, "other")).IsNull();
        await Assert.That(t.Buyers.Find("nope", "default")).IsNull();
        await Assert.That(t.Scalar("SELECT COUNT(*) FROM session WHERE tokenHash = @token", Sql.Args(new { token }))).IsEqualTo(0);
        // 2 度目のログインは同じ買う人
        var again = t.Buyers.SignIn("a@example.com", "default");
        await Assert.That(t.Buyers.Find(again, "default")?.Id).IsEqualTo(t.Buyers.Find(token, "default")?.Id);
        t.Buyers.SignOut(token);
        await Assert.That(t.Buyers.Find(token, "default")).IsNull();
        t.Exec("UPDATE session SET expiresAt = 1");
        await Assert.That(t.Buyers.Find(again, "default")).IsNull();
    }

    [Test]
    public async Task 買う人の控えは管理者の控えとして通らない()
    {
        using var t = new Control();
        var token = t.Buyers.SignIn("a@example.com", "default");
        await Assert.That(new Sessions(t.F.Db).Find(token)).IsNull();
        var admin = new Sessions(t.F.Db).Create("u", "n", "admin");
        await Assert.That(t.Buyers.Find(admin.Id, "default")).IsNull();
    }

    [Test]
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
        await Assert.That(Join.Of(o.ForBuyer("a@example.com", []).Select(x => x.Id))).IsEqualTo(mine.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // ここから PR 7 (買う人の OIDC とアドレスをつなぐ)

    [Test]
    public async Task OIDCは同じissuerとsubなら同じ人で_別のissuerなら別の人()
    {
        using var t = new Control();
        var a = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var again = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var other = t.Buyers.Find(t.Buyers.SignInOidc("https://other.test", "u1", "default"), "default")!;
        await Assert.That(again.Id).IsEqualTo(a.Id);
        await Assert.That(other.Id).IsNotEqualTo(a.Id);
        // アドレスは持たない (IdP のアドレスは読まない)
        await Assert.That(a.Email).IsNull();
        await Assert.That(a.Key.Length).IsGreaterThanOrEqualTo(32);
    }

    [Test]
    public async Task アドレスの無い人にアドレスをつなぐ_いればまとめる()
    {
        using var t = new Control();
        var mailOnly = t.Buyers.Find(t.Buyers.SignIn("b@example.com", "default"), "default")!;
        var first = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u1", "default"), "default")!;
        var second = t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u2", "default"), "default")!;

        // いなければ、その人にアドレスを書く
        var linked = t.Buyers.Find(t.Buyers.Link(first.Id, "a@example.com", "default"), "default")!;
        await Assert.That(linked.Id).IsEqualTo(first.Id);
        await Assert.That(linked.Email).IsEqualTo("a@example.com");
        await Assert.That(t.Buyers.Find(t.Buyers.SignIn("a@example.com", "default"), "default")!.Id).IsEqualTo(first.Id);
        // つないだアドレスは替えない
        await Assert.That(t.Buyers.Link(first.Id, "c@example.com", "default")).IsNull();

        // いれば、そちらへまとめる (消さない)。OIDC でもまとめ先になり、注文の key は両方
        var merged = t.Buyers.Find(t.Buyers.Link(second.Id, "b@example.com", "default"), "default")!;
        await Assert.That(merged.Id).IsEqualTo(mailOnly.Id);
        await Assert.That(Join.Of(merged.Keys.Order())).IsEqualTo(Join.Of(new[] { mailOnly.Key, second.Key }.Order()));
        await Assert.That(t.Buyers.Find(t.Buyers.SignInOidc("https://idp.test", "u2", "default"), "default")!.Id).IsEqualTo(mailOnly.Id);
    }

    [Test]
    public async Task まとめた人の古い控えはまとめ先になり_つなぎ直せない()
    {
        using var t = new Control();
        t.Buyers.SignIn("b@example.com", "default");
        var oldToken = t.Buyers.SignInOidc("https://idp.test", "u1", "default");
        var before = t.Buyers.Find(oldToken, "default")!;
        await Assert.That(Buyers.CanLink(before)).IsTrue();
        t.Buyers.Link(before.Id, "b@example.com", "default");
        var after = t.Buyers.Find(oldToken, "default")!;
        await Assert.That(after.Email).IsEqualTo("b@example.com");
        await Assert.That(Buyers.CanLink(after)).IsFalse();
        await Assert.That(t.Buyers.Link(before.Id, "c@example.com", "default")).IsNull();
    }

    [Test]
    public async Task つなげるのはOIDCから10分のうちだけ()
    {
        using var t = new Control();
        var token = t.Buyers.SignInOidc("https://idp.test", "u1", "default");
        await Assert.That(Buyers.CanLink(t.Buyers.Find(token, "default")!)).IsTrue();
        t.Exec("UPDATE session SET createdAt = createdAt - 600001");
        await Assert.That(Buyers.CanLink(t.Buyers.Find(token, "default")!)).IsFalse();
        // アドレスのある人はつながない
        await Assert.That(Buyers.CanLink(t.Buyers.Find(t.Buyers.SignIn("a@example.com", "default"), "default")!)).IsFalse();
    }

    [Test]
    public async Task 確認につなぐ人を書き_通ったら返す()
    {
        using var t = new Control();
        var s = t.Buyers.Start("a@example.com", null, 42);
        await Assert.That(t.Buyers.VerifyCode(s.Bind, s.Code).Verified).IsEqualTo(new Buyers.Verified("a@example.com", 42));
    }

    [Test]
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
        await Assert.That(Join.Of(o.ForBuyer(null, ["k-mine"]).Select(x => x.Id).Order())).IsEqualTo(Join.Of(new[] { mine.Id, old.Id }.Order()));
    }

    [Test]
    public async Task 版2のDBに前の版の書き方でbuyerを作れてkeyが入る()
    {
        using var t = new Control();
        t.Exec("INSERT INTO buyer (email, createdAt) VALUES ('old@example.com', 1) ON CONFLICT(email) DO NOTHING");
        await Assert.That(t.Scalar("SELECT length(key) FROM buyer WHERE email = 'old@example.com'")).IsEqualTo(32);
    }

    [Test]
    public async Task 版1のbuyerは版2でも残る()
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
        await Assert.That(d.ExecuteScalar<long>("SELECT COUNT(*) FROM buyer WHERE email = 'a@example.com' AND length(key) = 32")).IsEqualTo(1);
    }
}
