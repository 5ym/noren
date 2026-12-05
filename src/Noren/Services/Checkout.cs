using System.Globalization;
using System.Text.Json.Nodes;
using Noren.Data;
using Noren.Domain;

namespace Noren.Services;

/// <summary>客の注文の入口。Stripe Checkout へ進めるか、Stripe を通さない予約・申し込みにする。</summary>
public sealed class Checkout(Orders orders, StripeApi stripe, Deliverer deliverer, Notifier notifier, ILogger<Checkout> log)
{
    /// <summary>同じメールアドレスで、この時間 (ms) のあいだに受ける予約・申し込みの数</summary>
    const long ReserveWindow = 60 * 60 * 1000;
    const int ReserveLimit = 5;

    /// <summary>
    /// Stripe を通さない注文。値段が 0 の商品は「申し込み」(そのまま支払い済み)、
    /// 当日払いを受ける商品は「予約」(当日払い・未払い。会場で現金を受けたら支払い済み)。
    /// 連絡先はこちらのフォームで聞き、注文ページのリンクをメールで送る。
    /// メールが送れなくても注文は残す (画面はそのまま注文ページへ進むので、客は QR を持てる)。
    /// </summary>
    public async Task<Order> Reserve(ProductView product, List<Orders.NewItem> items, (string Email, string Name) contact, string origin)
    {
        var free = product.Price == 0;
        if (!free && (!product.Product.PayOnSite || product.Kind == Kind.Download))
            throw new SelectionException("この商品は当日払いの予約を受けていません");
        // 認証の無い入口なので、同じアドレス宛の連投 (他人のアドレスへの大量のメール) を止める
        if (orders.RecentReservations(contact.Email, ReserveWindow) >= ReserveLimit)
            throw new SelectionException("このメールアドレスでの予約が続いています。しばらくしてからお試しください");
        var order = orders.Create(new()
        {
            Channel = Channel.Online,
            Method = free ? "free" : "cash",
            Status = free ? Status.Paid : Status.Unpaid,
            Email = contact.Email,
            Name = contact.Name,
            Items = items,
        });
        var summary = $"**{string.Join("・", order.Items.Select(i => i.Label))}** {Catalog.Yen(order.Amount)} / {contact.Email}";
        try
        {
            await deliverer.Deliver(order, origin);
            orders.MarkMailed(order.Id);
            notifier.Send($"{(free ? "📝 申し込み" : "🎫 予約(当日払い)")} {summary}");
        }
        catch (Exception e)
        {
            log.LogError(e, "予約のメールが送れませんでした: {Id}", order.Id);
            notifier.Send($"⚠️ 予約のメール失敗 {summary}\n{e.Message}");
        }
        return order;
    }

    /// <summary>
    /// 「購入」。注文を「決済前」(open) で先に記録してから Stripe Checkout の Session を作り、
    /// その URL を返す。明細と値段はこちらの DB が持ち、Webhook は metadata の注文番号だけを頼りに
    /// 状態を進める (Webhook.cs)。カートは無く、1 つの商品を種類ごとの数量で買う。
    /// </summary>
    public async Task<string> Start(ProductView product, List<Orders.NewItem> items, string origin)
    {
        var order = orders.Create(new()
        {
            Channel = Channel.Online,
            Method = "stripe",
            Status = Status.Open,
            Items = items,
        });
        var image = product.ImageUrl;
        try
        {
            var form = new List<KeyValuePair<string, string>>
            {
                new("mode", "payment"),
                new("locale", "ja"),
                // 客の通貨への自動の換算 (Adaptive Pricing) を切る。換算されると amount_total が円でなくなり、Webhook で金額を照らせない
                new("adaptive_pricing[enabled]", "false"),
            };
            for (var i = 0; i < order.Items.Count; i++)
            {
                var item = order.Items[i];
                var p = $"line_items[{i}]";
                form.Add(new($"{p}[quantity]", item.Count.ToString(CultureInfo.InvariantCulture)));
                form.Add(new($"{p}[price_data][currency]", "jpy"));
                form.Add(new($"{p}[price_data][unit_amount]", item.Price.ToString(CultureInfo.InvariantCulture)));
                form.Add(new($"{p}[price_data][product_data][name]", item.Label));
                // Stripe が取りに来るので、外から届く https の URL のときだけ渡す
                if (image is not null && origin.StartsWith("https://", StringComparison.Ordinal))
                    form.Add(new($"{p}[price_data][product_data][images][0]", origin + image));
            }
            var id = order.Id.ToString(CultureInfo.InvariantCulture);
            form.Add(new("client_reference_id", id));
            // origin はメールに書くリンクのため。Webhook は Stripe から届くので、
            // そのリクエストからはこのサイトのホスト名が分からない
            form.Add(new("metadata[order]", id));
            form.Add(new("metadata[origin]", origin));
            form.Add(new("success_url", $"{origin}/thanks?session_id={{CHECKOUT_SESSION_ID}}"));
            form.Add(new("cancel_url", $"{origin}/items/{product.Slug}"));
            var session = await stripe.CreateCheckoutSession(form);
            var url = session.Str("url") ?? throw new StripeException("Checkout の URL がありません", 200);
            // Session ID を注文に書いてから URL を返す (逆にすると、書く前に落ちたときに客が払えて、Webhook で注文を引けない)
            orders.AttachSession(order.Id, session.Str("id")!);
            return url;
        }
        catch
        {
            // 決済画面を作れなかった注文は残しても意味が無い
            orders.DeleteOpen(order.Id);
            throw;
        }
    }
}

