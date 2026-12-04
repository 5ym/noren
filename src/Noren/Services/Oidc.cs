using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Noren.Data;

namespace Noren.Services;

/// <summary>OIDC の設定。環境変数から読む。</summary>
public sealed record OidcConfig
{
    public string Issuer { get; init; } = "";
    public string ClientId { get; init; } = "";
    public string ClientSecret { get; init; } = "";
    public string Scope { get; init; } = "openid profile";
    /// <summary>管理者のロール (またはグループ) の値</summary>
    public string AdminRole { get; init; } = "admin";
    /// <summary>スタッフのロール (またはグループ) の値</summary>
    public string StaffRole { get; init; } = "staff";
    /// <summary>
    /// ロールを読む claim。点でつなぐと入れ子をたどる (Keycloak の realm_access.roles など)。
    /// 空なら roles と groups の両方を読む (Entra ID のアプリロールや、groups を載せる IdP)
    /// </summary>
    public string RoleClaim { get; init; } = "";

    /// <summary>3 つ揃っていなければ管理画面ごと閉じる</summary>
    public bool Enabled => Issuer != "" && ClientId != "" && ClientSecret != "";

    public static OidcConfig FromEnvironment() => new()
    {
        Issuer = (Env.Get("OIDC_ISSUER") ?? "").TrimEnd('/'),
        ClientId = Env.Get("OIDC_CLIENT_ID") ?? "",
        ClientSecret = Env.Get("OIDC_CLIENT_SECRET") ?? "",
        Scope = Env.Get("OIDC_SCOPE") ?? "openid profile",
        AdminRole = Env.Get("OIDC_ADMIN_ROLE") ?? "admin",
        StaffRole = Env.Get("OIDC_STAFF_ROLE") ?? "staff",
        RoleClaim = Env.Get("OIDC_ROLE_CLAIM") ?? "",
    };
}

public sealed class OidcException(string message) : Exception(message);

/// <summary>ログインの途中の控え。state・nonce・verifier と、ログインし終わったら戻る先</summary>
public sealed record Pending(string State, string Nonce, string Verifier, string To);

/// <summary>ID トークンから読んだもの</summary>
public sealed record Claims
{
    public required string Sub { get; init; }
    public required string Iss { get; init; }
    public required IReadOnlyList<string> Aud { get; init; }
    public long Exp { get; init; }
    public long? Nbf { get; init; }
    public string? Nonce { get; init; }
    public string? Name { get; init; }
    public string? PreferredUsername { get; init; }
    public string? Email { get; init; }
    public IReadOnlyList<string>? Groups { get; init; }
    public IReadOnlyList<string>? Roles { get; init; }
    /// <summary>OIDC_ROLE_CLAIM で指定した claim の値 (指定したときだけ)</summary>
    public IReadOnlyList<string>? Custom { get; init; }
    /// <summary>Entra ID がグループを載せきれなかったときに付ける印</summary>
    public bool GroupsOverflow { get; init; }

    public string DisplayName => Name ?? PreferredUsername ?? Email ?? "";
}

/// <summary>
/// OIDC (認可コードフロー + PKCE) で管理者とスタッフを確かめる。SvelteKit のアプリの oidc.ts を移したもの。
///
/// ライブラリは使わない。使うエンドポイントは discovery・authorize・token・jwks の 4 つで、
/// HttpClient と RSA で足りる。誰を通すかは id_token のロール (またはグループ) で決める。
/// OIDC_ADMIN_ROLE (既定 admin) は管理画面とスタッフ画面、OIDC_STAFF_ROLE (既定 staff) はスタッフ画面だけ。
/// どちらも持たない人は断る。ここは「誰か」を確かめるだけで、画面を守るのは Endpoints/AuthEndpoints.cs。
/// </summary>
public sealed class Oidc(OidcConfig config, IHttpClientFactory http)
{
    public OidcConfig Config => config;

    sealed record Discovery(string Issuer, string AuthorizationEndpoint, string TokenEndpoint, string JwksUri);

    Discovery? discovered;
    readonly ConcurrentDictionary<string, RSA> keys = new();

    /// <summary>時計の許容幅 (秒)</summary>
    const long Skew = 60;

    HttpClient Client(TimeSpan timeout)
    {
        var c = http.CreateClient("oidc");
        c.Timeout = timeout;
        return c;
    }

