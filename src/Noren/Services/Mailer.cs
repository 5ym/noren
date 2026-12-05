using System.Globalization;
using Noren.Data;
using Noren.Domain;

namespace Noren.Services;

/// <summary>メールを 1 通送る。テストは差し替える。</summary>
public interface IMailSender
{
    Task Send(MailMessage message, CancellationToken ct = default);
}

/// <summary>
/// 環境変数の SMTP で 1 通送る。SMTP_HOST が空なら送らず、中身をログに出すだけ
/// (手元の開発用)。差出人は MAIL_FROM、無ければ店の問い合わせ先。
/// </summary>
public sealed class SmtpSender(Settings settings, ILogger<SmtpSender> log) : IMailSender
{
    public async Task Send(MailMessage message, CancellationToken ct = default)
    {
        var host = Env.Get("SMTP_HOST");
        var from = Env.Get("MAIL_FROM") ?? settings.Shop().Email;
        if (host is null)
        {
            log.LogInformation("[mail] SMTP_HOST が空なので送っていません: from={From} to={To} subject={Subject} attachments={Files}\n{Text}",
                from, message.To, message.Subject, string.Join(", ", (message.Attachments ?? []).Select(a => a.FileName)), message.Text);
            return;
        }
        if (from == "") throw new InvalidOperationException("MAIL_FROM (または店の問い合わせ先) が設定されていません");
        await Smtp.Send(new SmtpOptions
        {
            Host = host,
            Port = int.TryParse(Env.Get("SMTP_PORT"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 587,
            User = Env.Get("SMTP_USER"),
            Password = Environment.GetEnvironmentVariable("SMTP_PASSWORD"),
            From = from,
            StartTls = Env.Get("SMTP_STARTTLS") != "false",
        }, message, ct);
    }
}

/// <summary>
/// saas のプラットフォームから送るメール (店の無い auth. のログインのメール)。SES の PR 16 までは送らない
/// (docs/saas.md の「PR 11a」。なので saas の買う人のログインは検証の環境だけ)。
/// 中身 (コードとリンク) は SAAS_BASE_DOMAIN が localhost (手元と e2e) のときだけログに出す (ログを読める人がログインできないため)
/// </summary>
public sealed class PlatformMail(SaasConfig saas, ILogger<PlatformMail> log) : IMailSender
{
    /// <summary>DI の鍵 (店の IMailSender は scoped の SmtpSender)</summary>
    public const string Key = "platform";

    public Task Send(MailMessage message, CancellationToken ct = default)
    {
        // 宛先 (客のアドレス) はログに出さない。本文はコードとリンクと店の host だけで、改行は 1 行にまとめる (ログの行を偽らせない)
        if (saas.Scheme == "http") log.LogWarning("[mail] saas のメールはまだ送りません (PR 16): {Text}", OneLine(message.Subject + " / " + message.Text));
        else log.LogWarning("[mail] saas のメールはまだ送りません (PR 16)。中身は SAAS_BASE_DOMAIN が localhost のときだけ出します");
        return Task.CompletedTask;
    }

    static string OneLine(string s) => s.Replace("\r", "", StringComparison.Ordinal).Replace("\n", " / ", StringComparison.Ordinal);
}

/// <summary>注文の控えのメール。</summary>
public sealed class Deliverer(Settings settings, Products products, IMailSender sender)
{
    /// <summary>
    /// 添付にするのはここまで。送る側の上限は SMTP サーバ次第で、受け取る側の
    /// 上限も分からない (Gmail は 25MB)。これを超える商品はリンクだけ送る。
    /// </summary>
    const long AttachLimit = 20 * 1024 * 1024;

    /// <summary>注文に入っているダウンロード商品のファイル。商品が消えた・ファイルが無いなら投げる</summary>
    List<(string Slug, string File, string Path)> Files(Order order)
    {
        var list = new List<(string, string, string)>();
        foreach (var item in order.Items)
        {
            if (item.Kind != Kind.Download) continue;
            var product = products.Get(item.ProductSlug) ?? throw new InvalidOperationException($"商品 {item.ProductSlug} がありません");
            if (product.Files.Count == 0) throw new InvalidOperationException($"商品 {item.ProductSlug} にファイルがありません");
            list.AddRange(product.Files.Select(f => (product.Slug, f, products.FilePath(product.Slug, f))));
        }
        return list;
    }

    /// <summary>
    /// 客に注文の控えを送り、店にも控えを送る。ダウンロード商品はファイルを添付 (合計 20MB まで)
    /// し、リンクも書く。会場で渡すものは、QR が出る注文ページのリンクを書く。
    /// どちらかで失敗したら投げる (Webhook なら Stripe に 500 を返して再送させる)。
    /// </summary>
    public async Task Deliver(Order order, string origin, CancellationToken ct = default)
    {
        if (order.Email is null) throw new InvalidOperationException($"注文 {order.Id} に送り先がありません");
        var s = settings.Shop();
        var files = Files(order);
        var total = files.Sum(f => new FileInfo(f.Path).Length);
        List<Attachment> attachments = files.Count > 0 && total <= AttachLimit
            ? files.Select(f => new Attachment(f.File, f.Path)).ToList()
            : [];
        var onSite = order.NeedsHanding;
        var word = order.HandWord;
        var unpaid = order.Status == Status.Unpaid;
        var firstName = order.Items.Count > 0 ? order.Items[0].ProductName : "";
        var subject = files.Count > 0 && !onSite
            ? $"【{s.Name}】{firstName} をお送りします"
            : unpaid ? $"【{s.Name}】ご予約を承りました" : $"【{s.Name}】ご注文を承りました";

        var text = new List<string>
        {
            $"{order.Name ?? ""} 様",
            "",
            $"{s.Name} をご利用いただきありがとうございます。ご注文の内容です。",
            "",
        };
        text.AddRange(order.Items.Select(i => $"  {i.Label} × {i.Count}  {Catalog.Yen(i.Price * i.Count)}"));
        text.Add($"  合計 {Catalog.Yen(order.Amount)}({(unpaid ? "当日、会場でお支払い" : order.Amount == 0 ? "無料" : "お支払い済み")})");
        text.Add("");
        if (files.Count > 0)
        {
            text.Add(attachments.Count > 0
                ? "ファイルはこのメールに添付しています。添付が開けない場合は、下記からもダウンロードできます。"
                : "ファイルは下記からダウンロードしてください。");
            text.Add($"(リンクは {ShopDefaults.DownloadDays} 日間有効です)");
            text.Add("");
            text.AddRange(files.Select(f => Site.DownloadUrl(origin, order, f.Slug, f.File)));
            text.Add("");
        }
        if (onSite)
        {
            text.Add($"{word}のときは、下の注文ページに出る QR コードを会場のスタッフにお見せください。");
            if (unpaid) text.Add($"{word}のときに、現金で {Catalog.Yen(order.Amount)} をお支払いください。");
            text.Add("");
        }
        text.Add("注文ページ:");
        text.Add(Site.OrderUrl(origin, order));
        text.Add("(このリンクを知っている人は誰でも注文を見られます。人に転送しないでください)");
        text.Add("");
        if (s.Email != "")
        {
            text.Add($"ご不明な点は {s.Email} までご連絡ください。");
            text.Add("");
        }
        text.Add(s.Name);
        text.Add(origin);
        await sender.Send(new MailMessage(order.Email, subject, string.Join("\n", text), attachments), ct);

        var to = settings.ShopMailTo();
        if (to == "") return;
        var copy = order.Items.Select(i => $"{i.Label} × {i.Count}").ToList();
        copy.Add($"金額: {Catalog.Yen(order.Amount)}");
        copy.Add($"支払い: {Method.Label(order.Method)}{(unpaid ? "(当日払い・未払い)" : "")}");
        copy.Add($"購入者: {order.Name ?? "(名前なし)"} <{order.Email}>");
        copy.Add($"日時: {Site.JstDateTime(order.CreatedAt)}");
        if (files.Count > 0) copy.Add($"添付: {(attachments.Count > 0 ? "あり" : $"なし(合計 {total} バイト、リンクのみ)")}");
        if (order.SessionId is { } sid)
        {
            copy.Add($"Checkout Session: {sid}");
            copy.Add($"Stripe: https://dashboard.stripe.com/payments?query={Uri.EscapeDataString(sid)}");
        }
        copy.Add($"管理画面: {origin}/admin/orders");
        await sender.Send(new MailMessage(to,
            $"【{(unpaid ? "予約" : "注文")}】{firstName} {Catalog.Yen(order.Amount)} {order.Email}",
            string.Join("\n", copy)), ct);
    }
}