/// <summary>Stripe からの Webhook。</summary>
public sealed class Webhook(Orders orders, StripeApi stripe, Deliverer deliverer, Notifier notifier, ILogger<Webhook> log)
{
    /// <summary>
    /// 扱う Checkout のイベント。
    ///   completed               … 注文が入った。カードならこの時点で paid、
    ///                             コンビニ払い・銀行振込は pending (入金待ちとして記録)
    ///   async_payment_succeeded … 入金待ちだった注文が支払われた
    ///   async_payment_failed    … 入金されずに終わった (コンビニの払込期限切れなど)
    ///   expired                 … 決済画面のまま失効した (24 時間)
    /// 扱う返金と不審請求のイベント (店が Stripe のダッシュボードで返した・客がカード会社に申し立てた)。
    ///   charge.refunded        … 返した。全額なら注文を「返金済み」にし、ダウンロードと受け渡しを止める
    ///   charge.refund.updated  … 返金が失敗・取り消された (額が減る)。全額でなくなれば「返金済み」から戻す
    ///   charge.dispute.created … 不審請求が来た
    ///   charge.dispute.updated … 不審請求の状態が変わった (店が証拠を出して審査中になった など)
    ///   charge.dispute.closed  … 不審請求が終わった (店の勝ち・負け)
    /// Stripe のダッシュボードで Webhook にこの 9 つを登録しておく (docs/deploy.md)。
    /// </summary>
    static readonly HashSet<string> Handled =
    [
        "checkout.session.completed",
        "checkout.session.async_payment_succeeded",
        "checkout.session.async_payment_failed",
        "checkout.session.expired",
        "charge.refunded",
        "charge.refund.updated",
        "charge.dispute.created",
        "charge.dispute.updated",
        "charge.dispute.closed",
    ];

