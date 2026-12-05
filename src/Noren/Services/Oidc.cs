using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Noren.Data;
using Noren.Endpoints;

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

/// <summary>確かめ終わった ID トークンから、誰を通すかを決めるのに読むもの</summary>
public sealed record Claims
{
    public required string Sub { get; init; }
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
/// OIDC (認可コードフロー + PKCE) で管理者とスタッフを確かめる。
///
/// プロトコル (discovery・state と nonce・PKCE・コードの引き換え・ID トークンの署名と発行元・宛先・期限の確認) は
/// ASP.NET Core の OpenIdConnect ハンドラ (Microsoft.AspNetCore.Authentication.OpenIdConnect) に任せる。
/// ここで決めるのは「誰を通すか」だけ: ID トークンのロール (またはグループ) を読み、
/// OIDC_ADMIN_ROLE (既定 admin) は管理画面とスタッフ画面、OIDC_STAFF_ROLE (既定 staff) はスタッフ画面だけ。
/// どちらも持たない人は断る。通した人は DB のログインの控え (Sessions) に書き、画面を守るのは Endpoints/AuthEndpoints.cs。
/// </summary>
public static class Oidc
{
    /// <summary>認証のスキームの名前</summary>
    public const string Scheme = "oidc";

    /// <summary>IdP のクライアントに登録しておく戻り先のパス</summary>
    public const string CallbackPath = "/login/callback";

    /// <summary>断った理由のうち、画面に出してよいもの (HttpContext.Items のキー)</summary>
    const string ShownReason = "noren.login.reason";

    /// <summary>
    /// 戻る先は自分のところの絶対パスだけ。//evil・/\evil・/%09/evil (ブラウザはタブと改行を取り除く) で外へ飛ばす踏み台にしない。
    /// 決まっていなければ "/" (ログインのあとロールに合った画面へ送る)。
    /// ASCII でない文字は UTF-8 の %XX にする (Location のヘッダに ASCII でない値は書けず、券を使ったあとで 500 になるため)。
    /// </summary>
    public static string SafeReturn(string? to) =>
        to is null || !to.StartsWith('/') || (to.Length > 1 && to[1] == '/') || to.Any(ch => ch == '\\' || char.IsControl(ch) && ch <= '\u007f') ? "/" : EscapeNonAscii(to);

    static string EscapeNonAscii(string s)
    {
        if (s.All(char.IsAscii)) return s;
        var b = new StringBuilder(s.Length * 3);
        Span<byte> utf8 = stackalloc byte[4];
        foreach (var r in s.EnumerateRunes())
        {
            if (r.IsAscii)
            {
                b.Append((char)r.Value);
                continue;
            }
            foreach (var x in utf8[..r.EncodeToUtf8(utf8)]) b.Append('%').Append(x.ToString("X2", CultureInfo.InvariantCulture));
        }
        return b.ToString();
    }

    static IReadOnlyList<string>? Strings(JsonNode? v) =>
        v is JsonArray a ? a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;

