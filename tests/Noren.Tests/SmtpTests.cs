using System.Net;
using System.Net.Sockets;
using System.Text;
using Noren.Services;

namespace Noren.Tests;

/// <summary>
/// 自前の SMTP クライアントとメールの組み立て (SvelteKit のアプリの smtp.test から移した)。
/// STARTTLS は無し (証明書が要る)。本物との TLS の手順は、手で実際の SMTP サーバ (587 番の STARTTLS) に向けて確かめる。
/// </summary>
public class SmtpTests
{
    /// <summary>最低限の SMTP サーバ。受け取ったコマンドと DATA の本文を記録する。</summary>
    sealed class FakeServer : IDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        public List<string> Commands { get; } = [];
        public StringBuilder Data { get; } = new();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public Task Serving { get; }

        public FakeServer()
        {
            listener.Start();
            Serving = Serve();
        }

        async Task Serve()
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteAsync("220 fake ESMTP\r\n");
            var inData = false;
            while (await reader.ReadLineAsync() is { } line)
            {
                if (inData)
                {
                    if (line == ".")
                    {
                        inData = false;
                        await writer.WriteAsync("250 2.0.0 queued\r\n");
                    }
                    else
                    {
                        Data.Append(line).Append("\r\n");
                    }
                    continue;
                }
                Commands.Add(line);
                var verb = line.Split(' ')[0].ToUpperInvariant();
                var n = Commands.Count;
                if (verb == "EHLO") await writer.WriteAsync("250-fake\r\n250-AUTH LOGIN XOAUTH2\r\n250 SIZE 157286400\r\n");
                else if (line == "AUTH LOGIN") await writer.WriteAsync("334 VXNlcm5hbWU6\r\n");
                else if (n >= 2 && Commands[n - 2] == "AUTH LOGIN") await writer.WriteAsync("334 UGFzc3dvcmQ6\r\n");
                else if (n >= 3 && Commands[n - 3] == "AUTH LOGIN")
                    await writer.WriteAsync(line == Convert.ToBase64String("secret"u8)
                        ? "235 2.7.0 Authentication successful\r\n"
                        : "535 5.7.3 Authentication unsuccessful\r\n");
                else if (verb is "MAIL" or "RCPT") await writer.WriteAsync("250 OK\r\n");
                else if (verb == "DATA")
                {
                    inData = true;
                    await writer.WriteAsync("354 go ahead\r\n");
                }
                else if (verb == "QUIT")
                {
                    await writer.WriteAsync("221 bye\r\n");
                    return;
                }
                else await writer.WriteAsync("500 what\r\n");
            }
        }

        public void Dispose() => listener.Stop();
    }

    static string DecodeWords(string s) => string.Concat(s.Split("\r\n ").Select(w =>
        w.StartsWith("=?UTF-8?B?", StringComparison.Ordinal) && w.EndsWith("?=", StringComparison.Ordinal)
            ? Encoding.UTF8.GetString(Convert.FromBase64String(w[10..^2]))
            : w));

    [Test]
    public async Task 日本語の件名は文字の境目で複数のencoded_wordに割れる()
    {
        const string subject = "【Sample Shop】見本のダウンロード商品 をお送りします、ありがとうございます";
        var encoded = Smtp.EncodeHeaderWord(subject);
        foreach (var word in encoded.Split("\r\n "))
            await Assert.That(word.Length).IsLessThanOrEqualTo(75);
        await Assert.That(DecodeWords(encoded)).IsEqualTo(subject);
        // 絵文字 (サロゲートペア) も途中で割らない
        await Assert.That(DecodeWords(Smtp.EncodeHeaderWord(string.Concat(Enumerable.Repeat("🎫あ", 20))))).IsEqualTo(string.Concat(Enumerable.Repeat("🎫あ", 20)));
        await Assert.That(Smtp.EncodeHeaderWord("plain ascii")).IsEqualTo("plain ascii");
    }

    [Test]
    public async Task Fromの表示名だけencodeし_アドレスは残す()
    {
        var mime = Smtp.BuildMime("Sample Shop <shop@example.test>", new MailMessage("buyer@example.test", "件名", "本文"), DateTimeOffset.UnixEpoch, "fixed-id");
        await Assert.That(mime).Contains("From: Sample Shop <shop@example.test>\r\n");
        await Assert.That(mime).Contains("Subject: =?UTF-8?B?5Lu25ZCN?=\r\n");
        await Assert.That(mime).Contains("Message-ID: <fixed-id@example.test>\r\n");
        await Assert.That(mime).Contains("Content-Type: text/plain; charset=utf-8\r\n");
        await Assert.That(mime).DoesNotContain("multipart");
        await Assert.That(Smtp.AddressOf("見本の店 <shop@example.test>")).IsEqualTo("shop@example.test");
        await Assert.That(Smtp.AddressOf("shop@example.test")).IsEqualTo("shop@example.test");
    }

    [Test]
    public async Task EHLO_AUTH_LOGIN_MAIL_RCPT_DATA_QUITの順に話し_添付が届く()
    {
        using var server = new FakeServer();
        var dir = Path.Combine(Path.GetTempPath(), "noren-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "添付.zip");
        byte[] bytes = [0x50, 0x4b, 0x03, 0x04, 0x2e, 0x0a, 0x2e];
        await File.WriteAllBytesAsync(file, bytes);
        await Smtp.Send(
            new SmtpOptions { Host = "127.0.0.1", Port = server.Port, User = "shop@example.test", Password = "secret", From = "Sample <shop@example.test>", StartTls = false },
            new MailMessage("buyer@example.test", "納品", "こんにちは\r\n.先頭がドットの行\r\n", [new Attachment("添付.zip", file)]));
        await server.Serving;
        Directory.Delete(dir, true);

        await Assert.That(Join.Of(server.Commands.Select(c => c.Split(' ')[0])))
            .IsEqualTo("EHLO,AUTH,c2hvcEBleGFtcGxlLnRlc3Q=,c2VjcmV0,MAIL,RCPT,DATA,QUIT");
        await Assert.That(server.Commands).Contains("MAIL FROM:<shop@example.test>");
        await Assert.That(server.Commands).Contains("RCPT TO:<buyer@example.test>");

        var data = server.Data.ToString();
        await Assert.That(data).Contains("Content-Type: multipart/mixed;");
        await Assert.That(data).Contains("filename*=UTF-8''%E6%B7%BB%E4%BB%98.zip");
        // 添付は base64 で元のバイト列に戻る
        var b64 = data.Split("Content-Disposition: attachment")[1].Split("\r\n\r\n")[1].Split("\r\n--")[0];
        await Assert.That(Convert.ToHexString(Convert.FromBase64String(b64.Replace("\r\n", "")))).IsEqualTo(Convert.ToHexString(bytes));
        // 本文は base64 なので、ドットで始まる行はそのまま届く
        var text = data.Split("Content-Transfer-Encoding: base64\r\n\r\n")[1].Split("\r\n--")[0];
        await Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(text.Replace("\r\n", "")))).Contains(".先頭がドットの行");
    }

    [Test]
    public async Task 認証に失敗したら投げる()
    {
        using var server = new FakeServer();
        await Assert.That(() => Smtp.Send(
                new SmtpOptions { Host = "127.0.0.1", Port = server.Port, User = "x", Password = "wrong", From = "a@b", StartTls = false },
                new MailMessage("c@d", "s", "t")))
            .Throws<Exception>().WithMessageContaining("535");
    }

    [Test]
    public async Task saasは答えの文を出さず_番号だけを投げる()
    {
        using var server = new FakeServer();
        await Assert.That(() => Smtp.Send(
                new SmtpOptions { Host = "127.0.0.1", Port = server.Port, User = "x", Password = "wrong", From = "a@b", StartTls = false, Redact = true },
                new MailMessage("c@d", "s", "t")))
            .Throws<Exception>().WithMessage("SMTP AUTH LOGIN (password): 535");
    }

    [Test]
    public async Task 表示名はASCIIでも語にし_ReplyToを付け_件名の改行は空白()
    {
        var mime = Smtp.BuildMime("noreply@mail.test", new MailMessage("buyer@example.test", "【店】\r\n商品\n名", "本文"), DateTimeOffset.UnixEpoch, "id",
            fromName: "Evil \"<x@evil.test>\", (via Noren)", replyTo: "shop@example.test");
        var from = mime.Split("\r\n").First(l => l.StartsWith("From: ", StringComparison.Ordinal));
        await Assert.That(from).StartsWith("From: =?UTF-8?B?");
        await Assert.That(from).EndsWith(" <noreply@mail.test>");
        await Assert.That(DecodeWords(from[6..from.LastIndexOf(" <", StringComparison.Ordinal)])).IsEqualTo("Evil \"<x@evil.test>\", (via Noren)");
        await Assert.That(mime).Contains("\r\nReply-To: <shop@example.test>\r\n");
        var subject = mime.Split("\r\n").First(l => l.StartsWith("Subject: ", StringComparison.Ordinal));
        await Assert.That(DecodeWords(subject[9..])).IsEqualTo("【店】 商品 名");
    }

    [Test]
    public async Task 件名に改行があっても送り_ReplyToの改行は断る()
    {
        using var server = new FakeServer();
        await Smtp.Send(new SmtpOptions { Host = "127.0.0.1", Port = server.Port, From = "a@b.test", StartTls = false }, new MailMessage("c@d.test", "a\nb", "t"));
        await server.Serving;
        await Assert.That(server.Data.ToString()).Contains("Subject: a b\r\n");
        await Assert.That(() => Smtp.Send(new SmtpOptions { Host = "127.0.0.1", Port = 1, From = "a@b.test", ReplyTo = "x@y.test\r\nBcc: z@z.test" }, new MailMessage("c@d.test", "s", "t")))
            .Throws<ArgumentException>();
    }

    [Test]
    public async Task saasの差出人の名前とReplyTo()
    {
        await Assert.That(SaasMail.ShopName("見本の店", "Noren")).IsEqualTo("見本の店 (via Noren)");
        // 名前が消えればサービスの名前だけ
        await Assert.That(SaasMail.ShopName("<@>", "Noren")).IsEqualTo("Noren");
        // 制御・向きの文字・区切り・@<> を除く
        await Assert.That(SaasMail.Clean($"a{(char)0x202E}b{(char)0x200B}c{(char)0x2028}d{(char)13}{(char)10}e@f<g>")).IsEqualTo("abcdefg");
        // 64 文字まで (サロゲートペアを割らない)
        await Assert.That(SaasMail.Clean(string.Concat(Enumerable.Repeat("🎫", 70)))).IsEqualTo(string.Concat(Enumerable.Repeat("🎫", 64)));
        await Assert.That(SaasMail.ReplyTo("Shop@Example.test")).IsEqualTo("shop@example.test");
        foreach (var bad in new[] { "", "a,b@x.test", "a>(@x.test", "a\"b@x.test", "info@例え.jp", "a@b" })
            await Assert.That(SaasMail.ReplyTo(bad)).IsNull().Because(bad);
    }
}
