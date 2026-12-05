using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Noren.Services;

public sealed record Attachment(string FileName, string Path);

public sealed record MailMessage(string To, string Subject, string Text, IReadOnlyList<Attachment>? Attachments = null);

public sealed record SmtpOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = 587;
    /// <summary>無ければ認証しない (手元の捕まえ用サーバ向け)</summary>
    public string? User { get; init; }
    public string? Password { get; init; }
    /// <summary>"Name &lt;addr&gt;" でも addr だけでもよい</summary>
    public required string From { get; init; }
    /// <summary>587 の既定は true。テスト用の平文サーバに向けるときだけ false</summary>
    public bool StartTls { get; init; } = true;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);
    /// <summary>From の表示名。あれば From は「必ず encoded-word にした表示名 &lt;From のアドレス&gt;」(saas。docs/saas.md の「PR 16」)</summary>
    public string? FromName { get; init; }
    /// <summary>Reply-To のアドレス (saas の店の問い合わせ先)</summary>
    public string? ReplyTo { get; init; }
    /// <summary>失敗の例外にサーバの答えの文を入れず、段階と番号だけにする (saas。SES の答えに宛先が入ることがある)</summary>
    public bool Redact { get; init; }
}

/// <summary>
/// SMTP サーバ (送信用のリレー) に 1 通渡すためだけのクライアント。使うのはこの経路ひとつなので、
/// MailKit などは使わずに自前で書いた。
///
/// 流れは EHLO → STARTTLS → EHLO → AUTH LOGIN → MAIL FROM → RCPT TO → DATA → QUIT。
/// 認証は AUTH LOGIN だけ (Exchange Online が広告するのが LOGIN と XOAUTH2 だけで、
/// 多くのサーバも LOGIN を受ける)。465 番は最初から TLS (implicit TLS)。
/// SMTP_USER が空なら認証しない (手元の捕まえ用サーバや、IP で許可するリレー向け)。
/// </summary>
public static partial class Smtp
{
    [GeneratedRegex(@"<([^>]+)>\s*$")]
    private static partial Regex AngleAddress();

    [GeneratedRegex(@"^(.*?)\s*<([^>]+)>\s*$")]
    private static partial Regex Mailbox();

    [GeneratedRegex(@"[^\x20-\x7e]")]
    private static partial Regex NonAscii();

    [GeneratedRegex(@"(^|\r\n)\.")]
    private static partial Regex LeadingDot();

    /// <summary>"Name &lt;addr&gt;" から addr を、無ければそのまま。</summary>
    public static string AddressOf(string mailbox)
    {
        var m = AngleAddress().Match(mailbox);
        return (m.Success ? m.Groups[1].Value : mailbox).Trim();
    }

    static string Base64Lines(byte[] data)
    {
        var b64 = Convert.ToBase64String(data);
        var sb = new StringBuilder();
        for (var i = 0; i < b64.Length; i += 76)
        {
            if (i > 0) sb.Append("\r\n");
            sb.Append(b64, i, Math.Min(76, b64.Length - i));
        }
        return sb.ToString();
    }

