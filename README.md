# noren / 暖簾

小さな店と催しのためのアプリ。商品を並べて売り、ダウンロード商品はメールで届け、グッズとチケットは会場で QR を見せて受け取ってもらう。
ダウンロード販売の **noren** に、QR の入場受付と物販(事前購入・当日販売・受け取り)の **mogiri** を載せて 1 つにしたもの。

- 客はアカウントを作らない。Stripe Checkout で払うと、**注文ページのリンク**(`/orders/<token>`)がメールで届く。ページには受け取り・入場用の QR と、ダウンロードのリンクが出る
- 管理者とスタッフは OIDC でログインする。パスワードは持たない
- ASP.NET Core (.NET 11) でサーバが画面を描く (RazorSlices)。JS は QR の読み取りと管理画面の編集などの小さなものだけ

## 技術スタック

| 領域         | 使用技術                                                                                                            |
| ------------ | ------------------------------------------------------------------------------------------------------------------- |
| ランタイム   | .NET 11 (ASP.NET Core)。Native AOT で 1 つの実行ファイルにし、イメージは chiseled の `runtime-deps`(シェル無し)     |
| 画面         | RazorSlices(.cshtml をビルドのときにクラスにする)と素の CSS。明暗は OS に合わせる                                   |
| 画面の JS    | TypeScript(`src/Noren/Scripts`)。ビルドが TypeScript 7 の tsc で書き出す                                            |
| データベース | SQLite(Microsoft.Data.Sqlite、素の SQL の薄い層 `src/Noren/Data/Sql.cs`)                                            |
| 商品説明     | contenteditable の小さなエディタ(保存時にサーバで許可したタグだけに落とす)                                          |
| 決済         | Stripe Checkout(オンライン。Webhook の署名は自前で確かめる)、現金・Square POS(会場)                                 |
| メール       | SMTP(自前のクライアント `src/Noren/Services/Smtp.cs`)                                                               |
| ログイン     | OIDC(Microsoft.AspNetCore.Authentication.OpenIdConnect)                                                             |
| QR           | 生成はサーバで SVG(QRCoder)、読み取りは BarcodeDetector と zxing-wasm                                               |
| テスト       | MSTest(単体)、Playwright for .NET と Deque.AxeCore.Playwright(e2e、MSTest で回す)                                   |
| Lint/Format  | C# は `dotnet format`、TypeScript は `bun lint`・`bun check`、TypeScript と CSS の整形は `bun fmt` (Bun の組み込み) |

採った依存と採らなかった依存の理由は [docs/dotnet-rewrite.md](docs/dotnet-rewrite.md)。

## 商品の種類

商品は 1 つの一覧と 1 つの管理画面で扱い、作るときに種類を選ぶ(あとから変えられない)。

| 種類             | 届け方                                                                                                              | 種類だけの項目                                 |
| ---------------- | ------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------- |
| ダウンロード商品 | 払うとファイルを添付したメール(合計 20MB まで。超えればリンクだけ)と、30 日有効なリンク `/dl/<token>/<slug>/<file>` | 送るファイル、Windows 専用の札                 |
| 会場で受け取り   | 注文ページの QR を会場でスタッフが読み、受け渡しを記録する                                                          | 種類(サイズ・色など)、当日払いの予約を受けるか |
| 入場チケット     | 注文ページの QR を受付でスタッフが読み、入場を記録する                                                              | 種類(一般・学生など)、当日払いの予約を受けるか |

- 共通: 名前・価格・通常価格(高いときだけ取り消し線と %OFF)・説明(見出し・太字・リンクなどの書式つき)・画像(12 枚まで、1 枚目が代表、並べ替え)・公開/非公開・並び順
- 種類(variant)がある商品は、種類ごとに数量を選ぶ。価格は商品で 1 つ(値段の違うものは別の商品にする)
- 価格が 0 の商品は Checkout を通さず、メールアドレスとお名前で「申し込む」
- 「当日払いの予約を受ける」を付けた物販・チケットは、Checkout の代わりに「当日払いで予約する」も選べる。会場で現金を受けたときに支払い済みになる
- 予約と申し込みはログイン無しで受けるので、同じメールアドレスからは 1 時間に 5 件まで
- カートは無い。客は 1 回に 1 つの商品を(種類ごとの数量で)買う。会場の当日販売はまとめて売れる
- 最初の起動で商品が 1 つも無ければ、種類ごとの見本を 1 つずつ入れる(`SAMPLE_PRODUCTS=false` で入れない)

