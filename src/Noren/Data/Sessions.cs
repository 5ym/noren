using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace Noren.Data;

/// <summary>ログインの控え。DB の login の 1 行。Id はクッキーに入れるトークン (作ったときだけ入る)</summary>
public sealed record Session
{
    public string Id { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>admin か staff</summary>
    public string Role { get; init; } = "";
    public long ExpiresAt { get; init; }
}

/// <summary>
/// ログインの控えを DB に持つ。DB にはトークンの SHA-256 だけを書く (DB が漏れても控えを使えない)。
/// トークンは 256 ビットの乱数なので、ソルトは要らない
/// </summary>
public sealed class Sessions(Db db)
{
    /// <summary>クッキーの名前。`__Host-` は http のときに付けられないので素の名前</summary>
    public const string Cookie = "noren_session";
    /// <summary>控えの寿命。7 日。スタッフの端末は共用されがちなので長くしすぎない</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    /// <summary>ログインの控えのクッキー。JS から読めず、他所からの POST や埋め込みには付かない (Lax)</summary>
    public static CookieOptions CookieOptions(HttpRequest request, TimeSpan maxAge) => new()
    {
        Path = "/",
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = request.IsHttps,
        MaxAge = maxAge,
    };

    /// <summary>DB に書くトークンのハッシュ</summary>
    public static string Hash(string token) => Base64UrlEncoder.Encode(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public Session Create(string subject, string name, string role)
    {
        var token = Rand.Token();
        var now = Clock.Now();
        var expiresAt = now + (long)Ttl.TotalMilliseconds;
        using var c = db.Open();
        c.Execute("INSERT INTO login (tokenHash, subject, name, role, createdAt, expiresAt) VALUES (@hash, @subject, @name, @role, @now, @expiresAt)",
            new { hash = Hash(token), subject, name, role, now, expiresAt });
        // ついでに切れたものを片付ける
        c.Execute("DELETE FROM login WHERE expiresAt <= @now", new { now });
        return new Session { Id = token, Subject = subject, Name = name, Role = role, ExpiresAt = expiresAt };
    }

    /// <summary>生きている控えだけ返す</summary>
    public Session? Find(string? token)
    {
        if (string.IsNullOrEmpty(token)) return null;
        using var c = db.Open();
        var row = c.QuerySingleOrDefault<Session>(
            "SELECT subject AS Subject, name AS Name, role AS Role, expiresAt AS ExpiresAt FROM login WHERE tokenHash = @hash", new { hash = Hash(token) });
        if (row is null || row.ExpiresAt <= Clock.Now()) return null;
        return row.Role is "admin" or "staff" ? row : null;
    }

    public void Destroy(string? token)
    {
        if (string.IsNullOrEmpty(token)) return;
        using var c = db.Open();
        c.Execute("DELETE FROM login WHERE tokenHash = @hash", new { hash = Hash(token) });
    }
}