    async Task<Discovery> Discover()
    {
        if (discovered is { } d) return d;
        var url = $"{config.Issuer}/.well-known/openid-configuration";
        using var client = Client(TimeSpan.FromSeconds(10));
        using var res = await client.GetAsync(url);
        if (!res.IsSuccessStatusCode) throw new OidcException($"OIDC の設定を読めません ({(int)res.StatusCode}) {url}");
        var doc = JsonNode.Parse(await res.Content.ReadAsStringAsync());
        string Need(string key) => doc?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new OidcException($"OIDC の設定に {key} がありません");
        discovered = new Discovery(Need("issuer"), Need("authorization_endpoint"), Need("token_endpoint"), Need("jwks_uri"));
        return discovered;
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static byte[] FromBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + ((4 - (s.Length % 4)) % 4), '='));
    }

    public static string ChallengeOf(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>
    /// 戻る先は自分のところの絶対パスだけ。//evil や /\evil で外へ飛ばす踏み台にしない。
    /// 決まっていなければ "/" (ログインのあとロールに合った画面へ送る)。
    /// </summary>
    public static string SafeReturn(string? to) =>
        to is null || !to.StartsWith('/') || (to.Length > 1 && to[1] is '/' or '\\') ? "/" : to;

    /// <summary>IdP のクライアントに登録しておく戻り先</summary>
    public static string RedirectUri(string origin) => $"{origin}/login/callback";

    public static string PendingToCookie(Pending p) => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["state"] = p.State, ["nonce"] = p.Nonce, ["verifier"] = p.Verifier, ["to"] = p.To,
    });

    public static Pending? ReadPending(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        try
        {
            var o = JsonNode.Parse(raw) as JsonObject;
            string? Get(string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s) && s != "" ? s : null;
            return Get("state") is { } state && Get("nonce") is { } nonce && Get("verifier") is { } verifier && Get("to") is { } to
                ? new Pending(state, nonce, verifier, to)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>ログインを始める。IdP の認可の URL と、預けておく途中の控えを返す</summary>
    public async Task<(string Url, Pending Pending)> Start(string redirect, string to)
    {
        var doc = await Discover();
        var pending = new Pending(Rand.Token(), Rand.Token(), Rand.Token(), to);
        var query = new Dictionary<string, string>
        {
            ["client_id"] = config.ClientId,
            ["response_type"] = "code",
            ["redirect_uri"] = redirect,
            // Entra ID の roles は openid だけで載る。profile は表示名のため。IdP によってはロールに別の scope が要る (OIDC_SCOPE)
            ["scope"] = config.Scope,
            ["state"] = pending.State,
            ["nonce"] = pending.Nonce,
            ["code_challenge"] = ChallengeOf(pending.Verifier),
            ["code_challenge_method"] = "S256",
        };
        var qs = string.Join('&', query.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return ($"{doc.AuthorizationEndpoint}?{qs}", pending);
    }

    /// <summary>コードを id_token に換える。秘密を使うのはここだけ (client_secret_post)</summary>
    async Task<string> Exchange(string code, string redirect, string verifier)
    {
        var doc = await Discover();
        using var client = Client(TimeSpan.FromSeconds(15));
        using var res = await client.PostAsync(doc.TokenEndpoint, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = redirect,
            ["client_id"] = config.ClientId,
            ["client_secret"] = config.ClientSecret,
            ["code_verifier"] = verifier,
        }));
        JsonNode? body = null;
        try
        {
            body = JsonNode.Parse(await res.Content.ReadAsStringAsync());
        }
        catch (JsonException)
        {
            // 本文が JSON でなければ、下の失敗の文だけを出す
        }
        if (!res.IsSuccessStatusCode || body.Str("id_token") is not { } token)
            throw new OidcException($"引き換えに失敗しました ({(int)res.StatusCode}) {body.Str("error_description") ?? ""}".Trim());
        return token;
    }

    /// <summary>kid ごとの公開鍵。見つからなければ取り直す (相手が鍵を入れ替えたとき)</summary>
    async Task<RSA> PublicKey(string kid)
    {
        if (keys.TryGetValue(kid, out var cached)) return cached;
        var doc = await Discover();
        using var client = Client(TimeSpan.FromSeconds(10));
        using var res = await client.GetAsync(doc.JwksUri);
        if (!res.IsSuccessStatusCode) throw new OidcException($"鍵を読めません ({(int)res.StatusCode})");
        var jwks = JsonNode.Parse(await res.Content.ReadAsStringAsync())?["keys"] as JsonArray ?? [];
        foreach (var jwk in jwks)
        {
            if (jwk.Str("kid") is not { } id || jwk.Str("kty") != "RSA" || jwk.Str("n") is not { } n || jwk.Str("e") is not { } e) continue;
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = FromBase64Url(n), Exponent = FromBase64Url(e) });
            keys[id] = rsa;
        }
        return keys.TryGetValue(kid, out var found) ? found : throw new OidcException($"ID トークンの鍵 ({kid}) が見つかりません");
    }

    static IReadOnlyList<string>? Strings(JsonNode? v) =>
        v is JsonArray a ? a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;

    Claims ReadClaims(JsonNode? o)
    {
        if (o.Str("sub") is not { } sub || o.Str("iss") is not { } iss || o.Long("exp") is not { } exp)
            throw new OidcException("ID トークンの形が違います");
        var aud = o.Str("aud") is { } one ? [one] : Strings(o?["aud"]) ?? throw new OidcException("ID トークンに aud がありません");
        IReadOnlyList<string>? custom = null;
        if (config.RoleClaim != "")
        {
            var v = o;
            foreach (var key in config.RoleClaim.Split('.')) v = v is JsonObject obj ? obj[key] : null;
            custom = v is JsonValue value && value.TryGetValue<string>(out var single) ? [single] : Strings(v) ?? [];
        }
        return new Claims
        {
            Sub = sub,
            Iss = iss,
            Exp = exp,
            Aud = aud,
            Nbf = o.Long("nbf"),
            Nonce = o.Str("nonce"),
            Name = o.Str("name"),
            PreferredUsername = o.Str("preferred_username"),
            Email = o.Str("email"),
            Groups = Strings(o?["groups"]),
            Roles = Strings(o?["roles"]),
            Custom = custom,
            GroupsOverflow = o?["_claim_names"]?["groups"] is not null,
        };
    }

    /// <summary>
    /// ID トークンを開いて中身を確かめる。署名まで見る。認可コードフローでは TLS 越しに
    /// 相手から直に受け取るので仕様上は省けるが、省くと「どこから受け取ったか」に安全が依存する。
    /// </summary>
    public async Task<Claims> Verify(string token, string nonce, long? atMs = null)
    {
        var parts = token.Split('.');
        if (parts.Length != 3) throw new OidcException("ID トークンの形が違います");
        JsonNode? header;
        JsonNode? payload;
        try
        {
            header = JsonNode.Parse(FromBase64Url(parts[0]));
            payload = JsonNode.Parse(FromBase64Url(parts[1]));
        }
        catch (Exception e) when (e is JsonException or FormatException)
        {
            throw new OidcException("ID トークンの形が違います");
        }
        // none を受けると署名を見ない経路ができる。受けるのは RS256 だけ
        if (header.Str("alg") is var alg && alg != "RS256") throw new OidcException($"受けられない署名方式です ({alg})");
        if (header.Str("kid") is not { } kid) throw new OidcException("ID トークンに鍵の名前がありません");

        var key = await PublicKey(kid);
        byte[] signature;
        try
        {
            signature = FromBase64Url(parts[2]);
        }
        catch (FormatException)
        {
            throw new OidcException("ID トークンの署名が合いません");
        }
        if (!key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new OidcException("ID トークンの署名が合いません");

        var claims = ReadClaims(payload);
        var doc = await Discover();
        if (claims.Iss != doc.Issuer) throw new OidcException("ID トークンの発行元が違います");
        if (!claims.Aud.Contains(config.ClientId)) throw new OidcException("ID トークンの宛先が違います");
        var seconds = (atMs ?? Clock.Now()) / 1000;
        if (claims.Exp + Skew < seconds) throw new OidcException("ID トークンの期限が切れています");
        if (claims.Nbf is { } nbf && nbf - Skew > seconds) throw new OidcException("ID トークンがまだ有効ではありません");
        if (claims.Nonce != nonce) throw new OidcException("ID トークンの合言葉が合いません");
        if (claims.Sub == "") throw new OidcException("ID トークンに sub がありません");
        return claims;
    }

    /// <summary>
    /// 通していい人か。誰であるかではなく、ロール (またはグループ) で決める。
    /// 管理者のロールがあれば admin (スタッフ画面も開ける)、スタッフのロールだけなら staff。
    /// </summary>
    public (string? Role, string? Reason) Allowed(Claims claims)
    {
        var held = claims.Custom ?? [.. claims.Groups ?? [], .. claims.Roles ?? []];
        if (held.Count == 0)
        {
            return (null, claims.GroupsOverflow
                ? "グループが多すぎて ID トークンに載っていません (Entra ID の _claim_names)。グループではなくアプリのロールを使ってください"
                : $"ID トークンにロールがありません。IdP でこのユーザーに {config.AdminRole} か {config.StaffRole} のロールを割り当て、ロールが ID トークンに載るようにしてください ({(config.RoleClaim == "" ? "roles / groups" : config.RoleClaim)})");
        }
        if (held.Contains(config.AdminRole)) return ("admin", null);
        if (held.Contains(config.StaffRole)) return ("staff", null);
        return (null, $"ロール {config.AdminRole} も {config.StaffRole} も持っていません");
    }

    /// <summary>コードを引き換えて確かめ、通していい人なら誰かとロールを返す</summary>
    public async Task<(string Subject, string Name, string Role)> Complete(string code, string redirect, Pending pending)
    {
        var claims = await Verify(await Exchange(code, redirect, pending.Verifier), pending.Nonce);
        var (role, reason) = Allowed(claims);
        if (role is null) throw new OidcException(reason!);
        return (claims.Sub, claims.DisplayName, role);
    }
}
