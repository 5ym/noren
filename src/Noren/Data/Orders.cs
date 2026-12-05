using Microsoft.Data.Sqlite;
using Noren.Domain;

namespace Noren.Data;

/// <summary>注文 (purchase と purchase_item)。状態の移り方はここに集める。</summary>
public sealed class Orders(Db db)
{
    const string Cols =
        "id AS Id, token AS Token, code AS Code, channel AS Channel, method AS Method, status AS Status, sessionId AS SessionId, " +
        "email AS Email, name AS Name, amount AS Amount, createdAt AS CreatedAt, paidAt AS PaidAt, expiresAt AS ExpiresAt, " +
        "mailedAt AS MailedAt, handedAt AS HandedAt, handedBy AS HandedBy, paymentIntentId AS PaymentIntentId, " +
        "refundedAmount AS RefundedAmount, dispute AS Dispute, problem AS Problem";

    const string ItemCols =
        "id AS Id, purchaseId AS PurchaseId, productSlug AS ProductSlug, productName AS ProductName, kind AS Kind, " +
        "variantId AS VariantId, variantName AS VariantName, price AS Price, count AS Count";

    /// <summary>注文を作るときの 1 行。</summary>
    public sealed record NewItem(string ProductSlug, string ProductName, string Kind, long? VariantId, string? VariantName, long Price, long Count);

    public sealed record NewOrder
    {
        public required string Channel { get; init; }
        public required string Method { get; init; }
        public required string Status { get; init; }
        public required IReadOnlyList<NewItem> Items { get; init; }
        public string? Email { get; init; }
        public string? Name { get; init; }
        /// <summary>作った時点で支払い済み・受け渡し済みにする (会場の現金売り)</summary>
        public string? HandedBy { get; init; }
    }

    static List<Order> WithItems(SqliteConnection c, IEnumerable<Order> orders)
    {
        var list = orders.ToList();
        if (list.Count == 0) return list;
        var items = c.Query<OrderItem>(
            $"SELECT {ItemCols} FROM purchase_item WHERE purchaseId IN @ids ORDER BY id",
            new { ids = list.Select(o => o.Id).ToArray() }).ToLookup(i => i.PurchaseId);
        return list.Select(o => o with { Items = items[o.Id].ToList() }).ToList();
    }

    Order? One(string column, object value)
    {
        using var c = db.Open();
        var o = c.QuerySingleOrDefault<Order>($"SELECT {Cols} FROM purchase WHERE {column} = @value", new { value });
        return o is null ? null : WithItems(c, [o])[0];
    }

    public Order? ById(long id) => One("id", id);
    public Order? ByToken(string token) => One("token", token);
    public Order? ByCode(string code) => One("code", code);
    public Order? BySession(string sessionId) => One("sessionId", sessionId);

    /// <summary>返金・不審請求のイベントから引く。1 つの PaymentIntent は 1 つの注文にしか書かない (AttachPaymentIntent)</summary>
    public Order? ByPaymentIntent(string paymentIntentId)
    {
        using var c = db.Open();
        var o = c.Query<Order>($"SELECT {Cols} FROM purchase WHERE paymentIntentId = @paymentIntentId ORDER BY id LIMIT 1", new { paymentIntentId }).SingleOrDefault();
        return o is null ? null : WithItems(c, [o])[0];
    }

    /// <summary>支払いの PaymentIntent を書く。もう別の値が入っていれば書き換えない</summary>
    public void AttachPaymentIntent(long id, string paymentIntentId) =>
        Run("UPDATE purchase SET paymentIntentId = @paymentIntentId WHERE id = @id AND paymentIntentId IS NULL", new { id, paymentIntentId });

    /// <summary>
    /// 返した額の合計を、Stripe から取り直した今の値 (charge の amount_refunded) で上書きする。
    /// 本文の額を使わず毎回取り直すので、同じイベントが二度来ても、順番が入れ替わっても、返金が失敗して額が減っても今の値になる。
    /// 全額 (full。Stripe の charge で決める) なら注文を「返金済み」にする (要対応の印も消す。店が返して片が付いたため) (納品のメールより先に返金が届いた・メールの再送の間に返した、決済前・入金待ちの注文も)。
    /// 返金が失敗・取り消されて全額でなくなったら、「返金済み」を「決済前」に戻す (呼び手が Stripe の Session で決済の完了と同じ道を通し直す)。
    /// 状態がどう変わったか (refunded・unrefunded・null) を返す
    /// </summary>
    public string? SetRefunded(long id, long refundedTotal, bool full) =>
        db.Tx((c, tx) =>
        {
            c.Execute("UPDATE purchase SET refundedAmount = @refundedTotal WHERE id = @id", new { id, refundedTotal }, tx);
            if (c.Execute(
                    "UPDATE purchase SET status = 'refunded', problem = NULL WHERE id = @id AND @full AND status IN ('open', 'pending', 'paid')",
                    new { id, full }, tx) > 0)
                return Status.Refunded;
            return c.Execute(
                    "UPDATE purchase SET status = 'open' WHERE id = @id AND NOT @full AND status = 'refunded'",
                    new { id, full }, tx) > 0
                ? "unrefunded"
                : null;
        });