    /// <summary>
    /// コンビニ払いの払込期限。PaymentIntent の next_action にしか無いので 1 回取得する。
    /// 銀行振込には Stripe 側の期限が無い (セッションの失効まで)。取れなければ null。
    /// </summary>
    async Task<long?> PaymentDeadline(JsonNode session)
    {
        if (session.Str("payment_intent") is not { } pi) return null;
        try
        {
            var intent = await stripe.GetPaymentIntent(pi);
            return intent["next_action"]?["konbini_display_details"].Long("expires_at") is { } sec ? sec * 1000 : null;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "払込期限が取れませんでした: {Session}", session.Str("id"));
            return null;
        }
    }

    /// <summary>
    /// Session の注文を Session ID で引く (docs/saas.md の「第 1 段」)。metadata の注文番号は使わない
    /// (番号だけを信じると、同じ Stripe のアカウントで作った別の Checkout に番号を書き写せば注文が進んでしまう)。
    /// Checkout.Start は Session ID を注文に書いてから決済画面の URL を返すので、Session ID の無い注文の Session で客が払うことは無い
    /// </summary>
    Order? FindOrder(JsonNode session) => session.Str("id") is { } sid ? orders.BySession(sid) : null;

    /// <summary>
    /// 返金・不審請求のイベント (charge か dispute) の注文を引く。PaymentIntent を書いてある注文はそれで、
    /// 無ければ (書く前の注文) Stripe で PaymentIntent の Session を引いて、その Session ID で引く。
    /// </summary>
    async Task<Order?> FindOrderByPaymentIntent(string paymentIntentId)
    {
        if (orders.ByPaymentIntent(paymentIntentId) is { } order) return order;
        var session = await stripe.FindSessionByPaymentIntent(paymentIntentId);
        if (session?.Str("id") is not { } sid || orders.BySession(sid) is not { } bySession) return null;
        orders.AttachPaymentIntent(bySession.Id, paymentIntentId);
        return bySession;
    }

    /// <summary>返金と不審請求。注文の状態を変え、店に知らせる。メールは送らない (返金の知らせは Stripe が客に送る)</summary>
    /// <summary>
    /// 返金と不審請求は 1 つずつ扱う。取り直しと書き込みの間に別のイベントが割り込むと、先に取った古い値 (返金の失敗の前の額など) が
    /// あとから書かれて残るため。プロセスは 1 つ (docs/deploy.md) なので、プロセスの中の 1 つの錠で足りる
    /// </summary>
    static readonly SemaphoreSlim ChargeGate = new(1, 1);

    async Task<(int Status, string Body)> HandleCharge(string type, JsonNode obj, string fallbackOrigin)
    {
        await ChargeGate.WaitAsync();
        try
        {
            return await HandleChargeInOrder(type, obj, fallbackOrigin);
        }
        finally
        {
            ChargeGate.Release();
        }
    }

    async Task<(int Status, string Body)> HandleChargeInOrder(string type, JsonNode obj, string fallbackOrigin)
    {
        // 本文の額や状態は使わず、Stripe から今のものを取り直す (二度来る・順番が入れ替わる・返金が失敗して額が減る、のどれでも今の値になる)
        string? paymentIntent;
        long refunded = 0;
        var full = false;
        string disputeStatus = "unknown";
        Order? order;
        JsonObject? reopen = null;
        try
        {
            if (type.StartsWith("charge.dispute.", StringComparison.Ordinal))
            {
                if (obj.Str("id") is not { } disputeId) return (200, "ignored");
                var dispute = await stripe.GetDispute(disputeId);
                paymentIntent = dispute.Str("payment_intent");
                disputeStatus = dispute.Str("status") ?? "unknown";
            }
            else
            {
                // charge.refunded は charge、charge.refund.updated は refund (charge の id を持つ)
                var chargeId = type == "charge.refund.updated" ? obj.Str("charge") : obj.Str("id");
                if (chargeId is null) return (200, "ignored");
                var charge = await stripe.GetCharge(chargeId);
                paymentIntent = charge.Str("payment_intent");
                refunded = charge.Long("amount_refunded") ?? 0;
                // 全額かは charge の額と比べる (注文の額ではなく、Stripe が実際に受けた額)
                var chargeAmount = charge.Long("amount") ?? 0;
                full = (charge["refunded"] is JsonValue r && r.TryGetValue<bool>(out var b) && b) || (chargeAmount > 0 && refunded >= chargeAmount);
            }
            if (paymentIntent is null) return (200, "ignored");
            order = await FindOrderByPaymentIntent(paymentIntent);
            // 「返金済み」の注文の返金が取り消された・まだ納品していない注文の返金。状態は手元で決めず、Stripe の Session を取り直して、決済の完了と同じ道で評価し直す
            // (返金済みの間に completed が来て納品していない・入金待ちだった、のどれでも正しい状態とメールになる)。先に取り直し、取れなければ 500 で再送させる
            // 評価し直しのメールが失敗して再送されたとき (もう返金済みでない・まだ送っていない) も同じ道を通す
            // 要対応の印のある注文 (金額の合わない決済) は評価し直しても合わないので通さない
            if (order is { Problem: null } && !full && !type.StartsWith("charge.dispute.", StringComparison.Ordinal)
                && (order.Status is Status.Refunded or Status.Open || (order.Status == Status.Paid && order.MailedAt is null)))
                reopen = await stripe.FindSessionByPaymentIntent(paymentIntent) ?? throw new StripeException("返金の取り消された決済の Session がありません", 404);
        }
        catch (Exception e)
        {
            // Stripe に聞けなかった。再送で引き直す
            log.LogWarning(e, "返金・不審請求を Stripe で引けませんでした: {Type}", type);
            return (500, "lookup failed");
        }
        if (order is null)
        {
            // このアプリで作った決済ではない (同じ Stripe を別の用途にも使っている)
            log.LogInformation("注文の無い {Type}: {PaymentIntent}", type, paymentIntent);
            return (200, "unknown payment");
        }
        var what = $"**{string.Join("・", order.Items.Select(i => i.Label))}** {Catalog.Yen(order.Amount)} / {order.Email ?? "(メール不明)"}";
        if (!type.StartsWith("charge.dispute.", StringComparison.Ordinal))
        {
            var changed = orders.SetRefunded(order.Id, refunded, full);
            // 知らせは評価し直すかに依らず、返した額か状態が変わったら出す
            if (changed == Status.Refunded) notifier.Send($"↩️ 返金 (全額) {what}");
            else if (changed == "unrefunded")
            {
                log.LogWarning("返金が取り消されたので決済を評価し直します: {Order}", order.Id);
                notifier.Send($"⚠️ 返金が取り消されました。決済を評価し直します ({Catalog.Yen(refunded)} 返金済み) {what}");
            }
            else if (refunded != order.RefundedAmount) notifier.Send($"↩️ 返金 ({Catalog.Yen(refunded)}) {what}");
            if (changed != Status.Refunded && reopen is not null)
            {
                var (status, body) = await HandleSession("checkout.session.completed", reopen, fallbackOrigin);
                return (status, $"{changed ?? "reevaluated"}: {body}");
            }
            return (200, changed ?? (full ? "already refunded" : refunded > 0 ? "refunded partially" : "not refunded"));
        }
        orders.SetDispute(order.Id, disputeStatus);
        if (disputeStatus != order.Dispute)
            notifier.Send($"{(type == "charge.dispute.created" ? "🚨 不審請求" : "⚖️ 不審請求")} ({Dispute.Label(disputeStatus)}) {what}\nStripe のダッシュボードで対応してください");
        return (200, "dispute " + disputeStatus);
    }

    /// <summary>署名の時刻の許容幅 (秒)。Stripe の SDK の既定と同じ</summary>
    public const long ToleranceSeconds = 300;

    /// <summary>
    /// 署名を検証し、支払い済みなら記録して納品する。
    /// 200 以外を返すと Stripe が再送する (最長 3 日) ので、メールが送れなかったときだけ
    /// 500 にして次の配信で送り直す。それ以外の「何もしない」は全部 200。再送されても結果は変わらない。
    /// </summary>
    /// <param name="utcNow">今の時刻 (UNIX 秒)。テストで古い署名を確かめるときだけ渡す</param>
    public async Task<(int Status, string Body)> Handle(string rawBody, string? signature, string fallbackOrigin, long? utcNow = null)
    {
        var secret = Env.Get("STRIPE_WEBHOOK_SECRET");
        if (secret is null)
        {
            log.LogError("STRIPE_WEBHOOK_SECRET が設定されていません");
            return (500, "webhook secret not configured");
        }
        if (string.IsNullOrEmpty(signature)) return (400, "missing signature");
        // 署名 (HMAC-SHA256) と時刻 (前後 300 秒) の確認は公式の SDK に任せる。比べるのは時間が一定の比較
        try
        {
            global::Stripe.EventUtility.ValidateSignature(rawBody, signature, secret, ToleranceSeconds, utcNow ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (global::Stripe.StripeException e)
        {
            log.LogWarning("Webhook の署名が合いません: {Reason}", e.Message);
            return (400, "invalid signature");
        }
        JsonNode? ev;
        try
        {
            ev = JsonNode.Parse(rawBody);
        }
        catch (System.Text.Json.JsonException)
        {
            return (400, "invalid payload");
        }
        var type = ev.Str("type");
        if (type is null || !Handled.Contains(type)) return (200, "ignored");
        var session = ev?["data"]?["object"];
        if (session is null) return (200, "ignored");
        if (type.StartsWith("charge.", StringComparison.Ordinal)) return await HandleCharge(type, session, fallbackOrigin);
        return await HandleSession(type, session, fallbackOrigin);
    }

    /// <summary>Checkout Session のイベント。返金の取り消しで Stripe から取り直した Session もここで評価し直す</summary>
    async Task<(int Status, string Body)> HandleSession(string type, JsonNode session, string fallbackOrigin)
    {
        var order = FindOrder(session);
        var email = session["customer_details"].Str("email");
        var what = order is null ? "(注文不明)" : string.Join("・", order.Items.Select(i => i.Label));
        var amountTotal = session.Long("amount_total");
        var summary = $"**{what}** {Catalog.Yen(amountTotal ?? 0)} / {email ?? "(メール不明)"}";
        var method = session["payment_method_types"] is JsonArray { Count: > 0 } types ? types[0]?.GetValue<string>() : null;

        if (order is null)
        {
            // 設定の食い違い (別の店の Webhook が届いた、DB を作り直した など)。
            // 再送されても直らないので 200 で止め、ログと通知で気づく
            log.LogError("注文の無い Session: {Session}", session.Str("id"));
            notifier.Send($"🚨 注文の見つからない決済 {summary}\nSession: `{session.Str("id")}`");
            return (200, "unresolvable session");
        }

        // 入金されずに終わった。状態だけ変える
        if (type is "checkout.session.async_payment_failed" or "checkout.session.expired")
        {
            var status = type == "checkout.session.expired" ? Status.Expired : Status.Failed;
            // 決済画面を開いただけで閉じた注文 (open) の失効はよくあることなので、知らせない
            if (orders.MarkUnpaid(order.Id, status) && order.Status == Status.Pending)
                notifier.Send($"❌ {(status == Status.Expired ? "失効" : "未入金で終了")} {summary}");
            return (200, status);
        }

        if (email is null)
        {
            log.LogError("メールアドレスの無い Session: {Session}", session.Str("id"));
            notifier.Send($"🚨 送り先の無い決済 {summary}\nSession: `{session.Str("id")}`");
            return (200, "unresolvable session");
        }

        if (amountTotal != order.Amount || session.Str("currency") != "jpy")
        {
            // こちらで作った明細どおりに決済画面を作る (クーポンも出さない) ので、合わないのはこちらで作っていない決済。
            // 番号を書き写した別の Checkout などで注文を進めない。再送されても直らないので 200 で止め、ログと通知で気づく
            log.LogError("金額が注文と違います: {Session} 注文 {Order} Stripe {Stripe}", session.Str("id"), order.Amount, amountTotal);
            // 状態は進めないが、決済前の注文は一覧に出ないので、要対応の印と PaymentIntent を残す (通知の先が無いセルフホストでも、管理画面で気づけるように)
            orders.MarkProblem(order.Id, Problem.AmountMismatch, session.Str("payment_intent"));
            notifier.Send($"🚨 金額の合わない決済 {summary} {session.Str("currency")} (注文は {Catalog.Yen(order.Amount)})\nSession: `{session.Str("id")}`");
            return (200, "amount mismatch");
        }
        if (session.Str("payment_intent") is { } paymentIntent) orders.AttachPaymentIntent(order.Id, paymentIntent);

        var name = session["customer_details"].Str("name");
        var paymentStatus = session.Str("payment_status");
        if (paymentStatus is not ("paid" or "no_payment_required"))
        {
            // コンビニ払い・銀行振込の注文。入金したら async_payment_succeeded でもう一度来る。
            // 管理画面で「入金待ち」として見えるように、ここで記録しておく
            if (type == "checkout.session.completed")
            {
                orders.CompleteCheckout(order.Id, email, name, method, Status.Pending, await PaymentDeadline(session));
                notifier.Send($"🕒 注文(入金待ち) {summary}");
            }
            return (200, "not paid yet");
        }

        orders.CompleteCheckout(order.Id, email, name, method, Status.Paid);
        var current = orders.ById(order.Id)!;
        // 納品より先に全額を返された (メールの再送を待つ間に店が返した など)。もう送らない
        if (current.Status == Status.Refunded) return (200, Status.Refunded);
        // 先に送る権利を取る。同時に届いた 2 通目はここで止まる
        if (!orders.ClaimMail(current.Id)) return (200, "already delivered");

        // PUBLIC_URL があればそれ、無ければ Checkout を作ったときの origin (metadata)
        var origin = Env.Get("PUBLIC_URL") is { } pub && pub.Trim() != ""
            ? fallbackOrigin
            : session["metadata"].Str("origin") is { Length: > 0 } o ? o : fallbackOrigin;
        try
        {
            await deliverer.Deliver(current, origin);
        }
        catch (Exception e)
        {
            orders.ReleaseMail(current.Id);
            log.LogError(e, "注文のメールが送れませんでした: {Session}", session.Str("id"));
            notifier.Send($"⚠️ 決済完了、メール失敗 {summary}\n{e.Message}\nStripe が再送するので次の配信で送り直します");
            return (500, "delivery failed");
        }
        notifier.Send($"💴 決済完了 {summary}");
        return (200, "delivered");
    }
}
