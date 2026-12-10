using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Noren.Domain;

namespace Noren.Data;

/// <summary>注文 (purchase と purchase_item)。状態の移り方はここに集める。</summary>
public sealed class Orders(Db db)
{
    const string Cols =
        "id AS Id, token AS Token, code AS Code, channel AS Channel, method AS Method, status AS Status, sessionId AS SessionId, " +
        "email AS Email, name AS Name, amount AS Amount, createdAt AS CreatedAt, paidAt AS PaidAt, expiresAt AS ExpiresAt, " +
        "mailedAt AS MailedAt, handedAt AS HandedAt, handedBy AS HandedBy, paymentIntentId AS PaymentIntentId, buyerKey AS BuyerKey, feeAmount AS FeeAmount";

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
        /// <summary>注文のときにログインしていた買う人 (control の buyer.key。docs/saas.md の「PR 7」)</summary>
        public string? BuyerKey { get; init; }
        /// <summary>Square の戻りを照らす 1 回きりの値 (当日販売の Square だけ)。DB にはハッシュだけを書く</summary>
        public string? SquareNonce { get; init; }
        /// <summary>プラットフォームの手数料 (saas の Checkout の注文だけ。docs/saas.md の「PR 13」)</summary>
        public long? FeeAmount { get; init; }
    }

    static List<Order> WithItems(SqliteConnection c, IEnumerable<Order> orders)
    {
        var list = orders.ToList();
        if (list.Count == 0) return list;
        var items = c.Query<OrderItem>(
            $"SELECT {ItemCols} FROM purchase_item WHERE purchaseId IN @ids ORDER BY id",
            Sql.Args(new { ids = list.Select(o => o.Id).ToArray() })).ToLookup(i => i.PurchaseId);
        return list.Select(o => o with { Items = items[o.Id].ToList() }).ToList();
    }

    Order? One(string column, object value)
    {
        using var c = db.Open();
        var o = c.QuerySingleOrDefault<Order>($"SELECT {Cols} FROM purchase WHERE {column} = @value", Sql.Args(new { value }));
        return o is null ? null : WithItems(c, [o])[0];
    }

    public Order? ById(long id) => One("id", id);
    public Order? ByToken(string token) => One("token", token);
    public Order? ByCode(string code) => One("code", code);
    public Order? BySession(string sessionId) => One("sessionId", sessionId);

    /// <summary>返金のイベントから引く。1 つの PaymentIntent は 1 つの注文にしか書かない (AttachPaymentIntent)</summary>
    public Order? ByPaymentIntent(string paymentIntentId)
    {
        using var c = db.Open();
        var o = c.Query<Order>($"SELECT {Cols} FROM purchase WHERE paymentIntentId = @paymentIntentId ORDER BY id LIMIT 1", Sql.Args(new { paymentIntentId })).SingleOrDefault();
        return o is null ? null : WithItems(c, [o])[0];
    }

    /// <summary>支払いの PaymentIntent を書く。もう別の値が入っていれば書き換えない</summary>
    public void AttachPaymentIntent(long id, string paymentIntentId) =>
        Run("UPDATE purchase SET paymentIntentId = @paymentIntentId WHERE id = @id AND paymentIntentId IS NULL", new { id, paymentIntentId });

    /// <summary>
    /// 全額の返金 (full。呼び手が Stripe から取り直した charge で決める) なら注文を「返金済み」にする。
    /// 決済前・入金待ちの注文も (納品のメールより先に返金が届いた・メールの再送の間に返した)。
    /// 返金が失敗・取り消されて全額でなくなったら、「返金済み」を「決済前」に戻す (呼び手が Stripe の Session で決済の完了と同じ道を通し直す)。
    /// 状態がどう変わったか (refunded・unrefunded・null) を返す
    /// </summary>
    public string? SetRefunded(long id, bool full) =>
        db.Tx((c, tx) =>
        {
            if (c.Execute(
                    "UPDATE purchase SET status = 'refunded' WHERE id = @id AND @full AND status IN ('open', 'pending', 'paid')",
                    new { id, full }, tx) > 0)
                return Status.Refunded;
            return c.Execute(
                    "UPDATE purchase SET status = 'open' WHERE id = @id AND NOT @full AND status = 'refunded'",
                    new { id, full }, tx) > 0
                ? "unrefunded"
                : null;
        });

    /// <summary>
    /// 取り込んだ Stripe の注文 (sessionId があり feeAmount が無い。saas の Checkout の注文はいつも feeAmount を持つ) を、
    /// 支払い済みと返金済みの間で替える (docs/saas.md の「PR 19」。古いアカウントのイベントは届かない)。今の状態が from の行だけ。替えたら true
    /// </summary>
    public bool SetImportedRefunded(string code, bool refunded) =>
        db.Tx((c, tx) => c.Execute(
            "UPDATE purchase SET status = @to WHERE code = @code AND status = @from AND sessionId IS NOT NULL AND feeAmount IS NULL",
            new { code, from = refunded ? Status.Paid : Status.Refunded, to = refunded ? Status.Refunded : Status.Paid }, tx) == 1);

    /// <summary>取り込んだ Stripe の注文か (SetImportedRefunded で替えられる。saas でだけ意味がある)</summary>
    public static bool Imported(Order o) => o.SessionId is not null && o.FeeAmount is null;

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
                INSERT INTO purchase (token, code, channel, method, status, email, name, amount, createdAt, paidAt, handedAt, handedBy, buyerKey, squareNonce, feeAmount)
                VALUES (@token, @code, @Channel, @Method, @Status, @Email, @Name, @amount, @now, @paidAt, @handedAt, @HandedBy, @BuyerKey, @squareNonce, @FeeAmount)
                RETURNING id
                """,
                Sql.Args(new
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
                    input.BuyerKey,
                    input.FeeAmount,
                    squareNonce = input.SquareNonce is { } n ? Sessions.Hash(n) : null,
                }), tx);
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

    int Run<[System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.PublicProperties)] TArgs>(string sql, TArgs args) where TArgs : notnull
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
        Run("UPDATE purchase SET mailedAt = @now WHERE id = @id AND mailedAt IS NULL AND status = 'paid'", new { id, now = Clock.Now() }) > 0;

    public void ReleaseMail(long id) => Run("UPDATE purchase SET mailedAt = NULL WHERE id = @id", new { id });

    /// <summary>このメールアドレスで、いまから ms のあいだに作られた Stripe を通さない注文の数 (予約の連投よけ)</summary>
    public long RecentReservations(string email, long ms)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM purchase WHERE email = @email COLLATE NOCASE AND method IN ('cash', 'free') AND createdAt > @since",
            Sql.Args(new { email, since = Clock.Now() - ms }));
    }

    /// <summary>
    /// 手数料の無い注文 (会場の外の申し込みと当日払いの予約) を、このアドレスで受けてよいか (saas の上限。docs/saas.md の「PR 17c」)。
    /// since からのアドレスの数が limit 未満か、もう数えたアドレスなら受ける
    /// </summary>
    public bool FreeBuyerAllowed(string email, long since, int limit)
    {
        using var c = db.Open();
        const string Free = "channel = 'online' AND method IN ('cash', 'free') AND createdAt >= @since";
        if (c.ExecuteScalar<long>($"SELECT COUNT(*) FROM purchase WHERE {Free} AND email = @email COLLATE NOCASE", Sql.Args(new { email, since })) > 0) return true;
        return c.ExecuteScalar<long>($"SELECT COUNT(DISTINCT lower(email)) FROM purchase WHERE {Free}", Sql.Args(new { since })) < limit;
    }

    /// <summary>since から受けた、手数料の無い注文のアドレスの数 (管理画面に出す)</summary>
    public long FreeBuyers(long since)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long>("SELECT COUNT(DISTINCT lower(email)) FROM purchase WHERE channel = 'online' AND method IN ('cash', 'free') AND createdAt >= @since", Sql.Args(new { since }));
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

    /// <summary>
    /// Square POS の戻り (/staff/square)。REQUEST_METADATA は「番号.値」。番号の注文が当日販売の Square で、値のハッシュが合うときだけ、
    /// 会計待ちなら済ませてその注文を返す (済んでいればそのまま返す)。合わなければ null (docs/saas.md の「PR 9」)
    /// </summary>
    public Order? SquareReturn(string? metadata, string by)
    {
        var dot = metadata?.IndexOf('.', StringComparison.Ordinal) ?? -1;
        if (dot < 0) return null;
        var code = metadata![..dot];
        var nonce = metadata[(dot + 1)..];
        if (!OrderCode.IsCode(code) || nonce.Length == 0) return null;
        var order = ByCode(code);
        if (order is null || order.Channel != Channel.Counter || order.Method != "square") return null;
        using (var c = db.Open())
        {
            var hash = c.ExecuteScalar<string?>("SELECT squareNonce FROM purchase WHERE id = @id", Sql.Args(new { id = order.Id }));
            if (hash is null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Sessions.Hash(nonce)))) return null;
        }
        SettleSquare(order.Id, by);
        // 済んだ注文への同じ戻り (再読み込み) だけ済んだと返す。取り消し・期限切れの注文は渡さない
        var after = ById(order.Id);
        return after?.Status == Status.Paid ? after : null;
    }

    /// <summary>Square で会計が済んだ (当日販売)。会計待ちのものだけ</summary>
    public bool SettleSquare(long id, string by)
    {
        var now = Clock.Now();
        return Run(
            "UPDATE purchase SET status = 'paid', paidAt = @now, handedAt = @now, handedBy = @by WHERE id = @id AND channel = 'counter' AND method = 'square' AND status = 'pending'",
            new { id, by, now }) > 0;
    }

    IReadOnlyList<Order> Many(string sql, Sql.SqlArgs args)
    {
        using var c = db.Open();
        return WithItems(c, c.Query<Order>(sql, args));
    }

    /// <summary>
    /// 管理画面の注文一覧。決済画面を開いただけのものと、メールの無いネットの注文 (決済に進まなかった) は出さない。
    /// 入金待ちを先に、あとは新しい順。
    /// </summary>
    public IReadOnlyList<Order> List(int limit = 300) => Many(
        $"""
        SELECT {Cols} FROM purchase
        WHERE status != 'open' AND (channel = 'counter' OR email IS NOT NULL)
        ORDER BY CASE status WHEN 'pending' THEN 0 ELSE 1 END, createdAt DESC LIMIT @limit
        """,
        Sql.Args(new { limit }));

    /// <summary>
    /// 買う人の注文の一覧 (docs/saas.md の「PR 6」「PR 7」)。確かめたアドレス (ASCII の小文字) と同じアドレスで作ってから 1 年以内のもの
    /// (アドレスの持ち主が替わるため) と、ログインして作ったもの (buyerKey が keys のどれか)。決済前は出さない。新しい順
    /// </summary>
    public IReadOnlyList<Order> ForBuyer(string? email, IReadOnlyList<string> keys, int limit = 300) => Many(
        $"""
        SELECT {Cols} FROM purchase
        WHERE status != 'open' AND ((@email IS NOT NULL AND lower(email) = @email AND createdAt > @since) OR buyerKey IN @keys)
        ORDER BY createdAt DESC LIMIT @limit
        """,
        Sql.Args(new { email, keys, since = Clock.Now() - (long)TimeSpan.FromDays(365).TotalMilliseconds, limit }));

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
        Sql.Args(new { kind }));

    /// <summary>最近渡したもの (その種類の商品を含む)。新しい順。</summary>
    public IReadOnlyList<Order> RecentlyHanded(string kind, int limit = 20) => Many(
        $"""
        SELECT {Cols} FROM purchase p WHERE handedAt IS NOT NULL
        AND EXISTS (SELECT 1 FROM purchase_item i WHERE i.purchaseId = p.id AND i.kind = @kind)
        ORDER BY handedAt DESC LIMIT @limit
        """,
        Sql.Args(new { kind, limit }));
}
