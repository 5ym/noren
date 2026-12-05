# noren / 暖簾

暖簾。商品を並べて売り、ダウンロード商品はメールで届け、グッズとチケットは会場で QR を見せて受け取ってもらう、小さな店と催しのためのアプリ。

QR の入場受付と物販(事前購入・当日販売・受け取り)を回していた **mogiri** と、
Stripe Checkout で払うとファイルがメールで届くダウンロード販売の **noren** を 1 つにしたもの。
土台は noren(商品の管理画面・Checkout・メール)で、mogiri の入場受付・受け取り・当日販売をその上に載せた。

- 客はアカウントを作らない。Stripe Checkout で払う(メールアドレスは Stripe が聞く)と、
  **注文ページのリンク**(`/orders/<token>`)がメールで届く。ページには受け取り・入場用の QR と、ダウンロードのリンクが出る
- 管理者とスタッフは OIDC でログインする。パスワードは持たない
- ASP.NET Core (.NET 11) の Blazor の静的 SSR。画面はサーバで組み、JS は QR の読み取りと管理画面の編集などの小さなものだけ

## 技術スタック

| 領域         | 使用技術                                                                                    |
| ------------ | ------------------------------------------------------------------------------------------- |
| ランタイム   | .NET 11 (ASP.NET Core)。イメージは chiseled の `aspnet`(シェル無し)                         |
| 画面         | Blazor の静的 SSR(Razor コンポーネント)と素の CSS。明暗は OS に合わせる                     |
| 画面の JS     | TypeScript(`src/Noren/Scripts`)。ビルドが TypeScript 7 の tsc(Go。Node は使わない)で型を確かめて書き出す |
| データベース | SQLite(Microsoft.Data.Sqlite、素の SQL の薄い層 `src/Noren/Data/Sql.cs`)                    |
| 商品説明     | contenteditable の小さなエディタ(保存時にサーバで許可したタグだけに落とす)                  |
| 決済         | Stripe Checkout(オンライン。Webhook の署名は Stripe.net)、現金・Square POS(会場)            |
| メール       | SMTP(自前のクライアント `src/Noren/Services/Smtp.cs`)                                       |
| ログイン     | OIDC(認可コード + PKCE。Microsoft.AspNetCore.Authentication.OpenIdConnect)                  |
| QR           | 生成はサーバで SVG(QRCoder)、読み取りは BarcodeDetector と zxing-wasm(ビルドが npm から取る) |
| テスト       | TUnit(単体)、Playwright for .NET と Deque.AxeCore.Playwright(e2e、TUnit で回す)             |
| Lint/Format  | C# は `dotnet format`(整形と analyzer)、TypeScript と CSS は Biome(Rust。Node は使わない)。CI は直さずに確かめる |

## 商品の種類

商品は 1 つの一覧と 1 つの管理画面で扱い、作るときに種類を選ぶ(あとから変えられない)。

| 種類             | 届け方                                                                                          | 種類だけの項目                                 |
| ---------------- | ----------------------------------------------------------------------------------------------- | ---------------------------------------------- |
| ダウンロード商品 | 払うとファイルを添付したメール(合計 20MB まで)と、30 日有効なリンク `/dl/<token>/<slug>/<file>` | 送るファイル、Windows 専用の札                 |
| 会場で受け取り   | 注文ページの QR を会場でスタッフが読み、受け渡しを記録する                                      | 種類(サイズ・色など)、当日払いの予約を受けるか |
| 入場チケット     | 注文ページの QR を受付でスタッフが読み、入場を記録する                                          | 種類(一般・学生など)、当日払いの予約を受けるか |

- 共通: 名前・価格・通常価格(高いときだけ取り消し線と %OFF)・説明(見出し・太字・リンクなどの書式つき)・画像(12 枚まで、1 枚目が代表、並べ替え)・公開/非公開・並び順
- 種類(variant)がある商品は、種類ごとに数量を選ぶ。価格は商品で 1 つ(値段の違うものは別の商品にする)
- 価格が 0 の商品は Checkout を通さず、メールアドレスとお名前で「申し込む」
- 「当日払いの予約を受ける」を付けた物販・チケットは、Checkout の代わりに「当日払いで予約する」も選べる。
  会場で現金を受けたときに支払い済みになる