## 画面

| 道                                       | 誰が     | 何を                                                                                                        |
| ---------------------------------------- | -------- | ----------------------------------------------------------------------------------------------------------- |
| `/`、`/items/<slug>`                     | 客       | 商品一覧と商品ページ。数量を選んで「購入する」「当日払いで予約する」                                        |
| `/thanks`                                | 客       | Checkout から戻る先。注文ページへ進める                                                                     |
| `/orders/<token>`                        | 客       | 注文ページ(メールのリンク)。受け取り・入場の QR と番号、ダウンロード                                        |
| `/about`、`/tokushoho`                   | 客       | お店について・特定商取引法に基づく表記(中身は管理画面の「お店の設定」)                                      |
| `/admin`、`/admin/<slug>`                | 管理者   | 商品の一覧と、公開ページと同じ並びのまま書き換える編集画面                                                  |
| `/admin/orders`                          | 管理者   | 注文(オンライン・会場)と、Stripe のダッシュボードのその決済へのリンク。入金待ちがあれば `/admin` に札が出る |
| `/admin/settings`                        | 管理者   | 店の名前・問い合わせ先・リンク・お店についての本文・特定商取引法の表記                                      |
| `/staff`                                 | スタッフ | スタッフのメニュー                                                                                          |
| `/staff/scan`                            | スタッフ | カメラで QR を読む。読めないときは 12 文字の番号を打つ                                                      |
| `/staff/o/<code>`                        | スタッフ | QR の中身。注文を見て受け取り・入場を記録、当日払いは代金を受けて記録                                       |
| `/staff/list?kind=goods`、`?kind=ticket` | スタッフ | 受け取り待ち・入場前の一覧(当日払いの未払いの合計つき)と、最近の受け渡し                                    |
| `/staff/sell`、`/staff/square`           | スタッフ | 当日販売。現金で記録するか、Square POS で会計して戻る                                                       |
| `/api/stripe/webhook`、`/api/health`     | 機械     | Stripe の Webhook、死活確認                                                                                 |

QR の中身は `<origin>/staff/o/<code>` の URL で、スタッフの端末ならカメラの QR リーダーで読んでも同じ画面が開く。
`code` は読み違えやすい文字(0 O 1 I l)を除いた 12 文字で、客が口で伝えることもできる。

## 注文の流れ

1. 「購入する」で注文を「決済前」で記録し、Stripe Checkout の Session を作って飛ばす。明細と値段はこちらの DB が持つ
2. Webhook は署名を確かめ、注文を Session ID で引き、金額と通貨が注文と同じときだけ進める。支払い済みなら**客に注文のメール**(ダウンロード商品は添付つき)と**店に控え**を送る
3. コンビニ・銀行振込は「入金待ち」で記録し、入金されたらメールを送る。払われずに終われば「未入金で終了」か「失効」(期限は Stripe が持ち、こちらから取り消す操作は無い)。決済画面を開いただけの注文は一覧に出さない
4. メールが送れなければ 500 を返し、Stripe の再送で送り直す。同じ Session が二度来てもメールは 1 回
5. 返金・不審請求・入金は Stripe のダッシュボードで扱う。全額を返すと注文は「返金済み」になり、ダウンロードと受け渡しが止まる。一部の返金では何も変えない
6. 会場では、スタッフが QR を読んで受け取り・入場を記録する。2 台で同時に読んでも記録は 1 回。読み違えたら取り消せる
7. 注文・入金待ち・未入金・メールの失敗・返金を chat の incoming webhook に流す(`NOTIFY_WEBHOOK_URL`、無ければ黙る)

当日払いの予約と無料の申し込みは、Stripe を通さずに 1 で連絡先を聞き、そのまま注文ページへ進む(メールも送る)。
当日販売の現金は、記録した時点で支払い済み・受け渡し済み。Square は「会計待ち」で記録して Square POS を開き、
`/staff/square` に戻ってきたときに支払い済み・受け渡し済みにする。

扱う Stripe のイベントは [docs/deploy.md](docs/deploy.md) の「Stripe」。

## 管理者とスタッフのログイン(OIDC)

プロトコルは ASP.NET Core の OpenIdConnect ハンドラに任せ、noren は id_token のロールで誰を通すかだけを決める。

