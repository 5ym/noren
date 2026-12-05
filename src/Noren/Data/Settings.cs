using System.Text.Json;
using System.Text.RegularExpressions;
using Noren.Domain;

namespace Noren.Data;

/// <summary>管理画面に返す、人が読む失敗。</summary>
public sealed class SettingsException(string message) : Exception(message);

/// <summary>店の情報 (管理画面の「お店の設定」)。DB の setting に持つ。</summary>
public sealed partial class Settings(Db db)
{
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"^(.+?)\s+(\S+)$")]
    private static partial Regex LinkLine();

    [GeneratedRegex(@"^https?://[^\s]+$", RegexOptions.IgnoreCase)]
    private static partial Regex HttpUrl();

    sealed record Row
    {
        public string Key { get; init; } = "";
        public string Value { get; init; } = "";
    }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    Dictionary<string, string> ReadAll()
    {
        using var c = db.Open();
        return c.Query<Row>("SELECT key AS Key, value AS Value FROM setting").ToDictionary(r => r.Key, r => r.Value);
    }

    /// <summary>店の情報。まだ設定していない項目は見本の値。毎回 DB から読む (安い)</summary>
    public Shop Shop() => ShopOf(ReadAll());

    /// <summary>setting の行から店の情報を組む。無い項目は見本の値 (取り込みも同じ組み方で読む)</summary>
    internal static Shop ShopOf(IReadOnlyDictionary<string, string> all)
    {
        var d = ShopDefaults.Value;
        IReadOnlyList<ShopLink> links = d.Links;
        if (all.TryGetValue("links", out var rawLinks))
        {
            try
            {
                links = JsonSerializer.Deserialize<List<ShopLink>>(rawLinks, Json) ?? [];
            }
            catch (JsonException)
            {
                links = [];
            }
        }
        var tokushoho = new Dictionary<string, string>(d.Tokushoho);
        foreach (var (key, _) in ShopDefaults.TokushohoRows)
        {
            if (all.TryGetValue($"tokushoho.{key}", out var v)) tokushoho[key] = v;
        }
        string? Read(string k) => all.GetValueOrDefault(k);
        return new Shop
        {
            Name = Read("name") is { Length: > 0 } n ? n : d.Name,
            Tagline = Read("tagline") ?? d.Tagline,
            Email = Read("email") ?? d.Email,
            Owner = Read("owner") ?? d.Owner,
            Links = links,
            AboutHtml = Read("aboutHtml") ?? d.AboutHtml,
            Tokushoho = tokushoho,
            ContactPrivate = Read("tokushoho.private") == "1",
        };
    }

    /// <summary>1 行に「ラベル URL」。http(s) のものだけ</summary>
    public static List<ShopLink> ParseLinks(string text)
    {
        var links = new List<ShopLink>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line == "") continue;
            var m = LinkLine().Match(line);
            if (!m.Success || !HttpUrl().IsMatch(m.Groups[2].Value))
                throw new SettingsException($"リンクは 1 行に「ラベル https://…」の形で書いてください: {line}");
            links.Add(new ShopLink(m.Groups[1].Value.Trim(), m.Groups[2].Value));
        }
        if (links.Count > 10) throw new SettingsException("リンクは 10 個までです");
        return links;
    }

    static string Str(string? v, int max, string label)
    {
        var s = (v ?? "").Replace("\r\n", "\n").Trim();
        if (s.Length > max) throw new SettingsException($"{label}は {max} 文字までにしてください");
        return s;
    }

    /// <summary>フォームの値を確かめて保存する。form は欄の name から値を返す。</summary>
    public void Save(Func<string, string?> form)
    {
        var values = Validate(form);
        db.Tx((c, tx) => WriteIn(c, tx, values));
    }

    /// <summary>管理画面が店の情報から出すフォームの値 (取り込みは古い DB の設定をこれで保存と同じ確かめに通す)</summary>
    internal static Func<string, string?> FormOf(Shop shop) => name => name switch
    {
        "name" => shop.Name,
        "tagline" => shop.Tagline,
        "email" => shop.Email,
        "owner" => shop.Owner,
        "links" => string.Join("\n", shop.Links.Select(l => $"{l.Label} {l.Href}")),
        "aboutHtml" => shop.AboutHtml,
        "tokushoho.private" => shop.ContactPrivate ? "1" : null,
        _ when name.StartsWith("tokushoho.", StringComparison.Ordinal) => shop.Tokushoho.GetValueOrDefault(name["tokushoho.".Length..], ""),
        _ => null,
    };

    /// <summary>呼ぶ側のトランザクションの中で設定を書く (同じ key は上書き)</summary>
    internal static void WriteIn(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction tx, IEnumerable<(string Key, string Value)> values)
    {
        foreach (var (k, v) in values)
        {
            c.Execute(
                "INSERT INTO setting (key, value) VALUES (@k, @v) ON CONFLICT(key) DO UPDATE SET value = excluded.value",
                new { k, v }, tx);
        }
    }

    /// <summary>フォームの値を確かめ、書く値にする。通らなければ SettingsException</summary>
    internal static List<(string Key, string Value)> Validate(Func<string, string?> form)
    {
        var name = Str(form("name"), 60, "店の名前");
        if (name == "") throw new SettingsException("店の名前を入れてください");
        var email = Str(form("email"), 200, "問い合わせ先");
        if (email != "" && !EmailPattern().IsMatch(email))
            throw new SettingsException("問い合わせ先はメールアドレスで入れてください");
        var values = new List<(string, string)>
        {
            ("name", name),
            ("tagline", Str(form("tagline"), 300, "一言")),
            ("email", email),
            ("owner", Str(form("owner"), 60, "運営者")),
            ("links", JsonSerializer.Serialize(ParseLinks(form("links") ?? ""), Json)),
            ("aboutHtml", RichText.Sanitize(form("aboutHtml") ?? "")),
        };
        // 所在地と電話番号を公開しない (docs/saas.md の「PR 17b」)。開示の請求の宛先が要るので、問い合わせ先が空なら断る
        var contactPrivate = form("tokushoho.private") is "on" or "1";
        if (contactPrivate && email == "")
            throw new SettingsException("所在地と電話番号を公開しないときは、請求の宛先になる問い合わせ先を入れてください");
        values.Add(("tokushoho.private", contactPrivate ? "1" : ""));
        foreach (var (key, label) in ShopDefaults.TokushohoRows)
            values.Add(($"tokushoho.{key}", Str(form($"tokushoho.{key}"), 1000, label)));
        return values;
    }

    /// <summary>店の控えの宛先。SHOP_MAIL_TO が無ければ問い合わせ先</summary>
    public string ShopMailTo() => Env.Get("SHOP_MAIL_TO") ?? Shop().Email;
}
