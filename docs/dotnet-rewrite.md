# .NET への書き換え

**書き換えは終わりました (2026-12-05)。** SvelteKit のアプリのコードは消し、このリポジトリは .NET のアプリだけです。下は計画と判断の記録として残します。
その後 Bun・Node・TypeScript も外し、e2e も C# にしました (進め方の 5)。

noren を SvelteKit + Bun から .NET (ASP.NET Core と Blazor) に書き換える計画です。
同時に、見た目を [denpa の design.md](https://github.com/danything/denpa/blob/main/docs/design.md) の決まりにそろえ、画面を組み直します。
文章は [denpa の writing.md](https://github.com/danything/denpa/blob/main/docs/writing.md) の決まりで書きます。

## 変えないもの

**DB・ファイルの置き場・URL・環境変数は今のまま使います。** 動いている店を、データを移さずに入れ替えられるようにするためです。

- DB は同じ SQLite のファイル (`DB_PATH`、既定は `data/noren.db`) を同じテーブルのまま読み書きする。テーブルの形 (`CREATE TABLE IF NOT EXISTS`) も同じ文を流す
- 商品のファイルと画像は `PRODUCTS_DIR/<slug>/files/` と `PRODUCTS_DIR/<slug>/images/NN.ext` のまま
- 店の設定 (`setting` テーブル) のキーと値の形 (リンクは `[{"label":…,"href":…}]` の JSON) も同じ
- ログインの控え (`session` テーブル) とクッキーの名前 `noren_session` も同じ。入れ替えたあともログインし直さずに使える
- URL は全部残す。客に送ったメールのリンク (`/orders/<token>`、`/dl/<token>/<slug>/<file>`) と、QR に入れた `/staff/o/<code>` は、入れ替えたあとも同じ所を開く
- 環境変数の名前と意味は [README](../README.md) の表のまま。コンテナの uid (1000:1000) とボリュームの場所 (`/usr/src/app/data`、`/usr/src/app/files`) も同じ
- Stripe の Webhook の URL (`/api/stripe/webhook`) と、扱うイベントの 4 つ、返す状態コードと本文も同じ

データの移行はありません。入れ替えはイメージを差し替えるだけで済みます。

## 機能の対応

| SvelteKit の今のもの                                      | .NET での置き場                                                                  |
| --------------------------------------------------------- | -------------------------------------------------------------------------------- |
| `src/lib/server/db.ts` (bun:sqlite)                       | `Data/Db.cs`・`Data/Sql.cs` (Microsoft.Data.Sqlite と、自前の小さな読み書き)     |
| `src/lib/server/products.ts`                              | `Data/Products.cs`                                                               |
| `src/lib/server/purchase.ts`                              | `Data/Orders.cs`                                                                 |
| `src/lib/server/settings.ts`、`src/lib/shop.ts`           | `Data/Settings.cs`、`Domain/Shop.cs`                                             |
| `src/lib/server/random.ts`                                | `Data/Random.cs`                                                                 |
| `src/lib/server/selection.ts`                             | `Domain/Selection.cs`                                                            |
| `src/lib/richtext.ts`                                     | `Domain/RichText.cs` (同じ許可リスト・同じ出力)                                  |
| `src/lib/product.ts`、`src/lib/order.ts`                  | `Domain/Product.cs`、`Domain/Order.cs`                                           |
| `src/lib/server/stripe.ts`・`checkout.ts`・`webhook.ts`   | `Services/Stripe.cs`・`Checkout.cs` (HttpClient で自前。署名の検証は Stripe.net) |
| `src/lib/server/smtp.ts`・`mail.ts`・`deliver.ts`         | `Services/Smtp.cs`・`Mailer.cs` (smtp.ts を移した自前。件名と本文は今の文のまま) |
| `src/lib/server/oidc.ts`・`session.ts`、`hooks.server.ts` | `Services/Oidc.cs` (公式の OpenIdConnect と、DB に持つセッション)                |
| `src/lib/server/qr.ts` (qrcode)                           | `Services/` (QRCoder で SVG)                                                     |
| `src/lib/server/notify.ts`・`square.ts`・`download.ts`    | `Services/`                                                                      |
| `src/routes/**/+page.svelte`                              | `Components/Pages/*.razor` (Static SSR)                                          |
| `src/routes/**/+server.ts`                                | Minimal API (`Endpoints/`)                                                       |
| Blades (Pico) の CSS                                      | `wwwroot/app.css` (denpa の色・間隔・角丸の値を写す。npm は使わない)             |
| Tiptap のエディタ                                         | `wwwroot/js/editor.js` (contenteditable。依存なし)                               |
| html5-qrcode の読み取り                                   | `wwwroot/js/scan.js` (BarcodeDetector。無い端末は zxing-wasm を Worker で)       |
| `tests/*.test.ts` (bun test)                              | `tests/Noren.Tests` (TUnit)                                                      |
| `e2e/*.spec.ts` (Playwright)                              | そのまま使う。`NOREN_APP=dotnet` で `e2e/serve.ts` が .NET のアプリを起動する    |

## 画面の描き方 (レンダーモード)

**全部の画面を Static SSR で描きます。** Interactive Server・WebAssembly・Auto は使いません。

- 客の画面 (商品一覧・商品ページ・注文ページ) は、検索エンジンと SNS のプレビューが読めるように HTML を 1 回で返す。Static SSR ならそのまま満たせる
- 客はメールのリンク (`/orders/<token>`) を、会場の弱い回線のスマホで開く。Interactive Server は SignalR の接続を張り続けるので、切れると画面が止まる。WebAssembly は最初に数 MB を読む。Static SSR は HTML とフォームの送信だけで動く
- スタッフの画面も、会場の回線で使う。受け取りの記録・当日販売はフォームの送信 1 回で終わる操作なので、常時の接続は要らない
- 管理画面 (商品の編集・注文の一覧) も、保存はフォームの送信で足りる。ファイルのアップロードの進み具合と、エディタだけを小さな JS で足す
- サーバの状態を接続ごとに持たないので、プロセスの入れ替えでスタッフの画面が切れない

JS が要る所は、ビルドの道具を使わない素の JS を `wwwroot/js/` に置き、JS が無くてもフォームとして動く形にします (今の `use:enhance` と同じ考え方)。

(のちに、JS は `src/Noren/Scripts/*.ts` に TypeScript で書き、ビルドが TypeScript 7 の tsc (Go の実行ファイル。Node は使わない) で型を確かめて `wwwroot/js/` に書き出す形にしました。README の「画面のスクリプト (TypeScript)」)

| 画面                   | JS で足すこと                                                            |
| ---------------------- | ------------------------------------------------------------------------ |
| 商品ページ             | 画像の切り替えと拡大 (gallery.js)                                        |
| 管理の商品の編集       | 説明のエディタ (editor.js)、ファイルのアップロードの進み具合 (upload.js) |
| 管理のお店の設定       | 「お店について」のエディタ (editor.js)                                   |
| スタッフの QR 読み取り | カメラで読む (scan.js)                                                   |
| スタッフの当日販売     | 合計の表示、Square POS を開く (sell.js)                                  |

## 使うもの

### .NET

.NET 11 (2026-11-10 に公開、`net11.0`) を使います。ビルドは `mcr.microsoft.com/dotnet/sdk:11.0`、実行は `mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled` (distroless。シェルもパッケージマネージャも無い) です。
Blazor は Native AOT に対応しないので、実行は JIT (framework-dependent) です。
日付は日本時間に固定して自前で書式を組むので、ICU は使いません (`InvariantGlobalization`)。

### ライブラリの比べ方

種類ごとに 4〜5 の候補を、2026-12-04 に GitHub・NuGet・npm・jsDelivr から取った値で比べました。
「開いている issue」は GitHub の open_issues_count で、PR も数に入ります。dotnet/* はリポジトリ全体の数です。
NuGet の大きさは nupkg の大きさで、複数の TFM を含むので実際に配る量より大きく出ます。

#### SQLite の読み書き

| 候補                                           | ★      | 最新 (公開日)         | 最後のコミット | 開いている issue    | ライセンス | 大きさ (nupkg)               | NuGet の DL |
| ---------------------------------------------- | ------ | --------------------- | -------------- | ------------------- | ---------- | ---------------------------- | ----------- |
| Microsoft.Data.Sqlite (素の ADO.NET)           | 14,825 | 11.0.0 (2026-11-10)   | 2026-12-04     | 2,392 (efcore 全体) | MIT        | 30 KB + SQLite のネイティブ  | 151,344,352 |
| Dapper (上に重ねる)                            | 18,417 | 2.1.100 (2026-11-20)  | 2026-11-24     | 541                 | Apache-2.0 | 606 KB                       | 853,069,023 |
| EF Core (Microsoft.EntityFrameworkCore.Sqlite) | 14,825 | 11.0.0 (2026-11-10)   | 2026-12-04     | 2,392               | MIT        | 30 KB + 本体 1.5 MB + 1.1 MB | 325,409,978 |
| linq2db                                        | 3,337  | 6.6.0 (2026-11-18)    | 2026-12-04     | 752                 | MIT        | 14.7 MB                      | 29,940,103  |
| sqlite-net-pcl                                 | 4,454  | 1.11.285 (2026-07-13) | 2026-07-13     | 620                 | MIT        | 263 KB                       | 25,911,027  |

**Microsoft.Data.Sqlite だけを使い、Dapper は使いません。** SQLite は .NET に入っていないので、Microsoft.Data.Sqlite は外せません。今の SQL をそのまま移せて、書き換えの前後で同じ文が DB に届きます。
Dapper で使うのは、引数を `@名前` に渡すこと・`IN @list` を広げること・行を型に詰めることの 3 つだけでした。`Data/Sql.cs` の 100 行ほどで足りるので、自前にしました (最初の PR では Dapper を使い、2 本目で外した)。
テーブルは 6 つで、マイグレーションも変更追跡も要らないので、EF Core と linq2db は重さに見合いません。sqlite-net-pcl はテーブルの形を型から作るので、今のテーブルを読むのに向きません。

#### Stripe

| 候補                                   | ★     | 最新 (公開日)       | 最後のコミット | 開いている issue | ライセンス | 大きさ        | NuGet の DL |
| -------------------------------------- | ----- | ------------------- | -------------- | ---------------- | ---------- | ------------- | ----------- |
| Stripe.net (公式)                      | 1,533 | 53.2.0 (2026-11-19) | 2026-12-04     | 19               | Apache-2.0 | 14.6 MB       | 115,769,585 |
| HttpClient で自前                      | -     | -                   | -              | -                | -          | 0             | -           |
| ServiceStack.Stripe                    | 5,499 | 10.5.0 (2026-11-11) | 2026-12-01     | 35               | 商用の規約 | 248 KB + 依存 | 564,334     |
| Soenneker.Stripe.* (Stripe.net を包む) | 不明  | 11.0.x              | 不明           | 不明             | 不明       | 不明          | 545,207     |
| ToolUp.Stripe.Webhook                  | 1     | 0.2.8 (2026-12-03)  | 2026-12-04     | 0                | Apache-2.0 | 50 KB         | 752         |
| PaymentWebhooks.Net                    | 0     | 0.3.0 (2026-11-29)  | 2026-11-29     | 0                | MIT        | 36 KB         | 416         |

**HttpClient で自前に書きます。** 呼ぶのは Checkout Session の作成と取得、PaymentIntent の取得の 3 つの API だけで、Stripe.net (14.6 MB) は大きすぎます。
送るのはフォームの形 (`line_items[0][price_data][currency]` のような括弧の名前)、受けるのは JSON で、どちらも標準の HttpClient と System.Text.Json で扱えます。e2e の偽の Stripe には `STRIPE_API_URL` で向けます。
**Webhook の署名 (`t=<秒>,v1=<HMAC-SHA256>`) の確認だけは公式の Stripe.net (`EventUtility.ValidateSignature`) に任せます** (持ち主の判断、2026-12-05。最初は自前でした)。
お金の出入りを決める唯一の門なので、自前の 30 行より、Stripe が自分で保守して多くの人が使っているコードを信じます。時刻の許容幅は 300 秒、比べるのは時間が一定の比較で、テスト (`WebhookTests`) は正しい署名・本文の書き換え・署名の書き換え・古い時刻・秘密の入れ替え中の 2 つの v1 を、SDK を使わずに仕様どおりに作った署名で確かめます。
ToolUp と PaymentWebhooks.Net は小さいものの、使う人がほとんどいない出たばかりのもので、公式より安全とは言えません。
API の呼び出しは自前のままです (イメージに載る Stripe.net の DLL は使いますが、e2e の偽の Stripe が今の形のまま使えるため)。

#### メールの送信 (SMTP)

| 候補                                  | ★     | 最新 (公開日)        | 最後のコミット | 開いている issue | ライセンス | 大きさ | NuGet の DL           |
| ------------------------------------- | ----- | -------------------- | -------------- | ---------------- | ---------- | ------ | --------------------- |
| MailKit (MimeKit を含む)              | 6,881 | 5.0.0 (2026-11-10)   | 2026-12-03     | 9                | MIT        | 6.6 MB | 303,947,259           |
| System.Net.Mail.SmtpClient (組み込み) | -     | .NET に同梱          | -              | -                | MIT        | 0      | -                     |
| FluentEmail                           | 3,217 | 3.0.2 (2022-03-17)   | 2024-03-30     | 133              | MIT        | 29 KB  | 16,437,304            |
| jcamp.FluentEmail (フォーク)          | 80    | 5.0.0 (2026-12-02)   | 2026-12-02     | 0                | MIT        | 不明   | 584,709               |
| Rebex.Smtp / Mail.dll                 | 不明  | 8.0.9820 / 3.0.26318 | 不明           | 不明             | 商用       | 不明   | 1,412,752 / 6,898,179 |

**今の smtp.ts を C# に移します (MailKit は使いません)。** TLS の扱いは 2026-12-05 に見直し、自前のまま残しました: 465 番は最初から TLS、それ以外は既定で STARTTLS を必ず通し (サーバが断れば送らない。平文に落とさない)、証明書は SslStream の既定 (OS の信頼する CA と、ホスト名の一致) で確かめます。STARTTLS の前に読み込んだ平文は捨てます。平文で送るのは `SMTP_STARTTLS=false` を明示したときだけです (クラスタの中の smtp-relay 向け)。宛先・差出人・件名に改行があれば送りません。 送るのは 1 つのリレーへの 1 通ずつで、使う手順は EHLO・STARTTLS・AUTH LOGIN・MAIL・RCPT・DATA だけです。TcpClient と SslStream で 270 行ほどに収まり、MailKit (6.6 MB) は大きすぎます。
組み立てるメールの形 (境界の文字列・件名の encoded-word の割り方・添付の `filename*`) も今と同じなので、e2e の偽の SMTP が今のまま読めます。465 番の TLS と 587 番の STARTTLS の両方を扱います。
組み込みの SmtpClient は、Microsoft の docs が新しいコードでは使わないよう書いています。FluentEmail はテンプレートの層で、このアプリには要りません。

#### OpenID Connect のログイン

| 候補                                                     | ★      | 最新 (公開日)       | 最後のコミット | 開いている issue        | ライセンス | 大きさ          | NuGet の DL |
| -------------------------------------------------------- | ------ | ------------------- | -------------- | ----------------------- | ---------- | --------------- | ----------- |
| Microsoft.AspNetCore.Authentication.OpenIdConnect (公式) | 38,563 | 11.0.0 (2026-11-10) | 2026-12-04     | 4,582 (aspnetcore 全体) | MIT        | 102 KB          | 710,001,675 |
| OpenIddict.Client.AspNetCore                             | 5,310  | 7.10.1 (2026-12-03) | 2026-12-03     | 8                       | Apache-2.0 | 1.2 MB + 1.7 MB | 21,546,399  |
| Duende.AccessTokenManagement.OpenIdConnect               | 177    | 4.3.0 (2026-10-16)  | 2026-12-01     | 2                       | Apache-2.0 | 237 KB          | 12,911,850  |
| Duende.IdentityModel.OidcClient                          | 177    | 7.1.1 (2026-10-16)  | 2026-12-01     | 2                       | Apache-2.0 | 425 KB          | 5,122,742   |
| 自前 (今の oidc.ts を移す)                               | -      | -                   | -              | -                       | -          | 0               | -           |

**公式の Microsoft.AspNetCore.Authentication.OpenIdConnect を使います** (持ち主の判断、2026-12-05。最初は oidc.ts を移した自前でした)。
discovery・state・nonce・PKCE・コードの引き換え・ID トークンの署名と発行元・宛先・期限の確認は、ログインの安全を決める部分なので、自前の 300 行より多くの人が使って直され続けているコードに任せます。
DB の `session` に控えを書き、クッキー `noren_session` で読む今の形は変えません。ハンドラのサインインの先を、DB の控えを作る小さなスキーム (`SessionAuthHandler`) にしました。
ハンドラは、コードの引き換えで受けた ID トークンの署名の確認を仕様どおり省けるようにしています (TLS を頼る)。noren は署名を必ず求め、`alg` が RS256 でなければ断ります (`OidcLoginTests`)。
ロールの読み方 (`roles`・`groups`・`OIDC_ROLE_CLAIM` のパス) と、断るときの文は今のものを移し、今の `tests/oidc.test.ts` を同じ値で移して確かめます。
Duende の 2 つは、外の API を呼ぶためのトークンの更新と、デスクトップ・モバイルのアプリ向けです。OpenIddict は IdP も作れる大きな仕組みで、ログインするだけには大きすぎます。

#### QR の SVG

| 候補                          | ★     | 最新 (公開日)        | 最後のコミット | 開いている issue | ライセンス | 大きさ  | NuGet の DL |
| ----------------------------- | ----- | -------------------- | -------------- | ---------------- | ---------- | ------- | ----------- |
| QRCoder                       | 5,183 | 1.9.0 (2026-11-19)   | 2026-12-03     | 33               | MIT        | 1.05 MB | 105,074,150 |
| Net.Codecrete.QrCodeGenerator | 402   | 3.2.1 (2026-09-07)   | 2026-09-07     | 3                | MIT        | 465 KB  | 7,440,423   |
| ZXing.Net                     | 3,111 | 0.16.11 (2025-10-25) | 2026-11-01     | 77               | Apache-2.0 | 10.4 MB | 58,905,536  |
| 自前                          | -     | -                    | -              | -                | -          | 0       | -           |

**QRCoder を使います。** 依存が無く SVG を直接出せて、使う人がいちばん多く、保守も続いています。Net.Codecrete は小さく素直で、次の候補です。ZXing.Net は読み取りが主で、書き出すだけには大きすぎます。

#### HTML の sanitize

| 候補                              | ★     | 最新 (公開日)        | 最後のコミット | 開いている issue | ライセンス | 大きさ                     | NuGet の DL |
| --------------------------------- | ----- | -------------------- | -------------- | ---------------- | ---------- | -------------------------- | ----------- |
| HtmlSanitizer (mganss)            | 1,719 | 11.0.75 (2026-12-03) | 2026-12-03     | 16               | MIT        | 203 KB + AngleSharp 3.7 MB | 155,756,601 |
| AngleSharp だけ                   | 5,551 | 1.11.0 (2026-11-24)  | 2026-12-02     | 7                | MIT        | 3.7 MB                     | 391,052,110 |
| Meziantou.Framework.HtmlSanitizer | 922   | 3.1.25 (2026-12-03)  | 2026-12-04     | 15               | MIT        | 183 KB                     | 37,450      |
| Vereyon.Web.HtmlSanitizer         | 69    | 1.8.1 (2026-08-02)   | 2026-08-02     | 8                | MIT        | 58 KB                      | 1,968,448   |
| 今の richtext.ts を C# に移す     | -     | -                    | -              | -                | -          | 0                          | -           |

**今の sanitizer を C# に移します。** 許可するタグは 16 個、属性は `a` の `href` だけで、入力を 1 回だけ読んでタグと文字に分ける作りです。
DB に入っている説明は、この sanitizer が出した形のまま保存されています。同じ実装を移せば、書き換えの前後で出力が 1 文字も変わらず、今のテスト (消した跡からタグが組み上がらない、何度通しても同じ、など) をそのまま流せます。
HtmlSanitizer は許可リストの方式で信頼できますが、AngleSharp で HTML を組み直すので、属性の引用符や空白の出し方が今の出力と変わります。許可するものが今より増えたときは HtmlSanitizer に移します。

#### 説明のエディタ (ブラウザ)

ビルドの道具を使わずに `<script>` 1 本で配れるかも比べました。配る量は jsDelivr のファイルに gzip -9 をかけて測った値です。

| 候補                                 | ★      | 最新 (公開日)       | 最後のコミット | 開いている issue | ライセンス   | 配る量 (raw / gzip)      | ビルドなしで配れるか       | npm の週の DL |
| ------------------------------------ | ------ | ------------------- | -------------- | ---------------- | ------------ | ------------------------ | -------------------------- | ------------- |
| Tiptap (今使っている)                | 39,217 | 3.35.1 (2026-11-27) | 2026-12-04     | 988              | MIT          | 397 KB / 128 KB (esm.sh) | ESM だけで依存が多い       | 39,700,949    |
| Quill                                | 47,379 | 2.0.3 (2024-11-30)  | 2025-07-25     | 664              | BSD-3-Clause | 209 KB / 59 KB           | 配れる                     | 8,002,745     |
| Trix                                 | 20,019 | 2.1.19 (2026-05-09) | 2026-12-03     | 202              | MIT          | 208 KB / 52 KB           | 配れる                     | 800,095       |
| Lexical                              | 24,074 | 0.54.0 (2026-12-02) | 2026-12-04     | 557              | MIT          | 234 KB + 別パッケージ    | ESM だけでパッケージが多い | 9,567,892     |
| Squire                               | 4,930  | 2.4.11 (2026-11-10) | 2026-11-10     | 58               | MIT          | 60 KB / 19 KB            | 配れる (ボタンは自前)      | 75,749        |
| contenteditable + execCommand で自前 | -      | -                   | -              | -                | -            | 数 KB                    | 配れる                     | -             |

**contenteditable と execCommand で小さなエディタを自前で書きます。** 今の説明の HTML (`p`・`h2`・`h3`・`u` など) を読み込んで、そのままの形で書き戻せるからです。
Trix は段落を `div` と `br` で、見出しを `h1` で持ち、下線が無いので、今の説明を開いて保存するだけで中身の形が変わります。Quill は 2024-11 からリリースがありません。Tiptap と Lexical はビルドの道具か esm.sh が要ります。
execCommand は MDN で非推奨と書かれていますが、主なブラウザは全部動き、代わりの API はありません。ブラウザが出す `b`・`i`・`strike` は sanitizer が `strong`・`em`・`s` に寄せます。保存した HTML は必ずサーバで sanitize します。
execCommand が使えなくなったときは Squire (同じく contenteditable の上に作られていて、段落のタグを `p` に指定できる) に移します。

Blazor の部品として配られているエディタも比べました (2026-12-04)。「HTML を保つか」は、今の説明 (`p`・`h2`・`h3`・`u`・`ul`・`ol`・`blockquote`・`pre`・`hr`・`a`) を読み込んで、そのまま保存したときに同じ HTML が返るかです。

| 候補                                 | ★     | 最新 (公開日)        | Static SSR で動くか | HTML を保つか                                                     | ライセンス        |
| ------------------------------------ | ----- | -------------------- | ------------------- | ----------------------------------------------------------------- | ----------------- |
| Blazored.TextEditor (Quill を包む)   | 329   | 1.1.3 (非推奨と表示) | 動かない            | 保たない (`ul` が `ol[data-list=bullet]`、`pre` と `hr` が変わる) | MIT               |
| Radzen.Blazor の HtmlEditor          | 4,393 | 13.4.2 (2026-12-02)  | 動かない            | 一部 (書式を `span style` で付ける)                               | MIT               |
| MudExRichTextEditor (Quill を包む)   | 139   | 9.5.7                | 動かない            | 保たない                                                          | MIT               |
| Tizzani.MudBlazor.HtmlEditor (Quill) | 67    | 2.3.0 (2024-12-25)   | 動かない            | 保たない                                                          | MIT               |
| Spillgebees.Blazor.RichTextEditor    | 20    | 3.1.0                | 動かない            | 保たない                                                          | MIT               |
| TinyMCE.Blazor                       | 57    | 2.2.2                | 動かない            | 一部                                                              | 本体は GPL か商用 |
| Lumeo.Editor (Tiptap を包む)         | 24    | 5.17.0               | 動かない            | 一部 (`li` の中を `p` で包む)                                     | MIT               |
| Syncfusion・Telerik・DevExpress      | -     | -                    | 動かない            | 確かめていない                                                    | 商用              |

どれも Interactive Server か WebAssembly の部品で、全部の画面を Static SSR で描くこのアプリでは動きません。動かせたとしても、今の HTML をそのまま保てるものがありません。
このため上の結論のとおり、`wwwroot/js/editor.js` に contenteditable のエディタを書き、フォームの隠し欄に HTML を入れて送ります。

#### QR をカメラで読む (ブラウザ)

| 候補                                                       | ★     | 最新 (公開日)      | 最後のコミット | 開いている issue | ライセンス | 配る量 (raw / gzip)                  | npm の週の DL |
| ---------------------------------------------------------- | ----- | ------------------ | -------------- | ---------------- | ---------- | ------------------------------------ | ------------- |
| BarcodeDetector API (ブラウザに組み込み)                   | -     | -                  | -              | -                | -          | 0                                    | -             |
| zxing-wasm (読み取りだけの IIFE)                           | 304   | 3.1.8 (2026-11-24) | 2026-11-30     | 3                | MIT        | 39 KB / 13 KB + wasm 946 KB / 411 KB | 6,781,729     |
| barcode-detector (BarcodeDetector の polyfill、zxing-wasm) | 247   | 3.2.5 (2026-11-24) | 2026-11-24     | 1                | MIT        | 45 KB / 15 KB + wasm 946 KB          | 5,451,765     |
| qr-scanner                                                 | 2,904 | 1.4.2 (2022-11-23) | 2024-03-30     | 118              | MIT        | 16 KB / 6 KB + worker 44 KB / 10 KB  | 673,789       |
| jsQR                                                       | 4,052 | 1.4.0 (2021-04-24) | 2026-05-15     | 98               | Apache-2.0 | 257 KB / 57 KB                       | 8,043,704     |
| html5-qrcode (今使っている)                                | 6,256 | 2.3.8 (2023-04-15) | 2026-11-28     | 459              | Apache-2.0 | 375 KB / 108 KB                      | 2,043,243     |
| @zxing/browser                                             | 320   | 0.2.1 (2026-07-06) | 2026-07-06     | 56               | MIT        | 441 KB / 111 KB + 362 KB             | 2,270,039     |

**BarcodeDetector を使い、無い端末では zxing-wasm を Web Worker で動かします。** 同じ作りを todoroku (Forgejo の doa/todoroku、`src/lib/qr-worker.ts`) で使っていて、そちらに合わせます。
BarcodeDetector は Android の Chrome では使えますが、iOS の Safari では既定で無効、Firefox には無く、Windows と Linux の Chrome にもありません (MDN の browser-compat-data、2026-12-04)。受付のスマホは iOS のことが多いので、代わりの読み取りは外せません。
`BarcodeDetector.detect` が 1 回でも例外を出したら、その画面ではずっと zxing-wasm に切り替えます。読み取りは Worker の中で動かすので、カメラの映像の表示が止まりません。
barcode-detector の polyfill は中身が同じ zxing-wasm で、標準の API の形に包む層のぶんだけ大きくなるので使いません (持ち主の判断、2026-12-04)。
qr-scanner は小さいものの 2022 年からリリースが無く、jsQR は 2021 年で止まっています。html5-qrcode と @zxing/browser は大きく、html5-qrcode は 2023 年からリリースがありません。
zxing-wasm の JS (`dist/iife/reader/index.js`) と wasm (`dist/reader/zxing_reader.wasm`) は自分のサーバから配ります (外の CDN に頼らない)。`prepareZXingModule` の `locateFile` で wasm の URL を自分のサーバに向けます。スタッフの画面でだけ、BarcodeDetector が無いときに読み込みます。

#### 減らした依存と残した依存

**標準のライブラリか短い自前のコードで足りるものは使いません。** 残したのは、標準に無く、自前にすると長くなるものだけです。

| 依存                                              | 扱い     | 理由                                                                                         |
| ------------------------------------------------- | -------- | -------------------------------------------------------------------------------------------- |
| Microsoft.Data.Sqlite                             | 残した   | SQLite は .NET に入っていない                                                                |
| Dapper                                            | 外した   | 使うのは引数・`IN`・行を型に詰める 3 つだけ。`Data/Sql.cs` (100 行ほど) で足りる             |
| Stripe.net                                        | 足した   | Webhook の署名の確認だけ。API の呼び出しは HttpClient で自前                                 |
| MailKit                                           | 使わない | 1 つのリレーへの送信だけ。今の smtp.ts を移した (TLS の扱いは見直した)                       |
| Microsoft.AspNetCore.Authentication.OpenIdConnect | 足した   | ログインのプロトコルは公式に任せる。控えは今の DB の形のまま                                 |
| HtmlSanitizer                                     | 使わない | 出力を今と 1 文字も変えないため、今の sanitizer を移した                                     |
| QRCoder                                           | 残した   | QR の符号化 (誤り訂正・マスクの選び方) は自前にすると長い                                    |
| Blazor のエディタの部品                           | 使わない | Static SSR で動かず、今の HTML を保たない (上の表)                                           |
| Tiptap (JS)                                       | 外す     | contenteditable の自前のエディタにする                                                       |
| html5-qrcode (JS)                                 | 外す     | BarcodeDetector と zxing-wasm にする                                                         |
| zxing-wasm (JS)                                   | 足す     | BarcodeDetector の無い端末 (iOS の Safari など) で QR を読むため。自前にできる大きさではない |
| Blades (Pico の CSS)                              | 外す     | 使う部品だけを `wwwroot/app.css` に書く                                                      |
| qrcode・stripe・その他の npm の実行時の依存       | 外す     | .NET の側に移した                                                                            |
| TUnit・Playwright・@axe-core/playwright           | 残した   | テストだけで使う。配るイメージには入らない                                                   |

## 画面の組み直し

**denpa の design.md の決まり (フラット、強調は面の塗りでなく階層で、地・件の面・操作の層の 3 層) に合わせ、同じことを 2 か所で見せている所をまとめます。** URL は変えません。

### 客の画面

| 画面                                               | 今                                                                       | 組み直したあと                                                                                         | 理由                                                                                         |
| -------------------------------------------------- | ------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------- |
| トップ (`/`)                                       | 紺のバナーと絵、特長の 4 枚のカード、商品、購入の流れ 3 段、よくある質問 | 店の名前と一言の下に、すぐ商品を並べる。購入の流れとよくある質問は商品の下に 1 つの節でまとめる        | 客が来る目的は商品。今は商品が 2 画面目にある。特長のカードと流れは同じことを 2 回言っている |
| ヘッダー                                           | 商品一覧・お店について・特定商取引法に基づく表記                         | 商品一覧・お店について。特定商取引法に基づく表記は足元へ                                               | 法の表記は毎回押すものではない。スマホでヘッダーが 2 行にならない                            |
| 足元                                               | 紺の帯に店の名前と一言、案内の列                                         | 地の色のまま、区切りの線の下にリンクを 1 行で並べる                                                    | 紺の塗りは design.md の「強調は塗りでなく階層」に合わない                                    |
| 商品カード                                         | 種類ごとの色のグラデーションとアイコン、「詳しく見る →」                 | 画像が無ければ地の色の面にアイコンだけ。カード全体がリンク                                             | 色の面で種類を分ける必要は無く、種類はラベルで示している。押せる所を 1 つにする              |
| 商品ページ (`/items/<slug>`)                       | 画像・説明・数量・ボタンの並び                                           | 同じ並び。数量の欄と「購入」ボタンを件の面にまとめ、当日払いの予約は「当日払いで予約」を開いた所に出す | 操作をまとめて、どこで決めるかを 1 か所にする                                                |
| 注文ページ・購入のあと・特定商取引法・お店について | 今の中身                                                                 | 中身は同じ。色と余白を design.md の値に                                                                | -                                                                                            |

トップの紺のバナーの絵と特長のカードを外すことは、持ち主が了承しています (2026-12-04)。
色はテーマの切り替えを持たず、端末の設定 (`prefers-color-scheme`) で明るい・暗いを選びます。今の SvelteKit のアプリと同じです。

### スタッフの画面

| 画面                                                         | 今                             | 組み直したあと                                                                        | 理由                                   |
| ------------------------------------------------------------ | ------------------------------ | ------------------------------------------------------------------------------------- | -------------------------------------- |
| 共通                                                         | 各画面に「← 戻る」のリンク     | 上にスタッフの画面の並び (受け取り・入場・当日販売・QR を読む) を置き、今いる所に下線 | 戻ってから選び直す手間をなくす         |
| スタッフのトップ (`/staff`)                                  | メニューのカードと、番号の入力 | 番号の入力と「QR を読む」を先頭に置き、下に待っている件数を出す                       | 受付でいちばん多い操作は番号を開くこと |
| 受け取り・入場の一覧 (`/staff/list`)                         | 表                             | 件の面の並び。1 件に名前・番号・中身・状態                                            | スマホで横に流れる表を読まずに済む     |
| 注文 (`/staff/o/<code>`)・当日販売・QR を読む・Square の戻り | 今の中身                       | 中身は同じ。記録するボタンを画面の下に固定                                            | 片手で押せる所に置く                   |

### 管理の画面

| 画面                         | 今                         | 組み直したあと                                                                                   | 理由                                                       |
| ---------------------------- | -------------------------- | ------------------------------------------------------------------------------------------------ | ---------------------------------------------------------- |
| 共通                         | 各画面に「← 戻る」のリンク | 上に管理の画面の並び (商品・注文・お店の設定) を置き、今いる所に下線。スタッフの画面へのリンクも | 画面どうしの行き来を 1 回で済ませる                        |
| 商品の一覧 (`/admin`)        | 表と、作るフォーム         | 件の面の並び (画像・名前・種類・価格・公開)。作るフォームは「商品を作る」を開いた所に出す        | 一覧を先に見せる。作るのはたまに                           |
| 注文の一覧 (`/admin/orders`) | 表                         | 件の面の並び。入金待ちを先頭の節に分ける                                                         | 横に長い表をスマホで読まずに済む。入金待ちは見落とすと困る |
| 商品の編集・お店の設定       | 1 枚の長いフォーム         | 節ごとに見出しを付け、保存ボタンは下に固定                                                       | どこを直しているかを見失わない                             |

消す機能はありません。e2e の見つけ方 (`tr` で行を探す所など) は、組み直しに合わせて直します。

## テスト

- 単体のテストは `tests/Noren.Tests` (TUnit)。今の `tests/*.test.ts` を同じ名前と同じ値で移す
- e2e は今の `e2e/*.spec.ts` (Playwright) をそのまま受け入れのテストに使う。`e2e/serve.ts` の偽の IdP・Stripe・SMTP も同じものを使い、起動するアプリだけを .NET に替える
  - `NOREN_APP=dotnet` を付けると、`e2e/serve.ts` が `dotnet run --project src/Noren` を起動する。3 本目から `bun run test:e2e` は全部のテストを .NET のアプリに向けて流す (SvelteKit のアプリには向けない。ボタンの名前などを書き方の決まりに合わせて変えたため)
  - e2e の Chromium には BarcodeDetector もカメラも無いので、`e2e/scan.spec.ts` は注文ページの QR を絵にして、scan.js が使う Worker (zxing-wasm と、自分のサーバから配る wasm) に直接読ませる
- 画面を組み直した所だけ、e2e の見つけ方を直す。確かめる中身 (メールの件名と本文、状態の移り方、返す状態コード) は変えない
- `e2e/screens.spec.ts` が画面ごとに広い画面 (明るい・暗い) とスマホの幅で写しを撮る。書き換えの前後で見比べる
- ビルドとテストは wslc のコンテナか CI で流す (手元に .NET の SDK を入れない)

```sh
wslc run --rm -v "$PWD:/w" -w /w mcr.microsoft.com/dotnet/sdk:11.0 \
  sh -c "dotnet build Noren.slnx && dotnet run --project tests/Noren.Tests"
```

## イメージ

`Dockerfile` が .NET のアプリのイメージです (3 本目までは `Dockerfile.dotnet` として SvelteKit のアプリの `Dockerfile` と並べ、4 本目で SvelteKit のアプリを消して名前を戻した)。

main に入るたびに `.github/workflows/docker-publish.yml` が組み、`ghcr.io/5ym/noren` に `latest` とコミットの sha のタグで置きます (docs・tests・.github などイメージに関わらない変更では組みません。手で組むときは Actions の workflow_dispatch)。

- ビルドは `mcr.microsoft.com/dotnet/sdk:11.0.100-resolute`、配信は `mcr.microsoft.com/dotnet/aspnet:11.0.0-resolute-chiseled` (シェルもパッケージマネージャも無い)
- uid 1000:1000 で動かす。ポート 3000、`DB_PATH=/usr/src/app/data/noren.db`、`PRODUCTS_DIR=/usr/src/app/files`、ボリューム `/usr/src/app/data` と `/usr/src/app/files` は今のイメージと同じ。DB とファイルはそのまま引き継げる
- zxing-wasm の JS と wasm は、ビルド (`Noren.csproj` の `FetchZxingWasm`) が npm の tarball から取って integrity を確かめ、出力の `zxing/` (`/usr/src/app/zxing`) に置いて `/vendor/zxing/` で配る (4 本目までは bun のステージで node_modules から取っていた)
- フォームの改ざん防止 (antiforgery) の鍵は、DB と同じフォルダの `keys/` に置く (`/usr/src/app/data/keys`)。メモリだけだと、入れ替えのたびに開いていた画面のフォームが 400 になる
- SvelteKit のアプリのイメージで使っていた `BODY_SIZE_LIMIT`・`CONNECTION_IDLE_TIMEOUT`・`PROTOCOL_HEADER`・`ORIGIN` は、.NET のアプリでは読まない。本文の大きさは縛らず (Webhook だけ 1 MB)、https は前段の `X-Forwarded-Proto` で知る
- `PUBLIC_URL` は必須。空なら起動しない (空で動かせるのは `ASPNETCORE_ENVIRONMENT=Development` だけ)。メールのリンク・OIDC の戻り先・フォームの Origin の確認はこの値で組み、Host ヘッダには頼らない (AllowedHosts も使わない)

## 進め方

PR を分けて進めます。どの PR も CI が通ってからマージします。

1. この計画、.NET の土台 (DB・商品・注文・店の設定・sanitizer) と TUnit のテスト、CI
2. 客の画面 (トップ・商品ページ・注文ページ・購入のあと・お店について・特定商取引法) と、決済・Webhook・メール・ダウンロード
3. スタッフと管理の画面、ログイン。e2e・Dockerfile・CI を .NET に切り替える
4. SvelteKit のコードを消す。Renovate を NuGet に合わせる
5. Bun・Node・TypeScript を外す。e2e を C# (Playwright for .NET と TUnit、`tests/Noren.E2E`) に移し、整形は `dotnet format`、zxing-wasm はビルドが npm の tarball から取る (README の「zxing-wasm」)

本番の入れ替え (gitops でイメージを替える) は、持ち主が決めてから行います。