| ロール(既定の値) | 環境変数          | 開ける画面                         |
| ---------------- | ----------------- | ---------------------------------- |
| `admin`          | `OIDC_ADMIN_ROLE` | `/admin` と `/staff`               |
| `staff`          | `OIDC_STAFF_ROLE` | `/staff`(受け取り・入場・当日販売) |

- ロールは既定で `roles` と `groups` の claim から読む(別の場所なら `OIDC_ROLE_CLAIM`)。どちらのロールも無い人は断る
- `OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` が揃わないと `/admin` と `/staff` は 404
- ログインの控えは DB に 7 日持つ

IdP ごとの設定は [docs/deploy.md](docs/deploy.md)。

## 環境変数

[`.env.example`](.env.example) に全部ある。`PUBLIC_URL` のほかはどれも空で起動でき、その機能だけが止まる(起動時のログに出る)。

| 変数                                                                                          | 中身                                                                                                                                                                                                                                                                                                                                           |
| --------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `PUBLIC_URL`                                                                                  | 公開の origin(パスは付けない)。**必須**。空で起動できるのは `ASPNETCORE_ENVIRONMENT=Development` だけ(理由は docs/deploy.md の「前段のプロキシ」)                                                                                                                                                                                              |
| `DB_PATH`                                                                                     | SQLite のファイル(既定 `data/noren.db`)                                                                                                                                                                                                                                                                                                        |
| `PRODUCTS_DIR`                                                                                | 商品の画像と送るファイルの置き場(既定 `data/products`)                                                                                                                                                                                                                                                                                         |
| `SAMPLE_PRODUCTS`                                                                             | `false` なら最初の起動で見本の商品を入れない                                                                                                                                                                                                                                                                                                   |
| `STRIPE_SECRET_KEY` / `STRIPE_WEBHOOK_SECRET`                                                 | Stripe のシークレットキーと Webhook の署名の鍵                                                                                                                                                                                                                                                                                                 |
| `STRIPE_API_URL`                                                                              | Stripe の API の向き先を変える(stripe-mock や e2e の偽 Stripe。本番では入れない。`saas` は `SAAS_BASE_DOMAIN` が `localhost` のときだけ)                                                                                                                                                                                                       |
| `SMTP_HOST` / `SMTP_PORT` / `SMTP_USER` / `SMTP_PASSWORD`                                     | 送信用の SMTP。`SMTP_HOST` が空なら送らず標準出力に出す                                                                                                                                                                                                                                                                                        |
| `SMTP_STARTTLS`                                                                               | `false` で STARTTLS をしない(手元の捕まえ用サーバ向け)                                                                                                                                                                                                                                                                                         |
| `MAIL_FROM` / `SHOP_MAIL_TO`                                                                  | 差出人と、注文の控えの宛先。空なら「お店の設定」の問い合わせ先                                                                                                                                                                                                                                                                                 |
| `OIDC_ISSUER` / `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET`                                       | 管理者・スタッフのログイン                                                                                                                                                                                                                                                                                                                     |
| `OIDC_ADMIN_ROLE` / `OIDC_STAFF_ROLE` / `OIDC_ROLE_CLAIM`                                     | ロールの値と、ロールを読む claim                                                                                                                                                                                                                                                                                                               |
| `OIDC_SCOPE`                                                                                  | 既定 `openid profile`                                                                                                                                                                                                                                                                                                                          |
| `SQUARE_APPLICATION_ID` / `SQUARE_CALLBACK_URL`                                               | 当日販売の Square POS。戻り先の既定は `<origin>/staff/square`                                                                                                                                                                                                                                                                                  |
| `NOTIFY_WEBHOOK_URL`                                                                          | Mattermost / Slack の incoming webhook                                                                                                                                                                                                                                                                                                         |
| `BUYER_LOGIN`                                                                                 | `email` で買う人のログイン (`/me`。メールのコードかリンクで、そのアドレスの注文を見られる) を開く                                                                                                                                                                                                                                              |
| `CONTROL_DB_PATH`                                                                             | 買う人のログインの DB (既定は `DB_PATH` の横の `control.db`)                                                                                                                                                                                                                                                                                   |
| `BUYER_OIDC_ISSUER` / `BUYER_OIDC_CLIENT_ID` / `BUYER_OIDC_CLIENT_SECRET` / `BUYER_OIDC_NAME` | 買う人の OIDC (`BUYER_LOGIN=email` のときだけ)。戻り先は `<origin>/me/oidc/callback`。IdP のアドレスでは注文とつながず、ログインのあと 10 分のうちにメールのコードでつなぐ                                                                                                                                                                     |
| `CLIENT_IP_HEADER`                                                                            | 前段が必ず付け直す、客の IP のヘッダ (`CF-Connecting-IP` など)。入れたときだけログインのメールに IP ごとの上限をかける                                                                                                                                                                                                                         |
| `NOREN_MODE` / `SAAS_BASE_DOMAIN` / `SHOPS_DIR`                                               | `saas` で多くの店を載せる (Host の `<slug>.<SAAS_BASE_DOMAIN>` で店を決め、店は `SHOPS_DIR/<id>/`)。店ごとに分けていない設定とは一緒に使えない。[docs/saas.md](docs/saas.md) の「PR 8」                                                                                                                                                        |
| `PLATFORM_ADMINS`                                                                             | `saas` の `app.` に入れるプラットフォームの管理者 (`google:<sub>` か `microsoft:<tid>:<oid>` を `,` 区切りで。空なら誰も入れない)。[docs/deploy.md](docs/deploy.md) の「`saas` のプラットフォームの管理者と店の登録」                                                                                                                          |
| `DATAPROTECTION_CERT_PATH` / `DATAPROTECTION_KEY_PATH` / `DATAPROTECTION_OLD_CERTS`           | フォームの改ざん防止などの鍵の束を包む PEM の証明書と RSA の秘密鍵、替える前の証明書 (`saas` では必ず)。[docs/deploy.md](docs/deploy.md)                                                                                                                                                                                                       |
| `GOOGLE_CLIENT_ID` / `GOOGLE_CLIENT_SECRET`                                                   | `saas` の店の管理者とスタッフの Google のログイン (`auth.<SAAS_BASE_DOMAIN>` の窓口)。[docs/deploy.md](docs/deploy.md)                                                                                                                                                                                                                         |
| `MICROSOFT_CLIENT_ID` / `MICROSOFT_CLIENT_SECRET`                                             | 同じく Microsoft (Entra ID の `common`) のログイン。Google とどちらも無ければ管理画面とスタッフ画面は閉じる。[docs/deploy.md](docs/deploy.md)                                                                                                                                                                                                  |
| `TURNSTILE_SITE_KEY` / `TURNSTILE_SECRET_KEY`                                                 | `saas` の買う人のログイン (`auth.<SAAS_BASE_DOMAIN>` でメールのコードかリンク) と店の報告・問い合わせの口の前の Cloudflare Turnstile。無ければ `/me` と報告の口は閉じる。[docs/deploy.md](docs/deploy.md)                                                                                                                                      |
| `PLATFORM_NOTIFY_WEBHOOK_URL`                                                                 | `saas` で店の報告・問い合わせを受けたことを流す、運営者の chat の incoming webhook (任意。種類と slug だけ)。[docs/deploy.md](docs/deploy.md)                                                                                                                                                                                                  |
| `PLATFORM_FEE_PERCENT`                                                                        | `saas` でプラットフォームが取る手数料の百分率 (0 以上 100 未満、小数 2 桁まで)。`saas` で `STRIPE_SECRET_KEY` を入れるときは必須。`saas` の `STRIPE_SECRET_KEY` はプラットフォームのキーで、Webhook は `api.<SAAS_BASE_DOMAIN>/stripe/webhook` (thin)。[docs/deploy.md](docs/deploy.md)                                                        |
| `SHOP_FREE_BUYERS_PER_MONTH`                                                                  | `saas` で店ごとに、手数料の無い注文 (無料の申し込みと当日払いの予約) を受けるアドレスの数の月 (日本時間) の上限 (既定 1000)。もう受けたアドレスは続けて受ける                                                                                                                                                                                  |
| `SHOP_STORAGE_MB`                                                                             | `saas` で店ごとの送るファイルと画像の合計の上限 (MB、既定 1024)。アップロードには Content-Length が要る (無ければ 411、超えるなら 413)                                                                                                                                                                                                         |
| `STRIPE_INVOICE_TAX_ID` / `STRIPE_INVOICE_TAX_RATE`                                           | `saas` の手数料の適格請求書の登録番号の税 ID (`txi_…`) と、消費税 10% の税込みの税率 (`txr_…`)。2 つとも入れると、連結アカウントごとに月 1 枚の請求書を出す。[docs/deploy.md](docs/deploy.md)                                                                                                                                                  |
| `MAIL_FROM_DOMAIN` / `SERVICE_NAME`                                                           | `saas` のメールの送信ドメインと、表示名に出すサービスの名前 (必須)。店のメールは「店の名前 (via `SERVICE_NAME`) <noreply@`MAIL_FROM_DOMAIN`>」、ログインのメールは `noreply@login.<MAIL_FROM_DOMAIN>`。`saas` の `SMTP_HOST`・`SMTP_USER`・`SMTP_PASSWORD` は Amazon SES の SMTP で必須 (port は 587 か 465)。[docs/deploy.md](docs/deploy.md) |
| `CLOUDFLARE_API_TOKEN` / `CLOUDFLARE_ZONE_ID` / `CUSTOM_DOMAIN_TARGET`                        | `saas` の店の独自ドメイン (Cloudflare for SaaS の Custom Hostnames。3 つそろえば管理画面に「ドメイン」が出る。[docs/deploy.md](docs/deploy.md) の「`saas` の店の独自ドメイン」)                                                                                                                                                                |
| `CUSTOM_DOMAIN_UNVERIFIED_DAYS`                                                               | 独自ドメインを足してから正式にするまでの日数 (既定 7)。過ぎた行は 1 時間ごとの仕事が外す                                                                                                                                                                                                                                                       |
| `PORT` / `HOST`                                                                               | 待つポート(既定 3000)と住所(既定 `0.0.0.0`)                                                                                                                                                                                                                                                                                                    |
| `ZXING_DIR`                                                                                   | zxing-wasm の JS と wasm の置き場。既定はアプリの横の `zxing/`(ビルドが置く)                                                                                                                                                                                                                                                                   |

