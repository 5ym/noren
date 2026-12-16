using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Noren.Domain;

namespace Noren.Data;

/// <summary>管理画面に返す、人が読む失敗。Status は HTTP の答え (ファイルの上限は 411・413。docs/saas.md の「PR 17c」)</summary>
public sealed class ProductException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>商品・種類・送るファイル・画像。ファイルの実体は PRODUCTS_DIR/&lt;slug&gt;/ にある。</summary>
public sealed partial class Products(Db db, string dir)
{
    /// <summary>環境変数 PRODUCTS_DIR (既定 data/products) の置き場。</summary>
    public static string DirFromEnvironment() => Env.Get("PRODUCTS_DIR") ?? "data/products";

    /// <summary>店のファイル (送るファイルと画像) の合計の上限のバイト数 (saas。docs/saas.md の「PR 17c」)。null なら数えない (single)</summary>
    public long? MaxBytes { get; init; }

    /// <summary>同じ置き場のアップロードと画像の保存を、プロセスの中で 1 つずつにする (確かめから書き終わりまで)</summary>
    static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.Ordinal);

    /// <summary>置き場の合計のバイト数 (書きかけの .uploading も)</summary>
    public long UsedBytes() => Directory.Exists(dir)
        ? Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(SizeOf)
        : 0;

    /// <summary>ファイルの大きさ。無いか、数えている間に消えたら 0 (削除は錠の外で動く)</summary>
    static long SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException)
        {
            return 0;
        }
    }

    SemaphoreSlim Gate => Locks.GetOrAdd(Path.GetFullPath(dir), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// 置き場の錠を取ってから write を走らせる (同じ置き場の書き込みはプロセスの中で 1 つずつ。画像の番号もこの中で決める)。
    /// 上限があれば「今の合計 − 置き換えるもの + 足す大きさ」を確かめ、
    /// 大きさが分からない (Content-Length が無い) ときは 411、超えるときは 413 で、何も書かない
    /// </summary>
    async Task Store(long? size, IEnumerable<string> replaced, Func<Task> write)
    {
        if (MaxBytes is not null && size is null) throw new ProductException("ファイルの大きさが分かりません (Content-Length が要ります)", 411);
        var gate = Gate;
        await gate.WaitAsync();
        try
        {
            if (MaxBytes is { } max && UsedBytes() - replaced.Sum(SizeOf) + size > max)
                throw new ProductException($"ファイルの置き場の上限 ({max / (1024 * 1024)} MB) を超えます。使わないファイルを消してください", 413);
            await write();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// 置き場の中に収まるパスだけ返す。slug やファイル名は呼ぶ側でも確かめているが、
    /// 「../」などで PRODUCTS_DIR の外を指せないよう、ここでも必ず確かめる。
    /// </summary>
    string Within(string path)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
        var full = Path.GetFullPath(path);
        if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ProductException("そのパスは使えません");
        return full;
    }

    /// <summary>名前のフォルダ部分を捨てたファイル名。空なら (フォルダそのものを指すので) 使えない</summary>
    static string NameOnly(string name) =>
        Path.GetFileName(name) is { Length: > 0 } b ? b : throw new ProductException("そのファイル名は使えません");

    string DirOf(string slug) =>
        Catalog.Slug().IsMatch(slug) ? Within(Path.Combine(dir, slug)) : throw new ProductException("商品が見つかりません");
    /// <summary>決済後に送るファイル。このフォルダにあるものを全部送る (download だけ)</summary>
    string FilesDirOf(string slug) => Path.Combine(DirOf(slug), "files");
    public string FilePath(string slug, string file) => Within(Path.Combine(FilesDirOf(slug), NameOnly(file)));
    /// <summary>画像の置き場。NN.ext の名前で、並びはファイル名。1 枚目が代表</summary>
    string ImagesDirOf(string slug) => Path.Combine(DirOf(slug), "images");
    public string ImagePath(string slug, string name) => Within(Path.Combine(ImagesDirOf(slug), NameOnly(name)));

    const string Cols = "slug, kind, name, price, listPrice, description, windowsOnly, payOnSite, active, sortOrder, createdAt, updatedAt";

    public IReadOnlyList<string> ListFiles(string slug)
    {
        var d = FilesDirOf(slug);
        if (!Directory.Exists(d)) return [];
        return Directory.EnumerateFiles(d)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(f => !f.EndsWith(".uploading", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    public IReadOnlyList<Variant> ListVariants(string slug)
    {
        using var c = db.Open();
        return c.Query<Variant>(
            "SELECT id AS Id, name AS Name, sortOrder AS SortOrder FROM variant WHERE productSlug = @slug ORDER BY sortOrder, id",
            Sql.Args(new { slug })).ToList();
    }

    ProductView View(Product p)
    {
        var files = p.Kind == Kind.Download ? ListFiles(p.Slug) : [];
        return new ProductView
        {
            Product = p with { Kind = Kind.IsKind(p.Kind) ? p.Kind : Kind.Download },
            Variants = p.Kind == Kind.Download ? [] : ListVariants(p.Slug),
            Files = files,
            Images = ListImages(p.Slug),
            DescriptionHtml = RichText.DescriptionHtml(p.Description),
            DescriptionText = RichText.DescriptionText(p.Description),
        };
    }

    public IReadOnlyList<ProductView> List(bool all = false)
    {
        using var c = db.Open();
        var rows = c.Query<Product>(
            $"SELECT {Cols} FROM product {(all ? "" : "WHERE active = 1")} ORDER BY sortOrder, createdAt").ToList();
        return rows.Select(View).ToList();
    }

    public ProductView? Get(string slug)
    {
        using var c = db.Open();
        var row = c.QuerySingleOrDefault<Product>($"SELECT {Cols} FROM product WHERE slug = @slug", Sql.Args(new { slug }));
        return row is null ? null : View(row);
    }

    static long ParsePrice(string? value, string label)
    {
        var raw = (value ?? "").Trim();
        if (raw == "") raw = "0";
        if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0 || n > 10_000_000)
            throw new ProductException($"{label}は 0 以上の整数(円)で入れてください");
        return n;
    }

    public ProductView Create(string? slug, string? name, string? price, string? kind)
    {
        slug = (slug ?? "").Trim();
        if (!Catalog.Slug().IsMatch(slug))
            throw new ProductException("slug は英小文字・数字・ハイフンで、先頭は英数字にしてください");
        name = (name ?? "").Trim();
        if (name == "") throw new ProductException("商品名を入れてください");
        var p = ParsePrice(price, "価格");
        kind ??= Kind.Download;
        if (!Kind.IsKind(kind)) throw new ProductException("商品の種類を選んでください");
        if (Get(slug) is not null) throw new ProductException($"{slug} はもうあります");
        var now = Clock.Now();
        using (var c = db.Open())
        {
            var sortOrder = c.ExecuteScalar<long>("SELECT COUNT(*) FROM product") + 1;
            c.Execute(
                "INSERT INTO product (slug, kind, name, price, sortOrder, createdAt, updatedAt) VALUES (@slug, @kind, @name, @p, @sortOrder, @now, @now)",
                new { slug, kind, name, p, sortOrder, now });
        }
        if (kind == Kind.Download) Directory.CreateDirectory(FilesDirOf(slug));
        return Get(slug)!;
    }

    /// <summary>
    /// エディタは HTML を出す。入口で sanitize しておくと、DB の中身をそのまま信じてよくなる
    /// (表示側でももう一度通すので二重だが、安いので構わない)。平文 (テストやシードの説明) はそのまま。
    /// </summary>
    static string NormalizeDescription(string? value)
    {
        var s = (value ?? "").Replace("\r\n", "\n").Trim();
        return RichText.IsHtml(s) ? RichText.Sanitize(s) : s;
    }

    public sealed record Update(
        string? Name, string? Price, string? ListPrice, string? Description,
        bool WindowsOnly, bool PayOnSite, bool Active, string? SortOrder);

    public ProductView Save(string slug, Update input)
    {
        var current = Get(slug) ?? throw new ProductException("商品が見つかりません");
        var name = (input.Name ?? "").Trim();
        if (name == "") throw new ProductException("商品名を入れてください");
        var price = ParsePrice(input.Price, "価格");
        var listRaw = (input.ListPrice ?? "").Trim();
        long? listPrice = listRaw == "" ? null : ParsePrice(listRaw, "通常価格");
        var sortOrder = ParsePrice(string.IsNullOrWhiteSpace(input.SortOrder) ? "0" : input.SortOrder, "並び順");
        var isDownload = current.Kind == Kind.Download;
        using var c = db.Open();
        c.Execute(
            """
            UPDATE product SET name = @name, price = @price, listPrice = @listPrice, description = @description,
              windowsOnly = @windowsOnly, payOnSite = @payOnSite, active = @active, sortOrder = @sortOrder, updatedAt = @now
            WHERE slug = @slug
            """,
            new
            {
                name,
                price,
                listPrice,
                description = NormalizeDescription(input.Description),
                // 種類に関係の無い印は落とす (画面に出していなくても、送られてきたら無視する)
                windowsOnly = isDownload && input.WindowsOnly ? 1 : 0,
                payOnSite = !isDownload && input.PayOnSite ? 1 : 0,
                active = input.Active ? 1 : 0,
                sortOrder,
                now = Clock.Now(),
                slug,
            });
        return Get(slug)!;
    }

    /// <summary>行もフォルダも消す。売った履歴 (purchase) は明細に名前を写してあるので残る。</summary>
    public void Delete(string slug)
    {
        using (var c = db.Open()) c.Execute("DELETE FROM product WHERE slug = @slug", new { slug });
        if (Directory.Exists(DirOf(slug))) Directory.Delete(DirOf(slug), recursive: true);
    }

    void Touch(string slug)
    {
        using var c = db.Open();
        c.Execute("UPDATE product SET updatedAt = @now WHERE slug = @slug", new { now = Clock.Now(), slug });
    }

    // ---- 種類 (サイズなど) -------------------------------------------------------------

    const int MaxVariants = 30;

    [GeneratedRegex(@"\r?\n|,|、")]
    private static partial Regex VariantSeparator();

    static string VariantName(string? value)
    {
        var name = (value ?? "").Trim();
        if (name == "") throw new ProductException("種類の名前を入れてください");
        if (name.Length > 40) throw new ProductException("種類の名前は 40 文字までにしてください");
        return name;
    }

    ProductView RequireVariantable(string slug)
    {
        var p = Get(slug) ?? throw new ProductException("商品が見つかりません");
        if (p.Kind == Kind.Download) throw new ProductException("ダウンロード商品には種類を付けられません");
        return p;
    }

    /// <summary>末尾に足す。複数行なら 1 行 1 つ</summary>
    public void AddVariants(string slug, string? text)
    {
        var p = RequireVariantable(slug);
        var names = VariantSeparator().Split(text ?? "").Select(s => s.Trim()).Where(s => s != "").ToList();
        if (names.Count == 0) throw new ProductException("種類の名前を入れてください");
        if (p.Variants.Count + names.Count > MaxVariants) throw new ProductException($"種類は {MaxVariants} 個までです");
        var checkedNames = names.Select(VariantName).ToList();
        var order = p.Variants.Count == 0 ? 0 : p.Variants.Max(v => v.SortOrder);
        db.Tx((c, tx) =>
        {
            foreach (var n in checkedNames)
            {
                c.Execute("INSERT INTO variant (productSlug, name, sortOrder) VALUES (@slug, @n, @order)",
                    new { slug, n, order = ++order }, tx);
            }
        });
        Touch(slug);
    }

    (ProductView P, Variant V) VariantOf(string slug, string? id)
    {
        var p = RequireVariantable(slug);
        var v = long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? p.Variants.FirstOrDefault(x => x.Id == n)
            : null;
        return (p, v ?? throw new ProductException("その種類はありません"));
    }

    public void RenameVariant(string slug, string? id, string? name)
    {
        var (_, v) = VariantOf(slug, id);
        var checkedName = VariantName(name);
        using (var c = db.Open()) c.Execute("UPDATE variant SET name = @checkedName WHERE id = @id", new { checkedName, id = v.Id });
        Touch(slug);
    }

    /// <summary>消しても注文の明細には名前が写してあるので困らない</summary>
    public void RemoveVariant(string slug, string? id)
    {
        var (_, v) = VariantOf(slug, id);
        using (var c = db.Open()) c.Execute("DELETE FROM variant WHERE id = @id", new { id = v.Id });
        Touch(slug);
    }

    /// <summary>1 つ前後に動かす。並びは振り直す</summary>
    public void MoveVariant(string slug, string? id, int dir)
    {
        var (p, v) = VariantOf(slug, id);
        var list = p.Variants.ToList();
        var i = list.FindIndex(x => x.Id == v.Id);
        var j = i + dir;
        if (j < 0 || j >= list.Count) return;
        (list[i], list[j]) = (list[j], list[i]);
        db.Tx((c, tx) =>
        {
            for (var k = 0; k < list.Count; k++)
                c.Execute("UPDATE variant SET sortOrder = @o WHERE id = @id", new { o = k + 1, id = list[k].Id }, tx);
        });
        Touch(slug);
    }

    // ---- 送るファイル (download) --------------------------------------------------------

    /// <summary>アップロードされたファイル名を、フォルダの中に収まる 1 つの名前にする。</summary>
    public static string SafeFileName(string name)
    {
        var normalized = name.Replace('\\', '/');
        var b = normalized[(normalized.LastIndexOf('/') + 1)..].Trim();
        if (b is "" or "." or ".." || b.StartsWith('.') || b.EndsWith(".uploading", StringComparison.Ordinal) || b.Length > 200)
            throw new ProductException("そのファイル名は使えません");
        return b;
    }

    /// <summary>ストリームのままディスクに落とす。数百 MB のファイルをメモリに載せない。length は本文の大きさ (上限のある saas では要る)</summary>
    public async Task SaveFile(string slug, string name, Stream body, CancellationToken ct, long? length = null)
    {
        var p = Get(slug) ?? throw new ProductException("商品が見つかりません");
        if (p.Kind != Kind.Download) throw new ProductException("ファイルを送るのはダウンロード商品だけです");
        Directory.CreateDirectory(FilesDirOf(slug));
        var path = FilePath(slug, SafeFileName(name));
        // 途中で切れた半端なファイルを売り物にしない: 別名に書いて、終わってから差し替える
        var tmp = path + ".uploading";
        await Store(length, [path, tmp], async () =>
        {
            try
            {
                await using (var f = File.Create(tmp)) await body.CopyToAsync(f, ct);
                if (new FileInfo(tmp).Length == 0) throw new ProductException("空のファイルです");
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                File.Delete(tmp);
                throw;
            }
        });
        Touch(slug);
    }

    public void RemoveFile(string slug, string name)
    {
        var path = FilePath(slug, SafeFileName(name));
        File.Delete(path);
        Touch(slug);
    }

    // ---- 画像 ----------------------------------------------------------------------

    static readonly Dictionary<string, string> ImageTypes = new()
    {
        ["image/jpeg"] = "jpg",
        ["image/png"] = "png",
        ["image/webp"] = "webp",
        ["image/gif"] = "gif",
        ["image/avif"] = "avif",
    };

    /// <summary>images/ の中で画像として扱う名前。NN.ext だけ</summary>
    [GeneratedRegex(@"^\d{2}\.(jpg|png|webp|gif|avif)$")]
    private static partial Regex ImageName();

    const int MaxImages = 12;

    /// <summary>配信のときの content-type。名前が形式に合わなければ null</summary>
    public static string? ImageMime(string name)
    {
        var m = ImageName().Match(name);
        return m.Success ? ImageTypes.First(kv => kv.Value == m.Groups[1].Value).Key : null;
    }

    /// <summary>配信する画像のパス。URL の名前は置き場の画像の一覧にあるものだけ通す (無い・形式違い・「../」は null)</summary>
    public string? ServedImagePath(string slug, string name) =>
        ListImages(slug).Contains(name) ? ImagePath(slug, name) : null;

    /// <summary>画像の一覧 (表示順)。</summary>
    public IReadOnlyList<string> ListImages(string slug)
    {
        var d = ImagesDirOf(slug);
        if (!Directory.Exists(d)) return [];
        return Directory.EnumerateFiles(d)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(f => ImageName().IsMatch(f))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>末尾に 1 枚足す。番号は今ある最大 + 1</summary>
    public async Task SaveImage(string slug, string contentType, long size, Stream body, CancellationToken ct)
    {
        if (Get(slug) is null) throw new ProductException("商品が見つかりません");
        if (!ImageTypes.TryGetValue(contentType, out var ext)) throw new ProductException("画像は JPEG / PNG / WebP / GIF / AVIF で");
        if (size > 5 * 1024 * 1024) throw new ProductException("画像は 5MB までにしてください");
        if (size == 0) throw new ProductException("空のファイルです");
        Directory.CreateDirectory(ImagesDirOf(slug));
        // 番号は錠の中で決める (同時に 2 枚足しても同じ番号で上書きしない)。上限は合計に足して確かめる (docs/saas.md の「PR 17c」)
        await Store(size, [], async () =>
        {
            var current = ListImages(slug);
            if (current.Count >= MaxImages) throw new ProductException($"画像は {MaxImages} 枚までです");
            var next = current.Count > 0 ? int.Parse(current[^1][..2], CultureInfo.InvariantCulture) + 1 : 1;
            if (next > 99) throw new ProductException("画像を整理してから足してください");
            await using var f = new FileStream(ImagePath(slug, $"{next:00}.{ext}"), FileMode.CreateNew);
            await body.CopyToAsync(f, ct);
        });
        Touch(slug);
    }

    public async Task RemoveImage(string slug, string name)
    {
        if (!ImageName().IsMatch(name)) throw new ProductException("その画像はありません");
        var gate = Gate;
        await gate.WaitAsync();
        try
        {
            File.Delete(ImagePath(slug, name));
        }
        finally
        {
            gate.Release();
        }
        Touch(slug);
    }

    /// <summary>
    /// 1 枚を前後に動かす。番号を付け直すので、他の画像の名前も変わる
    /// (URL には updatedAt が付いているので、古い名前がキャッシュされていても困らない)。
    /// </summary>
    public async Task MoveImage(string slug, string name, int dir)
    {
        // 番号を付け直す間に画像を足す・外すをさせない (SaveImage と同じ錠)
        var gate = Gate;
        await gate.WaitAsync();
        try
        {
            var names = ListImages(slug).ToList();
            var i = names.IndexOf(name);
            if (i < 0) throw new ProductException("その画像はありません");
            var j = i + dir;
            if (j < 0 || j >= names.Count) return;
            (names[i], names[j]) = (names[j], names[i]);
            // 一度 tmp を挟む: 01 → 02 と 02 → 01 を直接やると片方が消える
            var tmps = names.Select((n, k) =>
            {
                var tmp = ImagePath(slug, $"tmp-{k}-{n}");
                File.Move(ImagePath(slug, n), tmp);
                return tmp;
            }).ToList();
            for (var k = 0; k < tmps.Count; k++)
                File.Move(tmps[k], ImagePath(slug, $"{k + 1:00}.{names[k][3..]}"));
        }
        finally
        {
            gate.Release();
        }
        Touch(slug);
    }

    sealed record Sample(string Slug, string Kind, string Name, long Price, string Description, bool PayOnSite, string[] Variants, string? File = null, string FileText = "");

    /// <summary>
    /// 最初の起動で、種類ごとに見本の商品を 1 つずつ入れる (触って試せるように)。
    /// 一度でも商品があれば何もしない。管理画面で消せば消えたまま。SAMPLE_PRODUCTS=false で入れない。
    /// </summary>
    public bool SeedIfEmpty()
    {
        if (Env.Get("SAMPLE_PRODUCTS") == "false") return false;
        using var c = db.Open();
        if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM product") > 0) return false;
        Sample[] samples =
        [
            new("sample-guide", Kind.Download, "見本のダウンロード商品", 500,
                "<p>お支払いが済むと、ファイルを添付したメールとダウンロード用のリンクが届きます。</p><p>管理画面で説明・画像・送るファイルを差し替えてください。</p>",
                false, [], "sample.txt", "noren の見本のファイルです。\n"),
            new("sample-tshirt", Kind.Goods, "見本の T シャツ", 2500,
                "<p>会場で受け取る商品の見本です。サイズを選んで注文すると、受け取り用の QR がメールで届きます。</p>",
                true, ["S", "M", "L", "XL"]),
            new("sample-ticket", Kind.Ticket, "見本の入場チケット", 1000,
                "<p>入場チケットの見本です。開催日時と会場をここに書いてください。受付でメールの QR を見せると入場できます。</p>",
                true, ["一般", "学生"]),
        ];
        var now = Clock.Now();
        db.Tx((tc, tx) =>
        {
            for (var i = 0; i < samples.Length; i++)
            {
                var s = samples[i];
                tc.Execute(
                    "INSERT INTO product (slug, kind, name, price, description, payOnSite, sortOrder, createdAt, updatedAt) VALUES (@Slug, @Kind, @Name, @Price, @Description, @pay, @order, @now, @now)",
                    new { s.Slug, s.Kind, s.Name, s.Price, s.Description, pay = s.PayOnSite ? 1 : 0, order = i + 1, now }, tx);
                for (var k = 0; k < s.Variants.Length; k++)
                {
                    tc.Execute("INSERT INTO variant (productSlug, name, sortOrder) VALUES (@Slug, @n, @o)",
                        new { s.Slug, n = s.Variants[k], o = k + 1 }, tx);
                }
            }
        });
        foreach (var s in samples)
        {
            if (s.File is not { } file) continue;
            Directory.CreateDirectory(FilesDirOf(s.Slug));
            File.WriteAllText(FilePath(s.Slug, s.File), s.FileText);
        }
        return true;
    }
}
