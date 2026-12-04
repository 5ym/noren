using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Noren.Data;
using Noren.Services;

namespace Noren.Tests;

/// <summary>SvelteKit のアプリの tests/oidc.test.ts から移した。IdP は偽の HttpMessageHandler。</summary>
public class OidcTests
{
    const string Issuer = "https://login.example/tenant/v2.0";
    const string ClientId = "test-client";
    const string Kid = "test-key";
    static readonly long Now = new DateTimeOffset(2026, 9, 12, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    static readonly RSA Key = RSA.Create(2048);

    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    static string Encode(object v) => B64(JsonSerializer.SerializeToUtf8Bytes(v));

    static Dictionary<string, object> Base() => new()
    {
        ["iss"] = Issuer,
        ["aud"] = ClientId,
        ["sub"] = "user-1",
        ["name"] = "テスト 太郎",
        ["nonce"] = "n1",
        ["exp"] = Now / 1000 + 3600,
    };

    static Dictionary<string, object> With(params (string Key, object Value)[] extra)
    {
        var d = Base();
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    static string IdToken(object claims, string alg = "RS256", RSA? key = null)
    {
        var head = Encode(new Dictionary<string, string> { ["alg"] = alg, ["kid"] = Kid, ["typ"] = "JWT" });
        var body = Encode(claims);
        var sig = (key ?? Key).SignData(Encoding.ASCII.GetBytes($"{head}.{body}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{head}.{body}.{B64(sig)}";
    }

    /// <summary>discovery と鍵だけを返す偽の IdP</summary>
    sealed class FakeIdp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            object body = url.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal)
                ? new Dictionary<string, string>
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = $"{Issuer}/authorize",
                    ["token_endpoint"] = $"{Issuer}/token",
                    ["jwks_uri"] = $"{Issuer}/keys",
                }
                : url.EndsWith("/keys", StringComparison.Ordinal)
                    ? new { keys = new[] { Jwk() } }
                    : throw new InvalidOperationException($"呼ばれるはずのない URL: {url}");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }

        static Dictionary<string, string> Jwk()
        {
            var p = Key.ExportParameters(false);
            return new() { ["kty"] = "RSA", ["kid"] = Kid, ["n"] = B64(p.Modulus!), ["e"] = B64(p.Exponent!) };
        }
    }

    static Oidc Make(string adminRole = "admin", string staffRole = "staff", string roleClaim = "") =>
        new(new OidcConfig
        {
            Issuer = Issuer,
            ClientId = ClientId,
            ClientSecret = "shhh",
            AdminRole = adminRole,
            StaffRole = staffRole,
            RoleClaim = roleClaim,
        }, new FixedHttp(new FakeIdp()));

    static async Task<string> Rejected(Oidc oidc, string token, string nonce = "n1")
    {
        var e = await Assert.ThrowsAsync<OidcException>(() => oidc.Verify(token, nonce, Now));
        return e!.Message;
    }

    [Test]
    public async Task 正しいIDトークンは通り中身が読める()
    {
        var claims = await Make().Verify(IdToken(With(("roles", new[] { "admin" }))), "n1", Now);
        await Assert.That(claims.Sub).IsEqualTo("user-1");
        await Assert.That(claims.Roles!).IsEquivalentTo(["admin"]);
        await Assert.That(claims.DisplayName).IsEqualTo("テスト 太郎");
    }

    [Test]
    public async Task 署名発行元宛先期限nonceとalgのどれが違っても断る()
    {
        var oidc = Make();
        using var other = RSA.Create(2048);
        await Assert.That(await Rejected(oidc, IdToken(Base(), key: other))).Contains("署名");
        await Assert.That(await Rejected(oidc, IdToken(With(("iss", "https://evil"))))).Contains("発行元");
        await Assert.That(await Rejected(oidc, IdToken(With(("aud", "someone-else"))))).Contains("宛先");
        await Assert.That(await Rejected(oidc, IdToken(With(("exp", Now / 1000 - 3600))))).Contains("期限");
        await Assert.That(await Rejected(oidc, IdToken(Base()), "other")).Contains("合言葉");
        await Assert.That(await Rejected(oidc, IdToken(Base(), alg: "none"))).Contains("署名方式");
        await Assert.That(await Rejected(oidc, IdToken(Base(), alg: "HS256"))).Contains("署名方式");
        await Assert.That(await Rejected(oidc, "a.b")).Contains("形");
    }

    static Claims C(IReadOnlyList<string>? roles = null, IReadOnlyList<string>? groups = null, bool overflow = false) => new()
    {
        Sub = "user-1",
        Iss = Issuer,
        Aud = [ClientId],
        Roles = roles,
        Groups = groups,
        GroupsOverflow = overflow,
    };