店の名前・問い合わせ先・運営者・リンク・お店についての本文・特定商取引法の表記は、環境変数ではなく
管理画面の「お店の設定」で書く(DB の `setting` に入る)。何も書かないうちは見本の文が出る。

## 開発

.NET 11 の SDK だけを使う(Node や Bun は要らない)。

```shell
cp .env.example .env            # 使うものだけ埋める (dotnet run は .env を読まないので、シェルで export する)
ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Noren   # http://localhost:3000
```

- Stripe の Webhook を手元に届けるには `stripe listen --forward-to localhost:3000/api/stripe/webhook`
  (表示される `whsec_…` を `STRIPE_WEBHOOK_SECRET` に)
- DB の形は、開いたときに [`Data/Migrations.cs`](src/Noren/Data/Migrations.cs) の版まで進める。形の変え方の決まりは [docs/saas.md](docs/saas.md) の「第 1 段」の決まり 1

| コマンド                                                                 | 内容                                                                                                         |
| ------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------ |
| `dotnet build Noren.slnx`                                                | アプリと 2 つのテストをビルド(警告もエラー)                                                                  |
| `dotnet run --project tests/Noren.Tests`                                 | 単体テスト(MSTest)                                                                                           |
| `pwsh tests/Noren.E2E/bin/Debug/net11.0/playwright.ps1 install chromium` | e2e のブラウザを入れる(ビルドの後に 1 回。Linux の CI は `--with-deps` も)                                   |
| `dotnet run --project tests/Noren.E2E`                                   | e2e(Playwright for .NET と MSTest)                                                                           |
| `dotnet format Noren.slnx --verify-no-changes`                           | 整形と analyzer の確認(CI と同じ。直すときは `--verify-no-changes` を外す)                                   |
| `bun lint --max-warnings=0 && bun fmt --check && bun check .`            | TypeScript の lint と型、TypeScript と CSS の整形の確認(CI と同じ。Bun 1.5 以上の組み込み、設定ファイル無し) |
| `bun lint --fix && bun fmt`                                              | 直せるものを直して書き戻す                                                                                   |