    /// <summary>
    /// RFC 2047 の encoded-word。ASCII だけならそのまま (always なら ASCII でも語にする)。1 語 75 文字までなので、
    /// 長い件名は文字の境目で切って複数の語にする (バイトを途中で切ると文字が壊れる)。
    /// </summary>
    public static string EncodeHeaderWord(string value, bool always = false)
    {
        if (!always && !NonAscii().IsMatch(value)) return value;
        var words = new List<string>();
        var chunk = new StringBuilder();
        var e = StringInfoElements(value);
        foreach (var ch in e)
        {
            // base64 は 3 バイト → 4 文字。"=?UTF-8?B?" と "?=" の 12 文字を引いて 45 バイトまで
            if (Encoding.UTF8.GetByteCount(chunk + ch) > 45)
            {
                words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(chunk.ToString()))}?=");
                chunk.Clear();
            }
            chunk.Append(ch);
        }
        if (chunk.Length > 0) words.Add($"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(chunk.ToString()))}?=");
        return string.Join("\r\n ", words);
    }

    /// <summary>コードポイントごとに分ける (サロゲートペアを分けない。JS の for…of と同じ)。</summary>
    static IEnumerable<string> StringInfoElements(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                yield return s.Substring(i, 2);
                i++;
            }
            else yield return s[i].ToString();
        }
    }

    /// <summary>"Name &lt;addr&gt;" の Name 部分だけ encoded-word にする。</summary>
    static string EncodeMailbox(string mailbox)
    {
        var m = Mailbox().Match(mailbox);
        if (!m.Success || m.Groups[1].Value == "") return mailbox.Trim();
        return $"{EncodeHeaderWord(m.Groups[1].Value.Trim('"'))} <{m.Groups[2].Value}>";
    }

    /// <summary>ASCII だけ残した filename。filename* を読めない古いメールソフト向けの控え。</summary>
    static string AsciiName(string name) => NonAscii().Replace(name, "_").Replace('"', '\'');

    /// <summary>encodeURIComponent と同じ (RFC 5987 の filename*)。</summary>
    static string UriComponent(string s) =>
        Uri.EscapeDataString(s).Replace("%21", "!").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")").Replace("%2A", "*");

    /// <summary>メール本文 (ヘッダ込み) を組む。本文は base64 の text/plain、添付は application/octet-stream。行末は CRLF。</summary>
    public static string BuildMime(string from, MailMessage message, DateTimeOffset? now = null, string? id = null, string? fromName = null, string? replyTo = null)
    {
        var attachments = message.Attachments ?? [];
        id ??= Guid.NewGuid().ToString();
        var at = AddressOf(from).Split('@');
        var domain = at.Length > 1 ? at[1] : "localhost";
        var headers = new List<string>
        {
            // 表示名は ASCII でも語にする (店の名前の " や < や , でアドレスを偽らせない。docs/saas.md の「PR 16」)
            fromName is null ? $"From: {EncodeMailbox(from)}" : $"From: {EncodeHeaderWord(fromName, always: true)} <{AddressOf(from)}>",
            $"To: {EncodeMailbox(message.To)}",
            $"Subject: {EncodeHeaderWord(OneLine(message.Subject))}",
            $"Date: {(now ?? DateTimeOffset.UtcNow).ToUniversalTime().ToString("r")}",
            $"Message-ID: <{id}@{domain}>",
            "MIME-Version: 1.0",
        };
        if (replyTo is not null) headers.Add($"Reply-To: <{replyTo}>");
        var textPart = string.Join("\r\n",
            "Content-Type: text/plain; charset=utf-8",
            "Content-Transfer-Encoding: base64",
            "",
            Base64Lines(Encoding.UTF8.GetBytes(message.Text)));
        if (attachments.Count == 0) return $"{string.Join("\r\n", headers)}\r\n{textPart}\r\n";

        var boundary = $"=_noren_{id.Replace("-", "")}";
        var parts = new List<string> { textPart };
        parts.AddRange(attachments.Select(a => string.Join("\r\n",
            $"Content-Type: application/octet-stream; name=\"{AsciiName(a.FileName)}\"",
            "Content-Transfer-Encoding: base64",
            $"Content-Disposition: attachment; filename=\"{AsciiName(a.FileName)}\";",
            $" filename*=UTF-8''{UriComponent(a.FileName)}",
            "",
            Base64Lines(File.ReadAllBytes(a.Path)))));
        var all = new List<string>(headers)
        {
            $"Content-Type: multipart/mixed; boundary=\"{boundary}\"",
            "",
            "This is a multi-part message in MIME format.",
        };
        all.AddRange(parts.Select(p => $"--{boundary}\r\n{p}"));
        all.Add($"--{boundary}--");
        all.Add("");
        return string.Join("\r\n", all);
    }

    /// <summary>DATA の中で "." だけの行は終端なので、先頭が "." の行は ".." にする (透過性)。</summary>
    public static string DotStuff(string body) => LeadingDot().Replace(body, "$1..");

    /// <summary>件名の改行は空白にする (店や商品の名前に改行が入っても注文のメールを止めない。docs/saas.md の「PR 16」)</summary>
    static string OneLine(string s) => s.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');

    /// <summary>失敗の文。redact ならサーバの答えの文を入れない</summary>
    static string Fail(string label, int code, List<string> lines, bool redact) =>
        redact ? $"SMTP {label}: {code}" : $"SMTP {label}: {code} {string.Join(" / ", lines)}";

    sealed class Connection(Stream stream, bool redact) : IDisposable
    {
        Stream stream = stream;
        StreamReader reader = new(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true);

        public async Task<(int Code, List<string> Lines)> Read(CancellationToken ct)
        {
            var lines = new List<string>();
            for (; ; )
            {
                var line = await reader.ReadLineAsync(ct) ?? throw new IOException("SMTP: サーバが接続を閉じました");
                lines.Add(line.Length > 4 ? line[4..] : "");
                // "250-" は続きがある、"250 " で終わり。3 桁だけの行もある
                if (line.Length < 4 || line[3] == ' ')
                    return (int.Parse(line[..Math.Min(3, line.Length)], System.Globalization.CultureInfo.InvariantCulture), lines);
            }
        }

        public async Task Write(string data, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(data);
            await stream.WriteAsync(bytes, ct);
            await stream.FlushAsync(ct);
        }

        /// <summary>
        /// コマンドを送って応答を待つ。期待した code でなければ投げる。エラーに出すのは
        /// 固定の label だけで、送った行 (パスワードや宛先が入る) は出さない。
        /// </summary>
        public async Task Command(string line, int[] expect, string label, CancellationToken ct)
        {
            await Write(line + "\r\n", ct);
            var (code, lines) = await Read(ct);
            if (!expect.Contains(code)) throw new IOException(Fail(label, code, lines, redact));
        }

        public async Task UpgradeToTls(string host, CancellationToken ct)
        {
            var ssl = new SslStream(stream);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, ct);
            stream = ssl;
            reader = new StreamReader(ssl, new UTF8Encoding(false), false, 1024, leaveOpen: true);
        }

        public void Dispose()
        {
            reader.Dispose();
            stream.Dispose();
        }
    }

    public static async Task Send(SmtpOptions options, MailMessage message, CancellationToken ct = default)
    {
        // 宛先・差出人・Reply-To に改行があると、SMTP のコマンドやメールのヘッダを差し込まれる。組む前に断る (件名の改行は空白にする)
        foreach (var (name, value) in new[] { ("To", message.To), ("From", options.From), ("Reply-To", options.ReplyTo ?? "") })
            if (value.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new ArgumentException($"SMTP: {name} に改行は入れられません");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.Timeout);
        var token = timeout.Token;
        var tcp = new TcpClient();
        await tcp.ConnectAsync(options.Host, options.Port, token);
        Stream stream = tcp.GetStream();
        var implicitTls = options.Port == 465;
        if (implicitTls)
        {
            var ssl = new SslStream(stream);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = options.Host }, token);
            stream = ssl;
        }
        using var conn = new Connection(stream, options.Redact);
        using var _ = tcp;
        var me = System.Net.Dns.GetHostName() is { Length: > 0 } h ? h : "localhost";
        var greeting = await conn.Read(token);
        if (greeting.Code != 220) throw new IOException(Fail("greeting", greeting.Code, greeting.Lines, options.Redact));
        await conn.Command($"EHLO {me}", [250], "EHLO", token);
        if (!implicitTls && options.StartTls)
        {
            await conn.Command("STARTTLS", [220], "STARTTLS", token);
            await conn.UpgradeToTls(options.Host, token);
            await conn.Command($"EHLO {me}", [250], "EHLO", token);
        }
        if (!string.IsNullOrEmpty(options.User))
        {
            await conn.Command("AUTH LOGIN", [334], "AUTH LOGIN", token);
            await conn.Command(Convert.ToBase64String(Encoding.UTF8.GetBytes(options.User)), [334], "AUTH LOGIN (user)", token);
            // ログにパスワードが出ないよう、ラベルは固定の文字列
            await conn.Command(Convert.ToBase64String(Encoding.UTF8.GetBytes(options.Password ?? "")), [235], "AUTH LOGIN (password)", token);
        }
        await conn.Command($"MAIL FROM:<{AddressOf(options.From)}>", [250], "MAIL FROM", token);
        await conn.Command($"RCPT TO:<{AddressOf(message.To)}>", [250, 251], "RCPT TO", token);
        await conn.Command("DATA", [354], "DATA", token);
        await conn.Write($"{DotStuff(BuildMime(options.From, message, fromName: options.FromName, replyTo: options.ReplyTo))}\r\n.\r\n", token);
        var accepted = await conn.Read(token);
        if (accepted.Code != 250) throw new IOException(Fail("DATA", accepted.Code, accepted.Lines, options.Redact));
        try
        {
            await conn.Command("QUIT", [221], "QUIT", token);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // 受理された後なので、QUIT の失敗は結果を変えない
        }
    }
}
