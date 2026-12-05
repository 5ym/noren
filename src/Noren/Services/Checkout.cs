using System.Globalization;
using System.Text.Json.Nodes;
using Noren.Data;
using Noren.Domain;

namespace Noren.Services;

/// <summary>客の注文の入口。Stripe Checkout へ進めるか、Stripe を通さない予約・申し込みにする。</summary>
public sealed class Checkout(Orders orders, ShopStripe pay, Settings settings, Deliverer deliverer, Notifier notifier, ILogger<Checkout> log, ShopLimits? limits = null)
{
    /// <summary>同じメールアドレスで、この時間 (ms) のあいだに受ける予約・申し込みの数</summary>
    const long ReserveWindow = 60 * 60 * 1000;
    const int ReserveLimit = 5;

    /// <summary>saas の店は、特商法の表記の必須の欄が埋まるまで注文を受けない (docs/saas.md の「PR 17b」)。single は今のまま</summary>
    void EnsureReady()
    {
        if (pay.Saas && settings.Shop().MissingForSale().Count > 0)
            throw new SelectionException("この店は準備中です (特定商取引法に基づく表記がまだです)");
    }

    /// <summary>
    /// Stripe を通さない注文。値段が 0 の商品は「申し込み」(そのまま支払い済み)、
    /// 当日払いを受ける商品は「予約」(当日払い・未払い。会場で現金を受けたら支払い済み)。
    /// 連絡先はこちらのフォームで聞き、注文ページのリンクをメールで送る。
    /// buyerKey はログインしている買う人 (docs/saas.md の「PR 7」。その人の一覧に出す)。
    /// メールが送れなくても注文は残す (画面はそのまま注文ページへ進むので、客は QR を持てる)。
    /// </summary>
    public async Task<Order> Reserve(ProductView product, List<Orders.NewItem> items, (string Email, string Name) contact, string origin, string? buyerKey = null)
    {
        EnsureReady();
        var free = product.Price == 0;
        if (!free && (!product.Product.PayOnSite || product.Kind == Kind.Download))
            throw new SelectionException("この商品は当日払いの予約を受けていません");
        // 認証の無い入口なので、同じアドレス宛の連投 (他人のアドレスへの大量のメール) を止める
        if (orders.RecentReservations(contact.Email, ReserveWindow) >= ReserveLimit)
            throw new SelectionException("このメールアドレスでの予約が続いています。しばらくしてからお試しください");
        // 手数料の無い注文の月のアドレスの数 (saas。docs/saas.md の「PR 17c」)。もう数えたアドレスは続けて受ける
        if (limits?.FreeBuyers is { } max && !orders.FreeBuyerAllowed(contact.Email, ShopLimits.MonthStart(Clock.Now()), max))
            throw new SelectionException("この店は今月の申し込みの上限に達しました。店にお問い合わせください");
        var order = orders.Create(new()
        {
            Channel = Channel.Online,
            Method = free ? "free" : "cash",
            Status = free ? Status.Paid : Status.Unpaid,
            Email = contact.Email,
            Name = contact.Name,
            Items = items,
            BuyerKey = buyerKey,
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
    /// その URL を返す。明細と値段はこちらの DB が持ち、Webhook は Session ID で注文を引いて金額を照らす。カートは無く、1 つの商品を種類ごとの数量で買う。
    /// </summary>
    public async Task<string> Start(ProductView product, List<Orders.NewItem> items, string origin, string? buyerKey = null)
    {
        EnsureReady();
        // saas で連結アカウントの無い店 (購入のボタンは出していない)。プラットフォームのアカウントでは決済を作らない
        var stripe = pay.Api ?? throw new SelectionException("オンラインでのお支払いは準備中です");
        // 手数料は注文を作るときに決めて書く (docs/saas.md の「PR 13」)。率が替わっても、作った注文の手数料は替わらない
        long? fee = pay.Saas ? pay.Fee(items.Sum(i => i.Price * i.Count)) : null;
        var order = orders.Create(new()
        {
            Channel = Channel.Online,
            Method = "stripe",
            Status = Status.Open,
            Items = items,
            BuyerKey = buyerKey,
            FeeAmount = fee,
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
            // 最後のボタンは Stripe の決済画面にあるので、そこにも特商法の表記を出す (12 条の 6。docs/saas.md の「PR 17b」)
            form.Add(new("custom_text[submit][message]", $"特定商取引法に基づく表記: {origin}/tokushoho"));
            if (pay.Saas)
            {
                // 連結アカウントの決済 (direct charges) からプラットフォームが取る手数料。0 なら付けない (Stripe からは無いと返る。照らすときは 0 とみなす)
                if (fee > 0) form.Add(new("payment_intent_data[application_fee_amount]", fee.Value.ToString(CultureInfo.InvariantCulture)));
            }
            else
            {
                // origin はメールに書くリンクのため。Webhook は Stripe から届くので、
                // そのリクエストからはこのサイトのホスト名が分からない (saas は店の origin を control から組むので送らない)
                form.Add(new("metadata[origin]", origin));
            }
            form.Add(new("success_url", $"{origin}/thanks?session_id={{CHECKOUT_SESSION_ID}}"));
            form.Add(new("cancel_url", $"{origin}/items/{product.Slug}"));
            var session = await stripe.CreateCheckoutSession(form);
            var url = session.Str("url") ?? throw new StripeException("Checkout の URL がありません", 200);
            // Session ID を注文に書いてから URL を返す (逆にすると、書く前に落ちたときに客が払えて、Webhook で注文を引けない)
            orders.AttachSession(order.Id, session.Str("id")!);
            return url;
        }
        catch (StripeException e) when (pay.Saas && e.Status == 400)
        {
            // saas で連結アカウントがまだ (またはもう) 決済できない。noren は「決済できるか」を写さず、ここで Stripe の答えを見る (docs/saas.md の「PR 14」)
            orders.DeleteOpen(order.Id);
            // 400 はほかの原因 (送った値のまちがい) でもありうるので、エラーとして残す (Stripe の言葉は例外に入っている)
            log.LogError(e, "連結アカウントで決済画面を作れませんでした (Stripe が 400 で断った)");
            throw new SelectionException("この店は今、決済を受け付けていません");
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
public sealed class Webhook(Orders orders, StripeApi stripe, StripePlatform platform, Deliverer deliverer, Notifier notifier, ILogger<Webhook> log)
{
    /// <summary>
    /// このイベントで Stripe を呼ぶ口。single は今のキーそのもの、saas はイベントの context の連結アカウント (<see cref="HandleThin"/> が決める)。
    /// saas で決める前に呼ぶと例外 (プラットフォームのアカウントを読まない)
    /// </summary>
    StripeApi api = stripe;

    /// <summary>saas の呼び出しの元 (連結アカウントを決める前)</summary>
    readonly StripeApi root = stripe;

    /// <summary>saas の thin のイベントを扱っているか (手数料を照らし、metadata の origin を読まない)</summary>
    bool thin;

    /// <summary>saas の thin のイベントの連結アカウント (context)。手数料を返すときに、手数料がこのアカウントから取ったものかを照らす</summary>
    string? account;
    /// <summary>
    /// 扱う Checkout のイベント。
    ///   completed               … 注文が入った。カードならこの時点で paid、
    ///                             コンビニ払い・銀行振込は pending (入金待ちとして記録)
    ///   async_payment_succeeded … 入金待ちだった注文が支払われた
    ///   async_payment_failed    … 入金されずに終わった (コンビニの払込期限切れなど)
    ///   expired                 … 決済画面のまま失効した (24 時間)
    /// 扱う返金のイベント (店が Stripe のダッシュボードで返した)。
    ///   charge.refunded        … 返した。全額なら注文を「返金済み」にし、ダウンロードと受け渡しを止める
    ///   refund.updated         … 返金が失敗・取り消された (charge.refund.updated は一部の決済手段でしか来ない)。全額でなくなれば「返金済み」から戻す
    /// Stripe のダッシュボードで Webhook にこの 6 つを登録しておく (docs/deploy.md)。
    /// </summary>
    static readonly HashSet<string> Handled =
    [
        "checkout.session.completed",
        "checkout.session.async_payment_succeeded",
        "checkout.session.async_payment_failed",
        "checkout.session.expired",
        "charge.refunded",
        "refund.updated",
    ];

    /// <summary>
    /// コンビニ払いの払込期限。PaymentIntent の next_action にしか無いので 1 回取得する。
    /// 銀行振込には Stripe 側の期限が無い (セッションの失効まで)。取れなければ null。
    /// </summary>
    async Task<long?> PaymentDeadline(JsonNode session, JsonNode? fetched)
    {
        if (session.Str("payment_intent") is not { } pi) return null;
        try
        {
            var intent = fetched ?? await api.GetPaymentIntent(pi);
            return intent["next_action"]?["konbini_display_details"].Long("expires_at") is { } sec ? sec * 1000 : null;
        }
        catch (Exception e)
        {
            log.LogWarning(e, "払込期限が取れませんでした: {Session}", session.Str("id"));
            return null;
        }
    }

    /// <summary>
    /// Session の注文を Session ID だけで引く (docs/saas.md の「第 1 段」)。metadata などの値は信じない
    /// (同じ Stripe のアカウントで作った別の Checkout に書き写せるため)
    /// </summary>
    Order? FindOrder(JsonNode session) => session.Str("id") is { } sid ? orders.BySession(sid) : null;

    /// <summary>
    /// 返金のイベントの注文を引く。PaymentIntent を書いてある注文はそれで、
    /// 無ければ (書く前の注文) Stripe で PaymentIntent の Session を引いて、その Session ID で引く。
    /// </summary>
    async Task<Order?> FindOrderByPaymentIntent(string paymentIntentId)
    {
        if (orders.ByPaymentIntent(paymentIntentId) is { } order) return order;
        var session = await api.FindSessionByPaymentIntent(paymentIntentId);
        if (session?.Str("id") is not { } sid || orders.BySession(sid) is not { } bySession) return null;
        orders.AttachPaymentIntent(bySession.Id, paymentIntentId);
        return bySession;
    }

    /// <summary>
    /// 返金は 1 つずつ扱う。取り直しと書き込みの間に別のイベントが割り込むと、先に取った古い状態があとから書かれて残るため。
    /// プロセスの中は 1 つの錠で守る。入れ替えの数秒間は古いプロセスも同じ DB に書くので、書いたあとに charge をもう一度取り、
    /// 書いた状態と違えば (間に別のプロセスが古い状態を書いた) 扱い直す (3 回まで)
    /// </summary>
    static readonly SemaphoreSlim RefundGate = new(1, 1);

    /// <summary>charge.refunded は charge、refund.updated は refund (charge の id を持つ)</summary>
    static string? ChargeId(string type, JsonNode obj) => type == "refund.updated" ? obj.Str("charge") : obj.Str("id");

    /// <summary>全額を返したか。注文の額ではなく、Stripe が実際に受けた charge の額と比べる</summary>
    static bool IsFull(JsonNode charge)
    {
        var amount = charge.Long("amount") ?? 0;
        return (charge["refunded"] is JsonValue r && r.TryGetValue<bool>(out var b) && b) || (amount > 0 && (charge.Long("amount_refunded") ?? 0) >= amount);
    }

    async Task<(int Status, string Body)> HandleRefund(string type, JsonNode obj, string fallbackOrigin)
    {
        await RefundGate.WaitAsync();
        try
        {
            for (var i = 0; ; i++)
            {
                var (status, body, full) = await HandleRefundInOrder(type, obj, fallbackOrigin);
                if (full is null || i == 2) return (status, body);
                try
                {
                    if (IsFull(await api.GetCharge(ChargeId(type, obj)!)) == full) return (status, body);
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "返金を書いたあとの確かめができませんでした: {Type}", type);
                    return (status, body);
                }
                log.LogWarning("返金の状態が書いている間に変わったので扱い直します: {Type}", type);
            }
        }
        finally
        {
            RefundGate.Release();
        }
    }

    /// <summary>
    /// 全額の返金で注文を「返金済み」にし、ダウンロードと受け渡しを止める (docs/saas.md の「第 1 段」)。一部の返金では何も変えない。
    /// 返した額は持たない (Stripe のダッシュボードで見る)。客へのメールは送らない (返金の知らせは Stripe が客に送る)
    /// </summary>
    async Task<(int Status, string Body, bool? Full)> HandleRefundInOrder(string type, JsonNode obj, string fallbackOrigin)
    {
        // 本文の値は使わず、Stripe から今の charge を取り直す (二度来る・順番が入れ替わる・返金が失敗する、のどれでも今の状態になる)
        string? paymentIntent;
        bool full;
        string? feeId = null;
        Order? order;
        JsonObject? reopen = null;
        try
        {
            if (ChargeId(type, obj) is not { } chargeId) return (200, "ignored", null);
            var charge = await api.GetCharge(chargeId);
            paymentIntent = charge.Str("payment_intent");
            full = IsFull(charge);
            feeId = charge.Str("application_fee");
            if (paymentIntent is null) return (200, "ignored", null);
            order = await FindOrderByPaymentIntent(paymentIntent);
            // 全額でなくなった「返金済み」の注文と、まだ納品していない注文は、状態を手元で決めず、Stripe の Session を取り直して決済の完了と同じ道で評価し直す
            // (返金済みの間に completed が来て納品していない、などでも正しい状態とメールになる)。先に取り直し、取れなければ 500 で再送させる。
            // 評価し直しのメールが失敗して再送されたときも同じ道を通す
            if (order is not null && !full
                && (order.Status is Status.Refunded or Status.Open || (order.Status == Status.Paid && order.MailedAt is null)))
                reopen = await api.FindSessionByPaymentIntent(paymentIntent) ?? throw new StripeException("返金の取り消された決済の Session がありません", 404);
        }
        catch (Exception e)
        {
            // Stripe に聞けなかった。再送で引き直す
            log.LogWarning(e, "返金を Stripe で引けませんでした: {Type}", type);
            return (500, "lookup failed", null);
        }
        if (order is null)
        {
            // このアプリで作った決済ではない (同じ Stripe を別の用途にも使っている)
            log.LogInformation("注文の無い {Type}: {PaymentIntent}", type, paymentIntent);
            return (200, "unknown payment", null);
        }
        var what = $"**{string.Join("・", order.Items.Select(i => i.Label))}** {Catalog.Yen(order.Amount)} / {order.Email ?? "(メール不明)"}";
        var changed = orders.SetRefunded(order.Id, full);
        if (changed == Status.Refunded) notifier.Send($"↩️ 返金 (全額) {what}");
        else if (changed == "unrefunded")
        {
            log.LogWarning("返金が取り消されたので決済を評価し直します: {Order}", order.Id);
            notifier.Send($"⚠️ 返金が取り消されました。決済を評価し直します {what}");
        }
        // saas の全額の返金ではプラットフォームの手数料も返す (docs/saas.md の「PR 15」)。注文が既に返金済みでも毎回 (再送でやり直す)。返したかは Stripe が持つ
        if (thin && full && order.FeeAmount > 0 && !await RefundFee(ChargeId(type, obj)!, feeId)) return (500, "fee refund failed", null);
        if (changed != Status.Refunded && reopen is not null)
        {
            var (status, body) = await HandleSession("checkout.session.completed", reopen, fallbackOrigin);
            return (status, $"{changed ?? "reevaluated"}: {body}", status == 200 ? full : null);
        }
        return (200, changed ?? (full ? "already refunded" : "not fully refunded"), full);
    }

    /// <summary>
    /// プラットフォームの手数料を返す (全額の返金のとき。docs/saas.md の「PR 15」)。noren には何も書かず、返したかは Stripe の refunded で決める。
    /// 手数料がイベントの連結アカウントから取ったものでない・無いときは返さない (真。再送しても変わらない)。Stripe に聞けない・返せないときは偽 (500 で再送させる)
    /// </summary>
    async Task<bool> RefundFee(string chargeId, string? feeId)
    {
        if (feeId is null)
        {
            log.LogError("手数料のある注文の charge に手数料がありません: {Charge}", chargeId);
            return true;
        }
        try
        {
            // 返金が決まるまで返さない (コンビニ・振込の返金は客が口座を入れるまで決まらず、失敗すると店がお金を持つ)。決まると refund.updated でまた来る
            if (await api.ListRefunds(chargeId) is var refunds && refunds.Any(r => r.Str("status") is "pending" or "requires_action"))
            {
                log.LogInformation("返金が決まるまで手数料を返しません: {Charge}", chargeId);
                return true;
            }
            JsonObject fee;
            try
            {
                fee = await platform.GetApplicationFee(feeId);
            }
            catch (StripeException e) when (e.Status == 404)
            {
                log.LogError(e, "手数料がこのプラットフォームにありません: {Fee}", feeId);
                return true;
            }
            if (fee.Str("account") != account)
            {
                log.LogError("手数料が返金のアカウントのものではありません: {Fee}", feeId);
                return true;
            }
            if (fee["refunded"] is JsonValue r && r.TryGetValue<bool>(out var refunded) && refunded) return true;
            await platform.RefundApplicationFee(feeId);
            log.LogInformation("全額の返金で手数料を返しました: {Fee}", feeId);
            return true;
        }
        catch (Exception e) when (e is StripeException or HttpRequestException or TaskCanceledException)
        {
            log.LogWarning(e, "手数料を返せませんでした。再送で返します: {Fee}", feeId);
            return false;
        }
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
        if (type is "charge.refunded" or "refund.updated") return await HandleRefund(type, session, fallbackOrigin);
        return await HandleSession(type, session, fallbackOrigin);
    }

    /// <summary>
    /// saas の thin のイベント (docs/saas.md の「PR 13」)。本文で信じるのは署名の通った type・livemode・context・related_object.id だけ。
    /// Context は連結アカウントの id、ObjectId は related_object.id。type は先頭の v1. を外したもの
    /// </summary>
    public sealed record ThinEvent(string Type, string Context, string ObjectId);

    /// <summary>
    /// thin のイベントの署名を確かめて読む。扱わないもの (知らない type・livemode がキーと違う・context が無い) は Event が null で 200。
    /// 店を引く前に呼ぶ (api. の口。店に依らない)
    /// </summary>
    public static (int Status, string Body, ThinEvent? Event) ReadThin(string rawBody, string? signature, ILogger log, long? utcNow = null)
    {
        var secret = Env.Get("STRIPE_WEBHOOK_SECRET");
        if (secret is null)
        {
            log.LogError("STRIPE_WEBHOOK_SECRET が設定されていません");
            return (500, "webhook secret not configured", null);
        }
        if (string.IsNullOrEmpty(signature)) return (400, "missing signature", null);
        try
        {
            global::Stripe.EventUtility.ValidateSignature(rawBody, signature, secret, ToleranceSeconds, utcNow ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        catch (global::Stripe.StripeException e)
        {
            log.LogWarning("Webhook の署名が合いません: {Reason}", e.Message);
            return (400, "invalid signature", null);
        }
        JsonNode? ev;
        try
        {
            ev = JsonNode.Parse(rawBody);
        }
        catch (System.Text.Json.JsonException)
        {
            return (400, "invalid payload", null);
        }
        var type = ev.Str("type") is { } t && t.StartsWith("v1.", StringComparison.Ordinal) ? t[3..] : null;
        if (type is null || !Handled.Contains(type)) return (200, "ignored", null);
        // テストのキーに本番のイベント (とその逆) が来ても扱わない
        if (ev?["livemode"] is not JsonValue lv || !lv.TryGetValue<bool>(out var live) || live != StripeApi.LiveKey) return (200, "livemode mismatch", null);
        if (ev.Str("context") is not { Length: > 0 } context || ev?["related_object"].Str("id") is not { Length: > 0 } id) return (200, "ignored", null);
        return (200, "", new ThinEvent(type, context, id));
    }

    /// <summary>
    /// saas の thin のイベントを、context の連結アカウントの店で扱う (店は呼ぶ側が context から開いて置いた今の店)。
    /// 本文は ID しか持たないので、今の状態を context のアカウントで Stripe から取り直し、single と同じ処理に渡す。取り直せなければ 500 (再送)
    /// </summary>
    public async Task<(int Status, string Body)> HandleThin(ThinEvent ev, string origin)
    {
        api = root.For(ev.Context);
        account = ev.Context;
        thin = true;
        JsonObject obj;
        try
        {
            obj = ev.Type switch
            {
                "charge.refunded" => new JsonObject { ["id"] = ev.ObjectId },
                "refund.updated" => await api.GetRefund(ev.ObjectId),
                _ => await api.GetCheckoutSession(ev.ObjectId),
            };
        }
        catch (Exception e)
        {
            log.LogWarning(e, "イベントの {Type} を Stripe から取り直せませんでした", ev.Type);
            return (500, "lookup failed");
        }
        if (ev.Type is "charge.refunded" or "refund.updated") return await HandleRefund(ev.Type, obj, origin);
        return await HandleSession(ev.Type, obj, origin);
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
            // 払われずに終わった Session (URL を渡す前に作り直した・同じ Stripe の別の用途) は、知らせずに捨てる
            if (type is "checkout.session.async_payment_failed" or "checkout.session.expired")
            {
                log.LogInformation("注文の無い {Type}: {Session}", type, session.Str("id"));
                return (200, "unknown session");
            }
            // saas: 店が自分のダッシュボードで作った Checkout・Payment Links。連結アカウントの全部のイベントが届くので、よくあること
            if (thin)
            {
                log.LogInformation("注文の無い {Type}: {Session}", type, session.Str("id"));
                return (200, "unknown session");
            }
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
            // こちらで作った明細どおりに決済画面を作る (クーポンも出さない) ので、Session ID で引けば起きないはずの守り。
            // 再送されても直らないので 200 で止め、ログと通知で気づく
            log.LogError("金額が注文と違います: {Session} 注文 {Order} Stripe {Stripe}", session.Str("id"), order.Amount, amountTotal);
            notifier.Send($"🚨 金額の合わない決済 {summary} {session.Str("currency")} (注文は {Catalog.Yen(order.Amount)})\nSession: `{session.Str("id")}`");
            return (200, "amount mismatch");
        }
        JsonObject? intent = null;
        if (thin)
        {
            // saas: プラットフォームの手数料が注文を作ったときの値のまま付いているか (docs/saas.md の「PR 13」の (3))。
            // 付けなかった (0 円の) 手数料は Stripe からは無いと返るので、どちらも無ければ 0 とみなす
            if (session.Str("payment_intent") is { } pi)
            {
                try
                {
                    intent = await api.GetPaymentIntent(pi);
                }
                catch (Exception e)
                {
                    log.LogWarning(e, "PaymentIntent を取れませんでした: {Session}", session.Str("id"));
                    return (500, "lookup failed");
                }
            }
            if ((intent.Long("application_fee_amount") ?? 0) != (order.FeeAmount ?? 0))
            {
                log.LogError("手数料が注文と違います: {Session} 注文 {Order} Stripe {Stripe}", session.Str("id"), order.FeeAmount, intent.Long("application_fee_amount"));
                return (200, "fee mismatch");
            }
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
                orders.CompleteCheckout(order.Id, email, name, method, Status.Pending, await PaymentDeadline(session, intent));
                notifier.Send($"🕒 注文(入金待ち) {summary}");
            }
            return (200, "not paid yet");
        }

        orders.CompleteCheckout(order.Id, email, name, method, Status.Paid);
        // 先に送る権利を取る。同時に届いた 2 通目と、納品より先に全額を返された注文 (メールの再送を待つ間に店が返した など) はここで止まる
        if (!orders.ClaimMail(order.Id))
            return (200, orders.ById(order.Id)!.Status == Status.Refunded ? Status.Refunded : "already delivered");
        var current = orders.ById(order.Id)!;

        // saas は店の正式な origin (control から組んだもの)。single は PUBLIC_URL があればそれ、無ければ Checkout を作ったときの origin (metadata)
        var origin = thin || Env.Get("PUBLIC_URL") is { } pub && pub.Trim() != ""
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