### 画面のスクリプト

`src/Noren/Scripts/*.ts` に書き、ビルドが tsc で型を確かめて `src/Noren/wwwroot/js/` に書き出す(git に入れない)。型が合わなければビルドが落ちる。

- 設定は `Scripts/tsconfig.json`(画面、ES module)と `Scripts/worker/tsconfig.json`(QR を読む Worker。`importScripts` を使うので普通のスクリプト)
- 番号の形・URL の形・数量の上限などサーバが決める値はスクリプトに写さず、Razor が出した `data-*` を `Scripts/dom.ts` の `data()` で読む

### npm から取るもの

Node を使わないので、ビルドが npm の tarball を 1 回だけ取り、`src/Noren/Noren.csproj` の integrity(npm の `dist.integrity`)と合うのを確かめてから `obj/` に置く(手元・CI・Docker で同じ)。合わなければ落ちる。

| もの                    | 使い道                                                                                                       | 版 / integrity                                     |
| ----------------------- | ------------------------------------------------------------------------------------------------------------ | -------------------------------------------------- |
| zxing-wasm              | BarcodeDetector の無い端末での QR の読み取り。JS と wasm を出力の `zxing/` に置き、`/vendor/zxing/` から配る | `ZxingWasmVersion` / `ZxingWasmIntegrity`          |
| TypeScript 7 の tsc(Go) | 画面のスクリプトを書き出す(ビルドで動く)                                                                     | `TypeScriptVersion` / `TypeScriptIntegrity*`(6 つ) |