- 予約と申し込みはログイン無しで受けるので、同じメールアドレスからは 1 時間に 5 件までにしてある
- カートは無い。客は 1 回に 1 つの商品を(種類ごとの数量で)買う。会場の当日販売はまとめて売れる
- 最初の起動で商品が 1 つも無ければ、種類ごとの見本を 1 つずつ入れる(`SAMPLE_PRODUCTS=false` で入れない)

## 画面

| 道                                       | 誰が     | 何を                                                                     |
| ---------------------------------------- | -------- | ------------------------------------------------------------------------ |
| `/`、`/items/<slug>`                     | 客       | 商品一覧と商品ページ。数量を選んで「購入する」「当日払いで予約する」     |
| `/thanks`                                | 客       | Checkout から戻る先。注文ページへ進める                                  |
| `/orders/<token>`                        | 客       | 注文ページ(メールのリンク)。受け取り・入場の QR と番号、ダウンロード     |
| `/about`、`/tokushoho`                   | 客       | お店について・特定商取引法に基づく表記(中身は管理画面の「お店の設定」)   |
| `/admin`、`/admin/<slug>`                | 管理者   | 商品の一覧と、公開ページと同じ並びのまま書き換える編集画面               |
| `/admin/orders`                          | 管理者   | 全部の注文(オンライン・会場)。入金待ちがあれば `/admin` に札が出る       |
| `/admin/settings`                        | 管理者   | 店の名前・問い合わせ先・リンク・お店についての本文・特定商取引法の表記   |
| `/staff`                                 | スタッフ | スタッフのメニュー                                                       |
| `/staff/scan`                            | スタッフ | カメラで QR を読む。読めないときは 12 文字の番号を打つ                   |
| `/staff/o/<code>`                        | スタッフ | QR の中身。注文を見て受け取り・入場を記録、当日払いは代金を受けて記録    |
| `/staff/list?kind=goods`、`?kind=ticket` | スタッフ | 受け取り待ち・入場前の一覧(当日払いの未払いの合計つき)と、最近の受け渡し |
| `/staff/sell`、`/staff/square`           | スタッフ | 当日販売。現金で記録するか、Square POS で会計して戻る                    |
| `/api/stripe/webhook`、`/api/health`     | 機械     | Stripe の Webhook、死活確認                                              |

QR の中身は `<origin>/staff/o/<code>` の URL。スタッフの端末なら、カメラの QR リーダーで読んでも同じ画面が開く。
`code` は読み違えやすい文字(0 O 1 I l)を除いた 12 文字で、客が口で伝えることもできる。

## 注文の流れ

1. 商品ページの「購入する」で、注文を「決済前」で記録してから Stripe Checkout の Session を作って飛ばす。
   明細と値段はこちらの DB が持ち、Session の metadata には注文の番号だけを入れる
2. Stripe の Webhook が `/api/stripe/webhook` に届く。署名を確かめ、支払い済みなら注文を進めて
   **客に注文のメール**(ダウンロード商品は添付つき、注文ページのリンクつき)と**店に控え**を送る
3. コンビニ・銀行振込は `completed` が未払いで来るので「入金待ち」で記録だけし、
   `async_payment_succeeded` でメールを送る。`async_payment_failed` / `expired` は「未入金で終了」「失効」にする
   (Stripe 側で期限が切れるので、こちらから取り消す操作は無い)。決済画面を開いただけで閉じた注文は一覧に出さない
   返金・不審請求・入金は Stripe のダッシュボードで扱う (管理画面の注文から開ける)。全額を返すと `charge.refunded` で「返金済み」にし、ダウンロードと受け渡しを止める
   (状態は Stripe から取り直す。返金が失敗したら `refund.updated` で戻す)
4. メールが送れなければ 500 を返し、Stripe の再送(最長 3 日)で送り直す。同じ Session が二度来てもメールは 1 回
5. 会場では、スタッフが QR を読んで受け取り・入場を記録する。2 台で同時に読んでも記録は 1 回(先に通ったほう)。
   読み違えたら取り消せる
6. 注文・入金待ち・メールの失敗を chat の incoming webhook に流す(`NOTIFY_WEBHOOK_URL`、無ければ黙る)