    /// <summary>要対応の印 (Problem) を付ける。PaymentIntent があれば、返金のイベントで引けるように書いておく</summary>
    public void MarkProblem(long id, string problem, string? paymentIntentId) =>
        Run("UPDATE purchase SET problem = @problem, paymentIntentId = COALESCE(paymentIntentId, @paymentIntentId) WHERE id = @id", new { id, problem, paymentIntentId });

    /// <summary>不審請求の状態 (Stripe の dispute の status) を書く</summary>
    public void SetDispute(long id, string status) =>
        Run("UPDATE purchase SET dispute = @status WHERE id = @id", new { id, status });

    /// <summary>1 つのトランザクションで注文と明細を書く。合計はここで数える。</summary>
    public Order Create(NewOrder input)
    {
        if (input.Items.Count == 0) throw new InvalidOperationException("明細の無い注文は作れません");
        var now = Clock.Now();
        var amount = input.Items.Sum(i => i.Price * i.Count);
        var id = db.Tx((c, tx) =>
        {
            var newId = c.ExecuteScalar<long>(
                """
                INSERT INTO purchase (token, code, channel, method, status, email, name, amount, createdAt, paidAt, handedAt, handedBy)
                VALUES (@token, @code, @Channel, @Method, @Status, @Email, @Name, @amount, @now, @paidAt, @handedAt, @HandedBy)
                RETURNING id
                """,
                new
                {
                    token = Rand.Token(),
                    code = Rand.Code(),
                    input.Channel,
                    input.Method,
                    input.Status,
                    input.Email,
                    input.Name,
                    amount,
                    now,
                    paidAt = input.Status == Status.Paid ? now : (long?)null,
                    handedAt = input.HandedBy is null ? (long?)null : now,
                    input.HandedBy,
                }, tx);
            foreach (var i in input.Items)
            {
                c.Execute(
                    """
                    INSERT INTO purchase_item (purchaseId, productSlug, productName, kind, variantId, variantName, price, count)
                    VALUES (@newId, @ProductSlug, @ProductName, @Kind, @VariantId, @VariantName, @Price, @Count)
                    """,
                    new { newId, i.ProductSlug, i.ProductName, i.Kind, i.VariantId, i.VariantName, i.Price, i.Count }, tx);
            }
            return newId;
        });
        return ById(id)!;
    }

    int Run(string sql, object args)
    {
        using var c = db.Open();
        return c.Execute(sql, args);
    }

    /// <summary>Checkout の Session を作ったら結び付ける (Webhook が引けるように)</summary>
    public void AttachSession(long id, string sessionId) =>
        Run("UPDATE purchase SET sessionId = @sessionId WHERE id = @id", new { id, sessionId });

    /// <summary>決済画面を作れなかった注文を消す。</summary>
    public void DeleteOpen(long id) => Run("DELETE FROM purchase WHERE id = @id AND status = 'open'", new { id });

    /// <summary>
    /// Checkout が終わった (completed)。払った人の連絡先と方法を写し、状態を進める。
    /// 支払い済み・終わった注文を入金待ちに戻すことは無い (Stripe は順番どおりに送ってこないことがある)。
    /// </summary>
    public void CompleteCheckout(long id, string email, string? name, string? method, string status, long? expiresAt = null) =>
        Run(
            """
            UPDATE purchase SET email = @email, name = @name, method = COALESCE(@method, method), expiresAt = COALESCE(@expiresAt, expiresAt),
              status = CASE WHEN status IN ('open', 'pending') THEN @status ELSE status END,
              paidAt = CASE WHEN @status = 'paid' AND paidAt IS NULL THEN @now ELSE paidAt END
            WHERE id = @id
            """,
            new { id, email, name, method, status, expiresAt, now = Clock.Now() });

    public void MarkMailed(long id) => Run("UPDATE purchase SET mailedAt = @now WHERE id = @id", new { id, now = Clock.Now() });

    /// <summary>
    /// メールを送る権利を取る。まだ送っていない注文だけ mailedAt を立て、立てられたかを返す。
    /// Stripe が同じイベントを同時に 2 回送ってきても、送るのは先に取れたほうだけになる。
    /// 送れなかったら ReleaseMail で戻し、次の再送で送り直す。
    /// </summary>
    public bool ClaimMail(long id) =>
        Run("UPDATE purchase SET mailedAt = @now WHERE id = @id AND mailedAt IS NULL", new { id, now = Clock.Now() }) > 0;

