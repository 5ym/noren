namespace Noren.Data;

/// <summary>ログインの控え。DB の session の 1 行。</summary>
public sealed record Session
{
    public string Id { get; init; } = "";
    public string Subject { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>admin か staff</summary>
    public string Role { get; init; } = "";
    public long ExpiresAt { get; init; }
}

/// <summary>ログインの控えを DB に持つ。SvelteKit のアプリと同じテーブル・同じクッキーなので、入れ替えてもログインし直さずに使える。</summary>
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

    public Session Create(string subject, string name, string role)
    {
        var id = Rand.Token();
        var now = Clock.Now();
        var expiresAt = now + (long)Ttl.TotalMilliseconds;
        using var c = db.Open();
        c.Execute("INSERT INTO session (id, subject, name, role, createdAt, expiresAt) VALUES (@id, @subject, @name, @role, @now, @expiresAt)",
            new { id, subject, name, role, now, expiresAt });
        // ついでに切れたものを片付ける
        c.Execute("DELETE FROM session WHERE expiresAt <= @now", new { now });
        return new Session { Id = id, Subject = subject, Name = name, Role = role, ExpiresAt = expiresAt };
    }

    /// <summary>生きている控えだけ返す</summary>
    public Session? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        using var c = db.Open();
        var row = c.QuerySingleOrDefault<Session>(
            "SELECT id AS Id, subject AS Subject, name AS Name, role AS Role, expiresAt AS ExpiresAt FROM session WHERE id = @id", new { id });
        if (row is null || row.ExpiresAt <= Clock.Now()) return null;
        return row.Role is "admin" or "staff" ? row : null;
    }

    public void Destroy(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        using var c = db.Open();
        c.Execute("DELETE FROM session WHERE id = @id", new { id });
    }
}