当日払いの予約と無料の申し込みは、Stripe を通さずに 1 で連絡先を聞き、そのまま注文ページへ進む(メールも送る)。
当日販売の現金は、記録した時点で支払い済み・受け渡し済み。Square は「会計待ち」で記録して Square POS を開き、
会計が済んで `/staff/square` に戻ってきたときに支払い済み・受け渡し済みにする。

## 管理者とスタッフのログイン(OIDC)

ライブラリは使わず、[`oidc.ts`](src/lib/server/oidc.ts) が discovery・authorize・token・jwks を素の fetch と WebCrypto で話す。
id_token は署名(RS256)・発行元・宛先・期限・nonce まで確かめる。誰を通すかは id_token のロールで決める。

| ロール(既定の値) | 環境変数          | 開ける画面                         |
| ---------------- | ----------------- | ---------------------------------- |
| `admin`          | `OIDC_ADMIN_ROLE` | `/admin` と `/staff`               |
| `staff`          | `OIDC_STAFF_ROLE` | `/staff`(受け取り・入場・当日販売) |

- ロールは既定で `roles` と `groups` の claim から読む。Keycloak の `realm_access.roles` のように別の場所にあるなら
  `OIDC_ROLE_CLAIM` に点でつないで書く。どちらのロールも無い人はログインで断る
- IdP に登録する戻り先は `<origin>/login/callback`。`OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET`
  が揃わないと `/admin` と `/staff` は 404
- ログインの控えは DB に持つ(7 日)。ロールはログインしたときのものなので、外したら一度ログアウトさせる

IdP ごとの設定は [docs/deploy.md](docs/deploy.md)。

## 環境変数

[`.env.example`](.env.example) に全部ある。`PUBLIC_URL` のほかはどれも空で起動でき、その機能だけが止まる(起動時のログに出る)。

| 変数                                                      | 中身                                                                                                                                                                                                                                                                                          |
| --------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `PUBLIC_URL`                                              | メールのリンク・Stripe の戻り先・QR と OIDC の戻り先に書く origin (パスは付けない。サブパスの下では動かせない)。**本番では必ず入れる**(.NET のアプリは Development 以外で空なら起動しない。空ならリクエストの Host から作るので、Host を偽られると他人宛のメールに別のドメインのリンクが載る) |
| `DB_PATH`                                                 | SQLite のファイル(既定 `data/noren.db`)                                                                                                                                                                                                                                                       |
| `PRODUCTS_DIR`                                            | 商品の画像と送るファイルの置き場(既定 `data/products`)                                                                                                                                                                                                                                        |
| `SAMPLE_PRODUCTS`                                         | `false` なら最初の起動で見本の商品を入れない                                                                                                                                                                                                                                                  |
| `STRIPE_SECRET_KEY` / `STRIPE_WEBHOOK_SECRET`             | Stripe のシークレットキーと Webhook の署名の鍵                                                                                                                                                                                                                                                |
| `STRIPE_API_URL`                                          | Stripe の API の向き先を変える(stripe-mock や e2e の偽 Stripe。本番では入れない)                                                                                                                                                                                                              |
| `SMTP_HOST` / `SMTP_PORT` / `SMTP_USER` / `SMTP_PASSWORD` | 送信用の SMTP。587 は STARTTLS、465 は最初から TLS。`SMTP_HOST` が空なら送らずログに出す                                                                                                                                                                                                      |
| `SMTP_STARTTLS`                                           | `false` で STARTTLS をしない(手元の捕まえ用サーバ向け)                                                                                                                                                                                                                                        |
| `MAIL_FROM` / `SHOP_MAIL_TO`                              | 差出人と、注文の控えの宛先。空なら「お店の設定」の問い合わせ先                                                                                                                                                                                                                                |
| `OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET`   | 管理者・スタッフのログイン                                                                                                                                                                                                                                                                    |
| `OIDC_ADMIN_ROLE` / `OIDC_STAFF_ROLE` / `OIDC_ROLE_CLAIM` | ロールの値と、ロールを読む claim                                                                                                                                                                                                                                                              |
| `OIDC_SCOPE`                                              | 既定 `openid profile`                                                                                                                                                                                                                                                                         |
| `SQUARE_APPLICATION_ID` / `SQUARE_CALLBACK_URL`           | 当日販売の Square POS。戻り先の既定は `<origin>/staff/square`                                                                                                                                                                                                                                 |
| `NOTIFY_WEBHOOK_URL`                                      | Mattermost / Slack の incoming webhook                                                                                                                                                                                                                                                        |
| `PORT` / `HOST`                                           | 待つポート(既定 3000)と住所(既定 `0.0.0.0`)                                                                                                                                                                                                                                                   |
| `ZXING_DIR`                                               | zxing-wasm の JS と wasm の置き場。既定はアプリの横の `zxing/`(ビルドが置く。下の「zxing-wasm」)                                                                                                                                                                                              |
| `ASPNETCORE_ENVIRONMENT`                                  | `Development` のときだけ `PUBLIC_URL` が空でも起動する(手元用)                                                                                                                                                                                                                                |