    static string? Str(JsonNode? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>ID トークンの中身 (JSON) からロールまわりを読む。署名などはハンドラが確かめ終わっている</summary>
    public static Claims ReadClaims(OidcConfig config, string payloadJson)
    {
        var o = JsonNode.Parse(payloadJson);
        IReadOnlyList<string>? custom = null;
        if (config.RoleClaim != "")
        {
            var v = o;
            foreach (var key in config.RoleClaim.Split('.')) v = v is JsonObject obj ? obj[key] : null;
            custom = v is JsonValue value && value.TryGetValue<string>(out var single) ? [single] : Strings(v) ?? [];
        }
        return new Claims
        {
            Sub = Str(o, "sub") ?? "",
            Name = Str(o, "name"),
            PreferredUsername = Str(o, "preferred_username"),
            Email = Str(o, "email"),
            Groups = Strings(o?["groups"]),
            Roles = Strings(o?["roles"]),
            Custom = custom,
            GroupsOverflow = o?["_claim_names"]?["groups"] is not null,
        };
    }

    /// <summary>
    /// 通していい人か。誰であるかではなく、ロール (またはグループ) で決める。
    /// 管理者のロールがあれば admin (スタッフ画面も開ける)、スタッフのロールだけなら staff。
    /// </summary>
    public static (string? Role, string? Reason) Allowed(OidcConfig config, Claims claims)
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

    /// <summary>
    /// http の IdP を受けるのは、手元と e2e の偽の IdP (127.0.0.1 / localhost) だけ。
    /// それ以外は https でなければハンドラが discovery の時点で断る
    /// </summary>
    static bool IsLoopback(string issuer) => Uri.TryCreate(issuer, UriKind.Absolute, out var u) && u.IsLoopback;

    static async Task Text(HttpContext http, int status, string body)
    {
        http.Response.StatusCode = status;
        http.Response.ContentType = "text/plain; charset=utf-8";
        await http.Response.WriteAsync(body);
    }

    /// <summary>
    /// 管理者と買う人の OIDC で同じにするプロトコルの設定 (docs/saas.md の「PR 7」)。
    /// 通った人の扱い (OnTokenValidated) はそれぞれで決める
    /// </summary>
    public static void Protocol(OpenIdConnectOptions o, string issuer, string clientId, string clientSecret, string scope, string callbackPath)
    {
        o.SignInScheme = SessionAuthHandler.Name;
        o.Authority = issuer;
        o.ClientId = clientId;
        o.ClientSecret = clientSecret;
        o.ResponseType = OpenIdConnectResponseType.Code;
        // 戻りはクエリで受ける (form_post だと IdP からの POST は他所からの POST になり、SameSite=Lax の控えのクッキーが付かない)
        o.ResponseMode = OpenIdConnectResponseMode.Query;
        o.UsePkce = true;
        o.CallbackPath = callbackPath;
        // IdP からのログアウトの口 (/signout-oidc) は使わない。GET を踏ませるだけで控えを消せてしまう (docs/saas.md の「PR 9」)
        o.RemoteSignOutPath = default;
        o.Scope.Clear();
        foreach (var s in scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)) o.Scope.Add(s);
        o.RequireHttpsMetadata = !IsLoopback(issuer);
        // 使うのは ID トークンの中身だけ。アクセストークンは持たず、userinfo も呼ばない
        o.SaveTokens = false;
        o.GetClaimsFromUserInfoEndpoint = false;
        o.MapInboundClaims = false;
        o.DisableTelemetry = true;
        // 署名は RS256 だけ受ける (none や、秘密を鍵にする HS256 で通る道を作らない)。時計の許容幅は 60 秒
        o.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
        o.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(60);
        // IdP から戻るのはトップレベルの GET なので Lax で足りる。http の手元 (e2e) でも付くように Secure は要求に合わせる
        // (本番は前段の X-Forwarded-Proto で https になり Secure が付く)
        foreach (var cookie in new[] { o.CorrelationCookie, o.NonceCookie })
        {
            cookie.SameSite = SameSiteMode.Lax;
            cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        }
        o.Events = new OpenIdConnectEvents
        {
            // 戻り先は PUBLIC_URL から組む (Host ヘッダに頼らない)。コードの引き換えのときもこの値を使う
            OnRedirectToIdentityProvider = ctx =>
            {
                ctx.ProtocolMessage.RedirectUri = Site.Origin(ctx.Request) + callbackPath;
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>
    /// コードの引き換えで受けた ID トークンは、仕様上 TLS を頼りに署名の確認を省ける。ハンドラもそうしていて
    /// (RequireSignedTokens = false)、alg が none の署名の無いトークンが通る。ここでは署名を必ず求める。
    /// 署名が付いていれば、ハンドラが jwks の鍵と ValidAlgorithms (RS256) で確かめ終わっている
    /// </summary>
    public static bool Signed(TokenValidatedContext ctx) =>
        !string.IsNullOrEmpty(ctx.SecurityToken.RawSignature) && ctx.SecurityToken.Header.Alg == SecurityAlgorithms.RsaSha256;

    /// <summary>OpenIdConnect ハンドラを登録する。設定が揃っていなければ何もしない (管理画面ごと閉じる)</summary>
    public static IServiceCollection AddNorenOidc(this IServiceCollection services, OidcConfig config)
    {
        services.AddSingleton(config);
        // 既定の認証のスキームは決めない (UseAuthentication が毎回 DB を引かないように。誰かは門番が読む)。
        // OIDC のハンドラが通した人は SessionAuthHandler がサインインする (DB の控えとクッキー)
        var auth = services.AddAuthentication(o => o.DefaultSignInScheme = SessionAuthHandler.Name)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthHandler>(SessionAuthHandler.Name, null);
        if (!config.Enabled) return services;
        auth.AddOpenIdConnect(Scheme, o =>
        {
            // Entra ID の roles は openid だけで載る。profile は表示名のため。IdP によってはロールに別の scope が要る (OIDC_SCOPE)
            Protocol(o, config.Issuer, config.ClientId, config.ClientSecret, config.Scope, CallbackPath);
            // ハンドラが署名・発行元・宛先・期限・nonce・state・PKCE を確かめ終えたあと。ロールで通すかを決める。
            // 通した人は、このあとハンドラが SessionAuthHandler にサインインさせ (DB の控えを作る)、RedirectUri へ送る
            o.Events.OnTokenValidated = ctx =>
            {
                if (!Signed(ctx))
                {
                    ctx.Fail("署名の無い ID トークンは受けません");
                    return Task.CompletedTask;
                }
                // 入れ子の claim (realm_access.roles など) も読めるよう、確かめ終わったトークンの中身を JSON のまま読む
                var claims = ReadClaims(config, Base64UrlEncoder.Decode(ctx.SecurityToken.RawPayload));
                var (role, reason) = Allowed(config, claims);
                if (role is null)
                {
                    // ロールの断りの理由は画面にも出す (IdP の設定のどこを直せばよいかが分かる)
                    ctx.HttpContext.Items[ShownReason] = reason;
                    ctx.Fail(reason!);
                    return Task.CompletedTask;
                }
                ctx.Principal = SessionAuthHandler.Principal(claims.Sub, claims.DisplayName, role);
                // 戻る先が決まっていなければ、ロールに合った画面へ
                var to = SafeReturn(ctx.Properties?.RedirectUri);
                ctx.Properties!.RedirectUri = to == "/" ? (role == "admin" ? "/admin" : "/staff") : to;
                return Task.CompletedTask;
            };
            // 人が見る画面。ロールで断ったときはその理由を出す。それ以外 (IdP のエラー・トークンの確認の失敗・
            // 始めていない callback) は公開の画面に詳しく出さず、理由はサーバのログに残す
            o.Events.OnRemoteFailure = async ctx =>
            {
                var log = ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Sessions>>();
                log.LogWarning("ログインを断りました: {Reason}", ctx.Failure?.Message ?? "不明な理由");
                ctx.HandleResponse();
                var shown = ctx.HttpContext.Items[ShownReason] as string ?? "IdP とのやり取りを確かめられませんでした。もう一度お試しください (理由はサーバのログにあります)";
                await Text(ctx.HttpContext, 403, $"ログインできませんでした: {shown}");
            };
        });
        return services;
    }
}

/// <summary>
/// DB のログインの控え (Sessions) を ASP.NET Core の認証のスキームとして見せる。
/// OIDC のハンドラはここへサインインする (控えを作ってクッキーを付ける)。
/// 毎回の「誰か」は門番 (Endpoints/AuthEndpoints.cs の UseAuthGate) が同じ控えから読む。
/// </summary>
public sealed class SessionAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, Sessions sessions)
    : SignInAuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string Name = "session";

    public static ClaimsPrincipal Principal(string subject, string name, string role) =>
        new(new ClaimsIdentity([new Claim("sub", subject), new Claim("name", name), new Claim("role", role)], Name, "name", "role"));

    protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(sessions.Find(Context.ReadCookie(Sessions.Cookie)) is { } s
            ? AuthenticateResult.Success(new AuthenticationTicket(Principal(s.Subject, s.Name, s.Role), Name))
            : AuthenticateResult.NoResult());

    protected override Task HandleSignInAsync(ClaimsPrincipal user, AuthenticationProperties? properties)
    {
        var subject = user.FindFirstValue("sub") ?? throw new InvalidOperationException("sub がありません");
        var name = user.FindFirstValue("name") ?? "";
        var role = user.FindFirstValue("role");
        if (role is not ("admin" or "staff")) throw new InvalidOperationException("ロールがありません");
        // 前のログインの控えが残っていれば消す (同じ端末で人を替えてログインし直したとき)
        sessions.Destroy(Context.ReadCookie(Sessions.Cookie));
        var session = sessions.Create(subject, name, role);
        Context.SetCookie(Sessions.Cookie, session.Id, Sessions.Ttl);
        Logger.LogInformation("ログイン: {Name} ({Role})", name == "" ? subject : name, role);
        return Task.CompletedTask;
    }

    protected override Task HandleSignOutAsync(AuthenticationProperties? properties)
    {
        sessions.Destroy(Context.ReadCookie(Sessions.Cookie));
        Context.DeleteCookie(Sessions.Cookie);
        return Task.CompletedTask;
    }
}
