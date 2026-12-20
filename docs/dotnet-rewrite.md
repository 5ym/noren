# .NET への書き換え (記録)

SvelteKit + Bun のアプリを .NET 11 (ASP.NET Core) に書き換えました (2026-12-05 に完了。SvelteKit のコードは消しました)。画面は Blazor の静的 SSR で書き、Native AOT のために RazorSlices へ移しました (2026-12-10)。
ここには今も効く判断だけを残します。比べた候補の表 (2026-12-04 の値) と進め方は、このファイルの git の履歴にあります。

## 変えないもの

前のアプリの店を、データを移さずイメージの差し替えだけで入れ替えられるようにしました。今後も変えません。

- 客に送ったリンク (`/orders/<token>`・`/dl/<token>/<slug>/<file>`)、QR の `/staff/o/<code>`、IdP の戻り先 `/login/callback`、Webhook の `/api/stripe/webhook`
- ファイルの置き場 (`PRODUCTS_DIR/<slug>/files/`・`PRODUCTS_DIR/<slug>/images/NN.ext`)、`setting` の値の形 (リンクは `[{"label":…,"href":…}]` の JSON)、ログインのクッキー `noren_session`
- 環境変数の名前、コンテナの uid (1000:1000)・ポート 3000・ボリュームの場所 (`/usr/src/app/data`、`/usr/src/app/files`)

前のイメージの `BODY_SIZE_LIMIT`・`CONNECTION_IDLE_TIMEOUT`・`PROTOCOL_HEADER`・`ORIGIN` は読みません。

## 画面は全部サーバで描く

画面は `Slices/` の .cshtml (RazorSlices)。前の Blazor の Interactive Server・WebAssembly・Auto は使っていませんでした。Blazor の静的 SSR の決まり (フォームの名前 `_handler`・改ざん防止のトークン・転送は 302・`NotFound()` は 404) は `Slices/PageRunner.cs` が同じ答えで受け持ちます。要素の頭と尻の空白を落とすこと (`HtmlWhitespace`) と、真偽の属性を `checked=""` で書くこと (`PageSlice`) も Blazor に合わせています。

- 客はメールのリンクを会場の弱い回線のスマホで開く。Interactive Server の常時の接続は切れると画面が止まり、WebAssembly は最初に数 MB を読む
- スタッフと管理の操作はフォームの送信 1 回で済む。接続ごとの状態を持たないので、プロセスの入れ替えで画面が切れない
- JS が要る所 (エディタ・アップロードの進み具合・画像の切り替え・QR の読み取り・当日販売の合計) だけを `Scripts/*.ts` で足し、JS が無くてもフォームとして動く形にする

## 依存

標準のライブラリか短い自前のコードで足りるものは使いません。

| 依存                                                    | 扱い       | 理由                                                                                                                                                                                                                                                                           |
| ------------------------------------------------------- | ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| RazorSlices                                             | 使う       | 画面のテンプレート。Blazor は Native AOT に対応しない (dotnet/aspnetcore#51598)。.cshtml をビルドのときにクラスにし、反射が要らない。比べた候補 (Scriban・Fluid・HtmlTags・素の C#) は 5ym/noren#199                                                                           |
| Microsoft.Data.Sqlite                                   | 使う       | SQLite は .NET に入っていない。読み書きは `Data/Sql.cs` (100 行ほど) で足り、Dapper・EF Core は使わない                                                                                                                                                                        |
| Stripe.net                                              | 使わない   | Native AOT に対応しない (Newtonsoft.Json に依る。stripe/stripe-dotnet#2967)。Webhook の署名は `Services/StripeSignature.cs` (Stripe の手順と Stripe.net の確かめ方を写した 50 行ほど)。API の呼び出しは数個なので HttpClient で自前 (e2e の偽の Stripe もそれだけ真似ればよい) |
| Microsoft.AspNetCore.Authentication.OpenIdConnect       | 使う       | ログインのプロトコルは公式に任せる。控えは DB の `session` に持つ                                                                                                                                                                                                              |
| QRCoder                                                 | 使う       | QR の符号化は自前にすると長い                                                                                                                                                                                                                                                  |
| MailKit                                                 | 使わない   | 1 つのリレーへ 1 通ずつ送るだけなので `Services/Smtp.cs` で自前                                                                                                                                                                                                                |
| HtmlSanitizer                                           | 使わない   | DB の説明は自前の sanitizer の出力の形。同じものを移して出力を 1 文字も変えない。許可するものが増えたら移す                                                                                                                                                                    |
| 説明のエディタ (Tiptap・Quill・Trix・Blazor の部品など) | 使わない   | contenteditable と execCommand の自前。今の HTML (`p`・`h2`・`u` など) をそのまま保てる。Blazor の部品はどれも Static SSR で動かない。execCommand が使えなくなったら Squire に移す                                                                                             |
| zxing-wasm                                              | 使う       | BarcodeDetector は iOS の Safari・Firefox・デスクトップの Chrome に無い。無い端末だけ zxing-wasm を Worker で動かし、自分のサーバから配る。polyfill (barcode-detector) は同じ中身に層を足すだけなので使わない                                                                  |
| MSTest・Playwright for .NET・Deque.AxeCore.Playwright   | テストだけ | 配るイメージには入らない                                                                                                                                                                                                                                                       |

ICU は使いません (`InvariantGlobalization`。日付は日本時間に固定して自前で書式を組む)。publish は Native AOT で、AOT とトリムの警告は 0 (ビルドでも解析が効き、警告はエラーになる)。数字は 5ym/noren#200。

## 見た目と文章

見た目は [denpa の design.md](https://github.com/danything/denpa/blob/main/docs/design.md) (フラット、強調は塗りでなく階層、地・件の面・操作の層の 3 層)、
文章は [denpa の writing.md](https://github.com/danything/denpa/blob/main/docs/writing.md) の決まりにそろえます。
明暗は端末の設定 (`prefers-color-scheme`) で選び、切り替えは持ちません。