店の名前・問い合わせ先・運営者・リンク・お店についての本文・特定商取引法の表記は、環境変数ではなく
管理画面の「お店の設定」で書く(DB の `setting` に入る)。何も書かないうちは見本の文が出る。

## 開発

.NET 11 の SDK だけを使う(Node や Bun は要らない)。

```shell
cp .env.example .env            # 使うものだけ埋める (dotnet run は .env を読まないので、シェルで export する)
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Noren   # http://localhost:3000
```

- 最初のビルドで、QR の読み取りに配る zxing-wasm の JS と wasm を npm の tarball から取る(下の「zxing-wasm」)
- 最初のビルドで、画面のスクリプトを書き出す TypeScript の tsc を npm の tarball から取る(下の「画面のスクリプト (TypeScript)」)

- Stripe の Webhook を手元に届けるには `stripe listen --forward-to localhost:3000/api/stripe/webhook`
  (表示される `whsec_…` を `STRIPE_WEBHOOK_SECRET` に)
- `SMTP_HOST` が空ならメールは送らず、内容を標準出力に出す
- データベースのテーブルは起動時に作る([`Db.cs`](src/Noren/Data/Db.cs))。マイグレーションの手順は無い

| コマンド                                                                  | 内容                                                     |
| ------------------------------------------------------------------------- | -------------------------------------------------------- |
| `dotnet build Noren.slnx`                                                 | アプリと 2 つのテストをビルド(警告もエラー)              |
| `dotnet run --project tests/Noren.Tests`                                  | 単体テスト(TUnit)                                        |
| `pwsh tests/Noren.E2E/bin/Debug/net11.0/playwright.ps1 install chromium` | e2e のブラウザを入れる(ビルドの後に 1 回。Linux の CI は `--with-deps` も) |
| `dotnet run --project tests/Noren.E2E`                                    | e2e(Playwright for .NET と TUnit)                        |
| `dotnet format Noren.slnx --verify-no-changes`                            | 整形と analyzer の確認(CI と同じ。直すときは `--verify-no-changes` を外す) |
| `dotnet msbuild src/Noren/Noren.csproj -t:BiomeCheck`               | TypeScript と CSS の lint と整形の確認(Biome。CI と同じ)                   |
| `dotnet msbuild src/Noren/Noren.csproj -t:BiomeFix`                 | 直せるものを直して書き戻す(Biome の `check --write`)                       |

### zxing-wasm

