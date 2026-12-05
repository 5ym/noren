using System.Net;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>saas の招待・メンバーの画面の書き込み・管理者の控えの 12 時間・操作の記録 (docs/saas.md の「PR 12a」)</summary>
public class MembersTests
{
    const string Base = "shop.test";
    static readonly long Hour = (long)TimeSpan.FromHours(1).TotalMilliseconds;

    static (long User, string Token) Owner(AdminLoginTests.Platform p, string shop, string subject = "owner-1")
    {
        var user = p.Admins.SignedIn(AdminLogin.Google, subject, "オーナー");
        p.Admins.AddMember(shop, user, "owner");
        return (user, p.Admins.CreateSession(shop, user)!);
    }

    // ---- 控えの 12 時間 ----

    [Test]
    public async Task 管理者の控えは作って12時間で通らない_上げる前の7日の控えも()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, token) = Owner(p, p.A);
        await Assert.That(p.Admins.Find(token, p.A)!.Owner).IsTrue();
        p.Exec($"UPDATE session SET createdAt = createdAt - {12 * Hour + 1}");
        await Assert.That(p.Admins.Find(token, p.A)).IsNull();

        // 上げる前に 7 日で作った控え (expiresAt は先でも、createdAt から 12 時間で切れる)
        var (_, old) = Owner(p, p.A, "owner-2");
        p.Exec($"UPDATE session SET expiresAt = createdAt + {7 * 24 * Hour}, createdAt = createdAt - {13 * Hour} WHERE expiresAt > 0");
        await Assert.That(p.Admins.Find(old, p.A)).IsNull();
        // 切れた控えでは書けない
        await Assert.That(p.Admins.CreateInvite(old, p.A, "x@example.com", "staff").Outcome).IsEqualTo(Admins.Outcome.Forbidden);
    }

    // ---- メンバーの画面の書き込み ----

    [Test]
    public async Task 書き込みはオーナーだけで_別の店の行には届かず_断ったものは何も書かない()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, owner) = Owner(p, p.A);
        var admin = p.Admins.SignedIn(AdminLogin.Google, "admin-1", "管理者");
        p.Admins.AddMember(p.A, admin, "admin");
        var adminToken = p.Admins.CreateSession(p.A, admin)!;
        await Assert.That(p.Admins.Find(adminToken, p.A)!.Owner).IsFalse();
        await Assert.That(p.Admins.CreateInvite(adminToken, p.A, "x@example.com", "staff").Outcome).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Admins.SetRole(adminToken, p.A, admin, "owner")).IsEqualTo(Admins.Outcome.Forbidden);
        // a のオーナーの控えで b に書けない
        await Assert.That(p.Admins.CreateInvite(owner, p.B, "x@example.com", "staff").Outcome).IsEqualTo(Admins.Outcome.Forbidden);
        // b の招待・b のメンバーには a からは届かない
        var (bOwner, bToken) = Owner(p, p.B, "owner-b");
        var bInvite = p.Admins.CreateInvite(bToken, p.B, "y@example.com", "staff").Token!;
        await Assert.That(p.Admins.CancelInvite(owner, p.A, Sessions.Hash(bInvite))).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Admins.Remove(owner, p.A, bOwner)).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Admins.SetRole(owner, p.A, bOwner, "staff")).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(1);
        // 形の違うもの
        await Assert.That(p.Admins.CreateInvite(owner, p.A, "not-an-address", "staff").Outcome).IsEqualTo(Admins.Outcome.Invalid);
        await Assert.That(p.Admins.CreateInvite(owner, p.A, "x@example.com", "root").Outcome).IsEqualTo(Admins.Outcome.Invalid);
        // 断ったものは記録も書かない (b の招待を作った 1 行だけ)
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit")).IsEqualTo(1);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM audit WHERE shopId = '{p.B}' AND action = 'invite.create'")).IsEqualTo(1);
    }

    [Test]
    public async Task オーナーを0人にする役替えと外しは断る_降ろした人の書き込みはすぐ通らない()
    {
        using var p = new AdminLoginTests.Platform();
        var (me, token) = Owner(p, p.A);
        await Assert.That(p.Admins.SetRole(token, p.A, me, "admin")).IsEqualTo(Admins.Outcome.LastOwner);
        await Assert.That(p.Admins.Remove(token, p.A, me)).IsEqualTo(Admins.Outcome.LastOwner);
        var (other, otherToken) = Owner(p, p.A, "owner-2");
        await Assert.That(p.Admins.SetRole(otherToken, p.A, me, "staff")).IsEqualTo(Admins.Outcome.Done);
        // 降ろされた人の控えは生きているが、書き込みは owner を毎回 member から確かめる
        await Assert.That(p.Admins.Find(token, p.A)!.Owner).IsFalse();
        await Assert.That(p.Admins.Remove(token, p.A, other)).IsEqualTo(Admins.Outcome.Forbidden);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'member.role'")).IsEqualTo(1);
    }

    [Test]
    public async Task 外す_オーナーを降ろすと_その店のまだ済んでいない招待が全部消える()
    {
        using var p = new AdminLoginTests.Platform();
        var (_, token) = Owner(p, p.A);
        var (_, bToken) = Owner(p, p.B, "owner-b");
        p.Admins.CreateInvite(bToken, p.B, "b@example.com", "staff");
        var staff = p.Admins.SignedIn(AdminLogin.Google, "staff-1", "スタッフ");
        p.Admins.AddMember(p.A, staff, "staff");
        p.Admins.CreateInvite(token, p.A, "x@example.com", "staff");
        p.Admins.CreateInvite(token, p.A, "y@example.com", "admin");
        await Assert.That(p.Admins.Remove(token, p.A, staff)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{p.A}'")).IsEqualTo(0);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{p.B}'")).IsEqualTo(1);

        // admin を staff にしても招待は残り、owner を降ろすと消える
        var (second, _) = Owner(p, p.A, "owner-2");
        var admin = p.Admins.SignedIn(AdminLogin.Google, "admin-1", "管理者");
        p.Admins.AddMember(p.A, admin, "admin");
        p.Admins.CreateInvite(token, p.A, "z@example.com", "staff");
        await Assert.That(p.Admins.SetRole(token, p.A, admin, "staff")).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{p.A}'")).IsEqualTo(1);
        await Assert.That(p.Admins.SetRole(token, p.A, second, "admin")).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(p.Scalar($"SELECT COUNT(*) FROM invite WHERE shopId = '{p.A}'")).IsEqualTo(0);
        await Assert.That(p.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'member.remove'")).IsEqualTo(1);
    }

    // ---- 招待を受ける (偽の Google・偽の Microsoft で通しで) ----

    static async Task<string> NewInvite(AdminLoginTests.App app, string shop, string email, string role = "staff")
    {
        var owner = app.P.Admins.SignedIn(AdminLogin.Google, "owner-" + shop, "オーナー");
        app.P.Admins.AddMember(shop, owner, "owner");
        var (outcome, token) = app.P.Admins.CreateInvite(app.P.Admins.CreateSession(shop, owner), shop, email, role);
        await Assert.That(outcome).IsEqualTo(Admins.Outcome.Done);
        return token!;
    }

    /// <summary>招待の確認の画面のボタン (POST /invite/start) から auth の /start まで</summary>
    static async Task<HttpResponseMessage> StartInvite(AdminLoginTests.App app, string invite, string provider, string shop = "a")
    {
        using var start = await app.Send(HttpMethod.Post, $"https://{shop}.{Base}/invite/start", r =>
        {
            r.Headers.Add("Origin", $"https://{shop}.{Base}");
            r.Content = new FormUrlEncodedContent([new("t", invite), new("provider", provider)]);
        });
        await Assert.That((int)start.StatusCode).IsEqualTo(303);
        return await app.Get(start.Headers.Location!.ToString());
    }

    /// <summary>招待のリンクから IdP を回って店の /login/complete まで</summary>
    static async Task<HttpResponseMessage> Accept(AdminLoginTests.App app, string invite, string provider)
    {
        using var challenge = await StartInvite(app, invite, provider);
        await Assert.That((int)challenge.StatusCode).IsEqualTo(302);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        await Assert.That((int)callback.StatusCode).IsEqualTo(302);
        return await app.Complete(callback.Headers.Location!.ToString());
    }

    static void Gmail(AdminLoginTests.App app, string email, object verified) => app.Idp.Claims = c =>
    {
        c["email"] = email;
        c["email_verified"] = verified;
    };

    [Test]
    public async Task Googleで宛先のアドレスを確かめた人はすぐメンバーで_リンクは1回きり()
    {
        await using var app = await AdminLoginTests.App.Start();
        var invite = await NewInvite(app, app.P.A, "new@gmail.com");
        Gmail(app, "New@Gmail.com", true);
        using var done = await Accept(app, invite, AdminLogin.Google);
        await Assert.That((int)done.StatusCode).IsEqualTo(302);
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/staff");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'invite.join'")).IsEqualTo(1);
        // 使った招待のリンクは auth で断る
        using var replay = await StartInvite(app, invite, AdminLogin.Google);
        await Assert.That(replay.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    [Arguments("email_verified が偽")]
    [Arguments("email_verified が文字列")]
    [Arguments("別のアドレス")]
    public async Task アドレスを確かめられないGoogleは承認待ち(string name)
    {
        await using var app = await AdminLoginTests.App.Start();
        var invite = await NewInvite(app, app.P.A, "new@gmail.com");
        switch (name)
        {
            case "email_verified が偽": Gmail(app, "new@gmail.com", false); break;
            case "email_verified が文字列": Gmail(app, "new@gmail.com", "true"); break;
            default: Gmail(app, "other@gmail.com", true); break;
        }
        using var pending = await Accept(app, invite, AdminLogin.Google);
        await Assert.That(pending.StatusCode).IsEqualTo(HttpStatusCode.Forbidden).Because(name);
        await Assert.That(await pending.Content.ReadAsStringAsync()).Contains("owner が承認すると");
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite WHERE acceptedBy IS NOT NULL")).IsEqualTo(1);
    }

    [Test]
    public async Task Microsoftは承認待ちで_番号は画面と同じ_承認するとログインできる()
    {
        await using var app = await AdminLoginTests.App.Start();
        var owner = app.P.Admins.SignedIn(AdminLogin.Google, "owner-a", "オーナー");
        app.P.Admins.AddMember(app.P.A, owner, "owner");
        var session = app.P.Admins.CreateSession(app.P.A, owner)!;
        var invite = app.P.Admins.CreateInvite(session, app.P.A, "ms@example.com", "admin").Token!;
        using var pending = await Accept(app, invite, AdminLogin.Microsoft);
        await Assert.That(pending.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        var user = app.P.Admins.SignedIn(AdminLogin.Microsoft, $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}", "テスト 太郎");
        var code = Admins.Code(app.P.A, user);
        await Assert.That(await pending.Content.ReadAsStringAsync()).Contains($"照合の番号: {code}");
        var row = app.P.Admins.Roster(app.P.A).Invites.Single();
        await Assert.That(row.AcceptedBy).IsEqualTo(user);
        await Assert.That(Admins.Code(app.P.A, row.AcceptedBy!.Value)).IsEqualTo(code);
        // 同じ人の番号は店ごとに違う
        await Assert.That(Admins.Code(app.P.B, user)).IsNotEqualTo(code);

        // 承認するまでは普通のログインでも番号の 403
        using var still = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft));
        await Assert.That(await still.Content.ReadAsStringAsync()).Contains(code);

        await Assert.That(app.P.Admins.ApproveInvite(session, app.P.A, row.TokenHash)).IsEqualTo(Admins.Outcome.Done);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM audit WHERE action = 'invite.approve'")).IsEqualTo(1);
        using var done = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft, to: "/"));
        await Assert.That(done.Headers.Location!.ToString()).IsEqualTo("/admin");
        // 承認のあとにリンクを踏み直しても、招待は無いのでいつものログイン (auth で断る)
        using var again = await StartInvite(app, invite, AdminLogin.Microsoft);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task 承認待ちはほかの人は受けられず_宛先を確かめた人は受けてメンバーになる()
    {
        await using var app = await AdminLoginTests.App.Start();
        var invite = await NewInvite(app, app.P.A, "real@gmail.com");
        using var first = await Accept(app, invite, AdminLogin.Microsoft);
        await Assert.That(await first.Content.ReadAsStringAsync()).Contains("照合の番号");
        // 別の人 (アドレスの違う Google)
        Gmail(app, "someone@gmail.com", true);
        using var other = await Accept(app, invite, AdminLogin.Google);
        await Assert.That(other.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await other.Content.ReadAsStringAsync()).IsEqualTo("この招待は使えません");
        // 宛先を確かめた本人
        app.Idp.Claims = c =>
        {
            c["sub"] = "real-user";
            c["email"] = "real@gmail.com";
            c["email_verified"] = true;
        };
        using var real = await Accept(app, invite, AdminLogin.Google);
        await Assert.That((int)real.StatusCode).IsEqualTo(302);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        // 先に受けた Microsoft の人はメンバーでない
        using var ms = await app.Complete(await app.ToTicket(provider: AdminLogin.Microsoft));
        await Assert.That(await ms.Content.ReadAsStringAsync()).Contains("メンバーではありません");
    }

    [Test]
    public async Task 取り消した_期限切れ_別の店の招待は受けられない()
    {
        await using var app = await AdminLoginTests.App.Start();
        var owner = app.P.Admins.SignedIn(AdminLogin.Google, "owner-a", "オーナー");
        app.P.Admins.AddMember(app.P.A, owner, "owner");
        var session = app.P.Admins.CreateSession(app.P.A, owner)!;
        var cancelled = app.P.Admins.CreateInvite(session, app.P.A, "x@example.com", "staff").Token!;
        await Assert.That(app.P.Admins.CancelInvite(session, app.P.A, Sessions.Hash(cancelled))).IsEqualTo(Admins.Outcome.Done);
        using (var res = await StartInvite(app, cancelled, AdminLogin.Microsoft))
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);

        var expired = app.P.Admins.CreateInvite(session, app.P.A, "y@example.com", "staff").Token!;
        app.P.Exec("UPDATE invite SET expiresAt = 1");
        using (var res = await StartInvite(app, expired, AdminLogin.Microsoft))
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        // 期限切れは承認もできない (取り消すことはできる)
        await Assert.That(app.P.Admins.ApproveInvite(session, app.P.A, Sessions.Hash(expired))).IsEqualTo(Admins.Outcome.Forbidden);

        // b の招待を a の店のボタンから
        var other = await NewInvite(app, app.P.B, "z@example.com");
        using (var res = await StartInvite(app, other, AdminLogin.Microsoft, "a"))
            await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite WHERE acceptedBy IS NOT NULL")).IsEqualTo(0);
    }

    [Test]
    public async Task IdPに居るあいだに取り消した招待は受けず_外した人は前の招待で戻れない()
    {
        await using var app = await AdminLoginTests.App.Start();
        var owner = app.P.Admins.SignedIn(AdminLogin.Google, "owner-a", "オーナー");
        app.P.Admins.AddMember(app.P.A, owner, "owner");
        var session = app.P.Admins.CreateSession(app.P.A, owner)!;
        // Microsoft の人は staff だった。外される前に、自分で受けておいた招待がある
        var ms = app.P.Admins.SignedIn(AdminLogin.Microsoft, $"{OidcLoginTests.FakeIdp.Tid}:{OidcLoginTests.FakeIdp.Oid}", "");
        app.P.Admins.AddMember(app.P.A, ms, "staff");
        var invite = app.P.Admins.CreateInvite(session, app.P.A, "spare@example.com", "admin").Token!;
        // auth の /start を通ったあと (state に招待)、IdP に居るあいだに外される
        using var challenge = await StartInvite(app, invite, AdminLogin.Microsoft);
        await Assert.That(app.P.Admins.Remove(session, app.P.A, ms)).IsEqualTo(Admins.Outcome.Done);
        using var authorize = await app.Get(challenge.Headers.Location!.ToString());
        using var callback = await app.Get(authorize.Headers.Location!.ToString());
        using var done = await app.Complete(callback.Headers.Location!.ToString());
        await Assert.That(done.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That(await done.Content.ReadAsStringAsync()).Contains("メンバーではありません");
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM member WHERE userId = {ms}")).IsEqualTo(0);
        // 同じリンクでもう一度も通らない
        using var again = await StartInvite(app, invite, AdminLogin.Microsoft);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task 既にいるオーナーがstaffの招待を受けてもオーナーのまま()
    {
        await using var app = await AdminLoginTests.App.Start();
        var invite = await NewInvite(app, app.P.A, "boss@gmail.com");
        // 偽の Google の sub は user-1。この人を owner にしておく
        var me = app.P.Admins.SignedIn(AdminLogin.Google, "user-1", "");
        app.P.Admins.AddMember(app.P.A, me, "owner");
        // 宛先でないアドレスなら招待は残る
        Gmail(app, "not-boss@gmail.com", true);
        using (var res = await Accept(app, invite, AdminLogin.Google))
            await Assert.That((int)res.StatusCode).IsEqualTo(302);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite WHERE acceptedBy IS NULL")).IsEqualTo(1);
        // 宛先なら招待を使い切るが、役は替えない
        Gmail(app, "boss@gmail.com", true);
        using (var res = await Accept(app, invite, AdminLogin.Google))
            await Assert.That((int)res.StatusCode).IsEqualTo(302);
        await Assert.That(app.P.Scalar("SELECT COUNT(*) FROM invite")).IsEqualTo(0);
        await Assert.That(app.P.Scalar($"SELECT COUNT(*) FROM member WHERE userId = {me} AND role = 'owner'")).IsEqualTo(1);
    }

    [Test]
    public async Task 招待のボタンは招待のトークンが要り_管理者のGoogleはemailを求める()
    {
        await using var app = await AdminLoginTests.App.Start();
        using var res = await app.Send(HttpMethod.Post, $"https://a.{Base}/invite/start", r =>
        {
            r.Headers.Add("Origin", $"https://a.{Base}");
            r.Content = new FormUrlEncodedContent([new("provider", "google")]);
        });
        await Assert.That(res.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        // 別の店からの POST は門が断る (PR 9)
        using var cross = await app.Send(HttpMethod.Post, $"https://a.{Base}/invite/start", r =>
        {
            r.Headers.Add("Origin", $"https://b.{Base}");
            r.Content = new FormUrlEncodedContent([new("t", "x"), new("provider", "google")]);
        });
        await Assert.That(cross.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        using var challenge = await app.Get($"https://auth.{Base}/start?shop={app.P.A}&bind={Sessions.Hash("x")}");
        await Assert.That(challenge.Headers.Location!.ToString()).Contains("scope=openid profile email");
    }
}