6 つは OS と CPU ごと(linux-x64・linux-arm64・win32-x64・win32-arm64・darwin-x64・darwin-arm64)で、今の OS と CPU の分だけを取る。

#### 版上げ

版は Renovate が上げ、同じ PR の中で `scripts/renovate-post-upgrade.mjs` が `Noren.csproj` の integrity を新しい版の npm の `dist.integrity` に書き換える
(renovate.json の postUpgradeTasks。Renovate 側の許可は danything/gitops の `deploy/renovate/renovate.yaml` の `RENOVATE_ALLOWED_COMMANDS`)。
ビルドはその値と tarball の sha512 を照らす。手で直すときも同じスクリプトを動かす(`node scripts/renovate-post-upgrade.mjs`)。

- zxing-wasm: 使っている形が変わっていないかを `Scripts/worker/zxing.d.ts` と見比べる

## 本番

イメージは main に入るたびに `ghcr.io/5ym/noren` に置かれる(タグは `latest` とコミットの sha)。

```shell
docker run -p 3000:3000 -e PUBLIC_URL=https://shop.example.com \
  -v noren-data:/usr/src/app/data -v noren-files:/usr/src/app/files ghcr.io/5ym/noren:latest
```

手元でイメージを試すなら `docker compose up --build`(http://localhost:3000。`.env` があれば読む)。

外まわり(Stripe・IdP・SMTP・Square・前段のプロキシ・バックアップ)は [docs/deploy.md](docs/deploy.md)。
たくさんの店が載る SaaS にする計画は [docs/saas.md](docs/saas.md)。

## テスト

2 層。どちらも外への通信は無い。

|                                          | 何を                                                                                                                                                                                                                                                  | どう                                                                                                                                                                                                             |
| ---------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| [`tests/Noren.Tests`](tests/Noren.Tests) | richtext の sanitize、SMTP の会話、OIDC のログインとロール、商品と種類、注文の状態(Webhook の署名・注文の引き方・返金・予約・受け渡し・Square)、ダウンロードの期限、お店の設定、DB の版、店のデータの DI                                              | MSTest。偽 SMTP と偽 IdP はテスト内、Webhook は正しい署名で叩く                                                                                                                                                  |
| [`tests/Noren.E2E`](tests/Noren.E2E)     | 管理者のログインとロール、種類ごとの商品の作成、Checkout からの購入(ダウンロード・物販・チケット)、メールの注文ページと QR、スタッフの受け取り・入場、当日払いの予約、当日販売(現金・Square)、入金待ち・入金・失効、返金、axe(明暗の両方)、画面の写し | Playwright for .NET(Chromium)を MSTest で回す。[`AppHost.cs`](tests/Noren.E2E/AppHost.cs) が偽 IdP・偽 Stripe・偽 SMTP・通知の受け口([`Side.cs`](tests/Noren.E2E/Side.cs))を立て、アプリを別のプロセスで起動する |

テストは 1 つずつ流す(商品テーブルとメールの箱を共有するため)。画面の写しは `screens/`、落ちたときの画面は `test-results/` に置く。
CI(`check.yml`)は整形 → lint → ビルド → 単体 → e2e の順。

## ライセンス

[AGPL-3.0](LICENSE)