QR の読み取り(BarcodeDetector の無い端末)に使う [zxing-wasm](https://github.com/Sec-ant/zxing-wasm) の JS と wasm は、
外の CDN に頼らず自分で `/vendor/zxing/` から配る。ビルド(`src/Noren/Noren.csproj` の `FetchZxingWasm`)が
npm の tarball を 1 回だけ取り、`ZxingWasmIntegrity`(npm の `dist.integrity` と同じ sha512)と合うのを確かめてから、
2 つのファイルだけを出力の `zxing/` に置く(手元・CI・Docker のどれも同じ)。合わなければビルドが落ちる。

版は Renovate が上げる(`renovate.json` の `customManagers`)。integrity は Renovate では書き換えられないので、
版上げの PR は CI のビルドで落ちる。そのときは:

1. CI のエラーに出る「取れたもの」の `sha512-…` と、npm の `https://registry.npmjs.org/zxing-wasm/<版>` の `dist.integrity` が同じなのを確かめる
2. 同じなら `ZxingWasmIntegrity` をその値にして、PR の枝に push する

zxing-wasm の PR は、ほかの依存の自動マージを巻き込まないよう別の PR になり、自動ではマージしない。

### 画面のスクリプト (TypeScript)

画面の JS(QR の読み取り・管理画面のエディタやアップロードなど)は `src/Noren/Scripts/*.ts` に TypeScript で書く。
ビルド(`src/Noren/Noren.csproj` の `CompileTypeScript`)が TypeScript 7 の `tsc` で型を確かめ、`src/Noren/wwwroot/js/` に書き出す
(書き出したものは git に入れない)。型が合わなければ JS を書き出さずにビルドが落ちる。

- 設定は `Scripts/tsconfig.json`(画面、ES module)と `Scripts/worker/tsconfig.json`(QR を読む Worker。`importScripts` を使うので普通のスクリプト)。
  どちらも `strict`・`noUncheckedIndexedAccess`・`exactOptionalPropertyTypes`
- 番号の形・URL の形・数量の上限などサーバ(C#)が決める値はスクリプトに写さず、Razor が `data-*` や属性で出したものを
  `Scripts/dom.ts` の `data()` で読む(C# の側だけが元になる)
- TypeScript 7 の `tsc` は Go で書かれた 1 つの実行ファイルなので Node も npm も要らない。npm の `typescript` が使う
  `@typescript/typescript-<OS>-<CPU>` の tarball(実行ファイルと `lib.*.d.ts`)を、今の OS と CPU の分だけ 1 回取り、
  `TypeScriptIntegrity*`(npm の `dist.integrity`)と合うのを確かめてから使う(`obj/typescript/` に置く)。
  用意してあるのは linux-x64・linux-arm64・win32-x64・win32-arm64・darwin-x64・darwin-arm64

#### TypeScript の版上げ

版(`TypeScriptVersion`)は Renovate が上げる。integrity は OS と CPU ごとに違い、Renovate では書き換えられないので、
版上げの PR は CI のビルドで落ちる。そのときは 6 つの `TypeScriptIntegrity*` を新しい版の値にして、PR の枝に push する。
値は npm の `https://registry.npmjs.org/@typescript/typescript-<OS>-<CPU>/<版>` の `dist.integrity`。

```shell
for p in linux-x64 linux-arm64 win32-x64 win32-arm64 darwin-x64 darwin-arm64; do
  echo "$p $(curl -s https://registry.npmjs.org/@typescript/typescript-$p/<版> | grep -o '"integrity":"[^"]*"')"
done
```

CI(linux-x64)のエラーに出る「取れたもの」の `sha512-…` が `linux-x64` の値と同じなのも確かめる。
TypeScript の PR も別の PR になり、自動ではマージしない。

### Lint と整形 (Biome)

TypeScript(`src/Noren/Scripts`)と CSS(`src/Noren/wwwroot/app.css`)の lint と整形は [Biome](https://biomejs.dev/)。
設定はリポジトリの直下の `biome.jsonc`(Prettier に近い形: 2 つの空白・80 桁・二重引用符。lint は recommended と `noExplicitAny` をエラー)。
C# は今までどおり `dotnet format`。

- `dotnet msbuild src/Noren/Noren.csproj -t:BiomeCheck` で確かめ(`biome ci`。CI もこれ)、`-t:BiomeFix` で直す(`biome check --write`)。
  ビルド(`dotnet build`)では動かさない
- Biome の CLI も Rust の 1 つの実行ファイルなので Node は要らない。npm の `@biomejs/cli-<OS>-<CPU>` の tarball を tsc と同じく
  今の OS と CPU の分だけ 1 回取り、`BiomeIntegrity*`(npm の `dist.integrity`)と合うのを確かめてから使う(`obj/biome/` に置く)。
  用意してあるのは tsc と同じ 6 つ
- エディタの拡張(VS Code の Biome など)は、この設定をそのまま読む

#### Biome の版上げ

版(`BiomeVersion`)は Renovate が上げる。TypeScript と同じく 6 つの `BiomeIntegrity*` を Renovate では書き換えられないので、
版上げの PR は CI で落ちる。そのときは npm の `https://registry.npmjs.org/@biomejs/cli-<OS>-<CPU>/<版>` の `dist.integrity` に書き換える。
`biome.jsonc` の `$schema` の版は Renovate が同じ PR で上げる。`-t:BiomeCheck` で新しい規則に引っかかったものを直す(`biome migrate` が要ることもある)。

```shell
for p in linux-x64 linux-arm64 win32-x64 win32-arm64 darwin-x64 darwin-arm64; do
  echo "$p $(curl -s https://registry.npmjs.org/@biomejs/cli-$p/<版> | grep -o '"integrity":"[^"]*"')"
done
```

Biome の PR も別の PR になり、自動ではマージしない。

## 本番

イメージは main に入るたびに `ghcr.io/5ym/noren` に置かれる(タグは `latest` とコミットの sha)。

```shell
docker run -p 3000:3000 -e PUBLIC_URL=https://shop.example.com 
  -v noren-data:/usr/src/app/data -v noren-files:/usr/src/app/files ghcr.io/5ym/noren:latest
```

- `PUBLIC_URL` に公開の URL を入れる(必須)。メールのリンク・Stripe の戻り先・QR・OIDC の戻り先と、フォームの `Origin` の確認はこれで行い、`Host` ヘッダには頼らない
- TLS は前段(リバースプロキシ・Cloudflare Tunnel など)で終え、`X-Forwarded-Proto` を付けて渡す
- 本文の大きさは縛らない(管理画面から大きなファイルを送れる。Webhook だけ 1 MB)
- フォームの改ざん防止の鍵は `DB_PATH` と同じフォルダの `keys/` に置く。入れ替えても開いていた画面のフォームが通る
- バックアップするのは `DB_PATH` の SQLite(と `keys/`)と `PRODUCTS_DIR` の中身

### Docker

```shell
docker compose up --build   # http://localhost:3000(.env があれば読む)
```

実行イメージは chiseled の ASP.NET Core(シェル無し)で、uid 1000:1000 で動く。
データは `/usr/src/app/data`(SQLite と鍵)と `/usr/src/app/files`(商品の画像とファイル)のボリューム。

外まわり(Stripe のダッシュボード、IdP、SMTP、Square、リバースプロキシ)の設定は [docs/deploy.md](docs/deploy.md)。

たくさんの店が載る SaaS にする計画(案)は [docs/saas.md](docs/saas.md)。

## テスト

2 層。どちらも外への通信は無い。

|                                    | 何を                                                                                                                                                                                                                                | どう                                                                                                                                                                                                                                       |
| ---------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| [`tests/Noren.Tests`](tests/Noren.Tests) | richtext の sanitize、SMTP の会話、OIDC のログインの通しとロール、商品と種類、注文の状態(Webhook の署名・予約・受け渡し・Square)、ダウンロードの期限、お店の設定                                                                    | TUnit。偽 SMTP と偽 IdP はテスト内、Webhook は正しい署名で叩く                                                                                                                                                                             |
| [`tests/Noren.E2E`](tests/Noren.E2E)     | 管理者のログインとロール、種類ごとの商品の作成、Checkout からの購入(ダウンロード・物販・チケット)、メールの注文ページと QR、スタッフの受け取り・入場、当日払いの予約、当日販売(現金・Square)、入金待ち・入金・失効、axe(明暗の両方)、画面の写し | Playwright for .NET(Chromium)を TUnit で回す。[`AppHost.cs`](tests/Noren.E2E/AppHost.cs) が偽 IdP・偽 Stripe の API・偽 SMTP・通知の受け口([`Side.cs`](tests/Noren.E2E/Side.cs))を同じプロセスに立ててから、.NET のアプリを別のプロセスで起動する |

e2e は単体と別のプロジェクトにしている(ブラウザが要り、遅く、アプリを別のプロセスで起動するため)。
テストは 1 つずつ流す(商品テーブルとメールの箱を共有するため)。画面の写しは `screens/`、落ちたときの画面は `test-results/` に置く。
CI(`check.yml`)は整形 → ビルド → 単体 → e2e の順。

## ライセンス

[AGPL-3.0](LICENSE)