    [Test]
    public async Task 管理者のロールならadminでスタッフのロールだけならstaff_groupsでもよい()
    {
        var oidc = Make();
        await Assert.That(oidc.Allowed(C(roles: ["admin"])).Role).IsEqualTo("admin");
        await Assert.That(oidc.Allowed(C(groups: ["admin", "staff"])).Role).IsEqualTo("admin");
        await Assert.That(oidc.Allowed(C(roles: ["staff"])).Role).IsEqualTo("staff");
        await Assert.That(oidc.Allowed(C(roles: ["reader"])).Role).IsNull();
        await Assert.That(oidc.Allowed(C()).Role).IsNull();
        await Assert.That(oidc.Allowed(C(overflow: true)).Reason!).Contains("多すぎ");

        // ロールの値は差し替えられる
        var custom = Make(adminRole: "boss", staffRole: "crew");
        await Assert.That(custom.Allowed(C(roles: ["admin"])).Role).IsNull();
        await Assert.That(custom.Allowed(C(roles: ["crew"])).Role).IsEqualTo("staff");
        await Assert.That(custom.Allowed(C(roles: ["boss"])).Role).IsEqualTo("admin");
    }

    [Test]
    public async Task OIDC_ROLE_CLAIMで入れ子のclaimからロールを読む()
    {
        var nested = Make(roleClaim: "realm_access.roles");
        var claims = await nested.Verify(IdToken(With(
            ("roles", new[] { "admin" }),
            ("realm_access", new Dictionary<string, object> { ["roles"] = new[] { "staff" } }))), "n1", Now);
        await Assert.That(claims.Custom!).IsEquivalentTo(["staff"]);
        // 指定したら roles / groups は見ない
        await Assert.That(nested.Allowed(claims).Role).IsEqualTo("staff");

        var single = Make(roleClaim: "role");
        var one = await single.Verify(IdToken(With(("role", "admin"))), "n1", Now);
        await Assert.That(single.Allowed(one).Role).IsEqualTo("admin");
    }

    [Test]
    public async Task PKCEと戻り先と途中の控え()
    {
        await Assert.That(Oidc.ChallengeOf("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk")).IsEqualTo("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM");
        await Assert.That(Oidc.SafeReturn(null)).IsEqualTo("/");
        await Assert.That(Oidc.SafeReturn("//evil.example")).IsEqualTo("/");
        await Assert.That(Oidc.SafeReturn("/\\evil.example")).IsEqualTo("/");
        await Assert.That(Oidc.SafeReturn("https://evil.example")).IsEqualTo("/");
        await Assert.That(Oidc.SafeReturn("/admin/x")).IsEqualTo("/admin/x");
        await Assert.That(Oidc.ReadPending(null)).IsNull();
        await Assert.That(Oidc.ReadPending("{bad")).IsNull();
        await Assert.That(Oidc.ReadPending("""{"state":"s","nonce":"n","verifier":"v"}""")).IsNull();
        var pending = new Pending("s", "n", "v", "/admin");
        await Assert.That(Oidc.ReadPending(Oidc.PendingToCookie(pending))).IsEqualTo(pending);
    }

    [Test]
    public async Task ログインはIdPの認可のURLへ送りPKCEのchallengeを付ける()
    {
        var (url, pending) = await Make().Start("https://shop.example/login/callback", "/staff");
        await Assert.That(url).StartsWith($"{Issuer}/authorize?");
        await Assert.That(url).Contains($"code_challenge={Oidc.ChallengeOf(pending.Verifier)}");
        await Assert.That(url).Contains($"state={pending.State}");
        await Assert.That(url).Contains("redirect_uri=https%3A%2F%2Fshop.example%2Flogin%2Fcallback");
        await Assert.That(pending.To).IsEqualTo("/staff");
    }
}

public class SessionsTests
{
    [Test]
    public async Task 作った控えは引けて消せば引けない()
    {
        using var f = new Fixture();
        var sessions = new Sessions(f.Db);
        var s = sessions.Create("user-1", "テスト 太郎", "staff");
        var found = sessions.Find(s.Id);
        await Assert.That(found?.Subject).IsEqualTo("user-1");
        await Assert.That(found?.Role).IsEqualTo("staff");
        await Assert.That(sessions.Find("nope")).IsNull();
        await Assert.That(sessions.Find(null)).IsNull();
        sessions.Destroy(s.Id);
        await Assert.That(sessions.Find(s.Id)).IsNull();
    }
}