    public void ReleaseMail(long id) => Run("UPDATE purchase SET mailedAt = NULL WHERE id = @id", new { id });

    /// <summary>このメールアドレスで、いまから ms のあいだに作られた Stripe を通さない注文の数 (予約の連投よけ)</summary>
    public long RecentReservations(string email, long ms)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM purchase WHERE email = @email COLLATE NOCASE AND method IN ('cash', 'free') AND createdAt > @since",
            new { email, since = Clock.Now() - ms });
    }

    /// <summary>入金されずに終わった / 失効した。まだ払われていない注文だけ変える</summary>
    public bool MarkUnpaid(long id, string status) =>
        Run("UPDATE purchase SET status = @status WHERE id = @id AND status IN ('open', 'pending')", new { id, status }) > 0;

    /// <summary>
    /// 会場で渡した (受け取り・入場)。collect は当日払いの代金を受けたことも一緒に記録する。
    /// まだ渡していない注文だけを書き換え、書き換えたかを返す (2 台で同時に読んでも片方だけが通る)。
    /// </summary>
    public bool Hand(long id, string by, bool collect = false)
    {
        var now = Clock.Now();
        return collect
            ? Run(
                "UPDATE purchase SET handedAt = @now, handedBy = @by, status = 'paid', paidAt = @now WHERE id = @id AND handedAt IS NULL AND status = 'unpaid'",
                new { id, by, now }) > 0
            : Run(
                "UPDATE purchase SET handedAt = @now, handedBy = @by WHERE id = @id AND handedAt IS NULL AND status = 'paid'",
                new { id, by, now }) > 0;
    }

    /// <summary>渡したのを取り消す (読み違えたとき)。受けた代金はそのまま</summary>
    public bool Unhand(long id) =>
        Run("UPDATE purchase SET handedAt = NULL, handedBy = NULL WHERE id = @id AND handedAt IS NOT NULL", new { id }) > 0;

    /// <summary>Square で会計が済んだ (当日販売)。会計待ちのものだけ</summary>
    public bool SettleSquare(long id, string by)
    {
        var now = Clock.Now();
        return Run(
            "UPDATE purchase SET status = 'paid', paidAt = @now, handedAt = @now, handedBy = @by WHERE id = @id AND channel = 'counter' AND method = 'square' AND status = 'pending'",
            new { id, by, now }) > 0;
    }

    IReadOnlyList<Order> Many(string sql, object args)
    {
        using var c = db.Open();
        return WithItems(c, c.Query<Order>(sql, args));
    }

    /// <summary>
    /// 管理画面の注文一覧。決済画面を開いただけのものと、メールの無いネットの注文 (決済に進まなかった) は出さない。
    /// 要対応の印 (Problem) のある注文は、決済前でも出す。
    /// 入金待ちを先に、あとは新しい順。
    /// </summary>
    public IReadOnlyList<Order> List(int limit = 300) => Many(
        $"""
        SELECT {Cols} FROM purchase
        WHERE problem IS NOT NULL OR (status != 'open' AND (channel = 'counter' OR email IS NOT NULL))
        ORDER BY CASE status WHEN 'pending' THEN 0 ELSE 1 END, createdAt DESC LIMIT @limit
        """,
        new { limit });

    /// <summary>ネットの注文で入金待ちの数 (管理画面の見出しに出す)。</summary>
    public long CountPending()
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM purchase WHERE status = 'pending' AND channel = 'online'");
    }

    /// <summary>まだ渡していないもの (その種類の商品を含む、支払い済みか当日払い)。古い順。</summary>
    public IReadOnlyList<Order> AwaitingHand(string kind) => Many(
        $"""
        SELECT {Cols} FROM purchase p WHERE handedAt IS NULL AND status IN ('paid', 'unpaid')
        AND EXISTS (SELECT 1 FROM purchase_item i WHERE i.purchaseId = p.id AND i.kind = @kind)
        ORDER BY createdAt
        """,
        new { kind });

    /// <summary>最近渡したもの (その種類の商品を含む)。新しい順。</summary>
    public IReadOnlyList<Order> RecentlyHanded(string kind, int limit = 20) => Many(
        $"""
        SELECT {Cols} FROM purchase p WHERE handedAt IS NOT NULL
        AND EXISTS (SELECT 1 FROM purchase_item i WHERE i.purchaseId = p.id AND i.kind = @kind)
        ORDER BY handedAt DESC LIMIT @limit
        """,
        new { kind, limit });
}
