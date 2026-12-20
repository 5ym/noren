# 本番の設定

コードの説明と環境変数は [README](../README.md)。ここはアプリの外側(Stripe・IdP・SMTP・Square・前段のプロキシ・バックアップ)。
例のドメインは `shop.example.com`。

## `saas` を本番に出す前に

`NOREN_MODE=saas` で本物の客を受ける前に、上から順に済ませる。やり方は各節と [docs/saas.md](saas.md)。値の数字 (ドメイン・`SERVICE_NAME`・手数料・上限など) は持ち主が決める。

アカウント (プラットフォームの名前で作る):

- [ ] Stripe (Connect のプラットフォーム。Accounts v2・Invoicing)、Cloudflare (ゾーン・Tunnel・Turnstile・Cloudflare for SaaS)、AWS (SES)、Google Cloud (OAuth クライアント)、Microsoft Entra (アプリの登録)
- [ ] 適格請求書発行事業者の登録番号

DNS (`SAAS_BASE_DOMAIN` のゾーン):

- [ ] `*.<SAAS_BASE_DOMAIN>`・`auth.`・`app.`・`api.` をアプリへ (Tunnel)
- [ ] `MAIL_FROM_DOMAIN` と `login.<MAIL_FROM_DOMAIN>` の DKIM (SES の CNAME)・SPF・DMARC
- [ ] 独自ドメインを使うなら fallback origin (`CUSTOM_DOMAIN_TARGET`)

設定の値 (無いと起動しないもの・組で入れるものは起動のログで分かる):

- [ ] 必須: `NOREN_MODE=saas`・`SAAS_BASE_DOMAIN`・`MAIL_FROM_DOMAIN`・`SERVICE_NAME`・`SMTP_HOST`・`SMTP_USER`・`SMTP_PASSWORD`・`DATAPROTECTION_CERT_PATH`・`DATAPROTECTION_KEY_PATH`
- [ ] 決済: `STRIPE_SECRET_KEY`・`STRIPE_WEBHOOK_SECRET`・`PLATFORM_FEE_PERCENT`。請求書: `STRIPE_INVOICE_TAX_ID`・`STRIPE_INVOICE_TAX_RATE`
- [ ] ログイン: `GOOGLE_CLIENT_ID`・`GOOGLE_CLIENT_SECRET`・`MICROSOFT_CLIENT_ID`・`MICROSOFT_CLIENT_SECRET`・`TURNSTILE_SITE_KEY`・`TURNSTILE_SECRET_KEY`・`CLIENT_IP_HEADER` (`CF-Connecting-IP`)・`PLATFORM_ADMINS`
- [ ] 任意: `SHOP_FREE_BUYERS_PER_MONTH`・`SHOP_STORAGE_MB`・`PLATFORM_NOTIFY_WEBHOOK_URL`・`CLOUDFLARE_API_TOKEN`・`CLOUDFLARE_ZONE_ID`・`CUSTOM_DOMAIN_TARGET`・`CUSTOM_DOMAIN_UNVERIFIED_DAYS`
- [ ] 入れない: 偽の相手の向き先 (`STRIPE_API_URL`・`GOOGLE_ISSUER`・`MICROSOFT_ISSUER`・`TURNSTILE_VERIFY_URL`・`CLOUDFLARE_API_URL`・`DNS_JSON_URL`) と、`single` だけの設定 (`PUBLIC_URL`・`OIDC_*`・`MAIL_FROM` など。入れると起動しない)
- [ ] `control.db`・`shops/`・`keys/` と、証明書と秘密鍵をバックアップに入れる

サンドボックス (Stripe のテストモード・SES のサンドボックス) で確かめる:

- [ ] 店を作り、owner が Google と Microsoft で入れる。メンバーを招待できる
- [ ] 連結アカウントを作って決済でき、Webhook (thin・連結アカウントから) で注文が支払い済みになり、メールが届く
- [ ] 全額の返金で注文が返金済みになり、手数料が返る。月の請求書と credit note が出る (customer の構成を足せること)
- [ ] 買う人が `auth.` でメールと Google・Microsoft でログインできる (Turnstile が通る)
- [ ] 報告の口・店を止める・戻す・上限 (アドレスの数・置き場の 413)
- [ ] 独自ドメインを足して正式にでき、サブドメインから 301 する
- [ ] セルフホストの店の写しを `import-shop` で取り込める

本番で確かめる:

- [ ] SES の本番のアクセスと 1 日の上限。抑止リストはバウンスだけ
- [ ] 本物の決済を小さい額で 1 回通し、返金する
- [ ] 要確認: Tunnel を通ってもアップロードの Content-Length が届く・独自ドメインの Host がそのまま届く・Cloudflare の `hostname.exact` の絞り込みが効く

要確認 (専門家。[docs/saas.md](saas.md) の各節):

- [ ] 規約・プライバシーポリシー (報告のアドレス・本文・IP を残す期間)
- [ ] 特商法の表記と最終確認の表示 (12 条の 6)・取引デジタルプラットフォーム消費者保護法・資金移動業に当たらないこと (「PR 17a」「PR 17b」「日本の決まり」)
- [ ] 税理士: 手数料の請求書の交付の形・credit note・役務の区分 (「PR 15b」)

## Stripe

| どこ                         | 何を                                                                                                                                                                              |
| ---------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 開発者 → API キー            | シークレットキーを `STRIPE_SECRET_KEY` に。制限付きキーなら Checkout Sessions の書き込みと、PaymentIntents・Charges の読み取り(Charges が無いと返金のイベントが 500 になり続ける) |
| 開発者 → Webhook             | 送り先 `https://shop.example.com/api/stripe/webhook`、イベントは下の 6 つ。署名シークレット(`whsec_…`)を `STRIPE_WEBHOOK_SECRET` に                                               |
| 設定 → 支払い方法            | Checkout に出るのはここで有効にしたもの                                                                                                                                           |
| 設定 → ビジネス → 送信メール | 「決済成功時」の領収書と「返金」を入れる。注文のメールはアプリ、領収書と返金の知らせは Stripe から送る                                                                            |
| 商品・価格                   | Stripe 側に登録しない。値段はアプリの商品だけが持つ                                                                                                                               |

| イベント                                                            | 無いと                                                     |
| ------------------------------------------------------------------- | ---------------------------------------------------------- |
| `checkout.session.completed`                                        | 注文が進まず、メールも出ない                               |
| `checkout.session.async_payment_succeeded`                          | 入金待ちの注文に入金されてもメールが出ない                 |
| `checkout.session.async_payment_failed`・`checkout.session.expired` | 入金待ちの注文が「入金待ち」のまま残る                     |
| `charge.refunded`・`refund.updated`                                 | 全額を返しても注文が「支払い済み」のままダウンロードできる |

前段に Cloudflare などの WAF を置くなら、Stripe からの Webhook の POST をチャレンジしないこと
(弾かれると、決済は通ったのにメールが出ない)。

### `saas` の Stripe Connect

`saas` の決済は、プラットフォームの Stripe のキーと店ごとの連結アカウントで行う (direct charges。[docs/saas.md](saas.md) の「PR 13」「PR 14」)。連結アカウントは店の owner が管理画面の「決済」から作り (Accounts v2)、本人確認と口座は Stripe の画面 (Account Links) で入れる。プラットフォームの運営者が 1 回だけ設定する:

| どこ                                            | 何を                                                                                                                                                                                                                                                                                                                                                                                                              |
| ----------------------------------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Connect を始める                                | プラットフォームとして登録し、Accounts v2 を使えるようにする (店はフルのダッシュボードを持ち、手数料と損失は店。国は日本)。プラットフォームの名前・アイコン・色 (Stripe の登録の画面に出る) を入れる                                                                                                                                                                                                              |
| 開発者 → API キー                               | プラットフォームのシークレットキーを `STRIPE_SECRET_KEY` に。制限付きキーなら Checkout Sessions の書き込みと、Checkout Sessions・PaymentIntents・Charges・Refunds の読み取り (連結アカウントの呼び出し (`Stripe-Account`) にも効くことを確かめる) と、v2 の Accounts の読み書き・Account Links の書き込み・Application Fees の読み書き (手数料を返す。名前は Stripe の画面で確かめる)                             |
| 開発者 → Webhook (イベントの送り先)             | 送り先 `https://api.<SAAS_BASE_DOMAIN>/stripe/webhook`、ペイロードは **thin**、イベントの出どころは **連結アカウント** (`events_from: @accounts`)、イベントは `v1.checkout.session.completed`・`v1.checkout.session.async_payment_succeeded`・`v1.checkout.session.async_payment_failed`・`v1.checkout.session.expired`・`v1.charge.refunded`・`v1.refund.updated`。署名シークレットを `STRIPE_WEBHOOK_SECRET` に |
| `PLATFORM_FEE_PERCENT`                          | 手数料の百分率 (0 以上 100 未満、小数 2 桁まで。数字は持ち主が決める)。注文を作るときの率で注文ごとに決まる。店が全額を返すと、返金が決まってから手数料も返す (一部の返金では返さない)                                                                                                                                                                                                                            |
| `SHOP_FREE_BUYERS_PER_MONTH`・`SHOP_STORAGE_MB` | 店ごとの上限 (既定 1000 アドレス・1024 MB。数字は持ち主が決める)。管理画面の最初の画面に今の使い方が出る。手数料の無い注文を悪用して上限を使い切られたら、値を上げる。Cloudflare Tunnel を通すアップロードで Content-Length が残るかは確かめる                                                                                                                                                                    |

- 「決済できるか」は noren に持たない。店の「決済」の画面を開いたときに Stripe から読み、購入を Stripe が断る (400) と「この店は今、決済を受け付けていません」と出る (ログに Stripe の言葉)。アカウントの作成・登録のリンクは `audit` に `stripe.account`・`stripe.link` で残る
- PR 14 のアプリへ戻している間の全額の返金は、手数料を返さずに 200 で終わる。戻したあとは、ダッシュボードの集めた手数料で、全額を返した決済の手数料を返す
- 手数料を返せないと、返金のイベントは 500 になり Stripe が 3 日再送する (注文は「返金済み」のまま)。尽きたら、ログ (`手数料を返せませんでした`) の手数料を Stripe のダッシュボードの集めた手数料から返す
- 店の Host の `/api/stripe/webhook` は `saas` では 404 (送り先をまちがえると Stripe の画面に失敗が出る)
- 金額や手数料の合わない決済は納品せずにログ (`手数料が注文と違います`・`金額が注文と違います`) だけを出す。`saas` には店への通知がまだ無いので、運用者がログを見る
- 戻すとき: PR 12 のアプリは `saas` で `STRIPE_SECRET_KEY` があると起動しないので、キーを外してから戻す。その間 `api.` は 404 で、Stripe は 3 日再送する。3 日を過ぎたら、Stripe のダッシュボードのイベントからまだ終わっていない決済のイベントを送り直す

### `saas` の手数料の適格請求書

集めた手数料の適格請求書を、連結アカウントごとに月 1 枚、Stripe の Invoicing と決まった 1 つの税率 (消費税 10%・税込み) で出す ([docs/saas.md](saas.md) の「PR 15b」)。返した手数料は、返した月に元の月の請求書への credit note (返還の請求書) になる。アプリの中の仕事が起動の 1 分後と 24 時間ごとに、日本時間の月 M を次の月の 2 日から扱い、支払い済み (`paid_out_of_band`。手数料は決済のときに取ってある) にする。店は「決済」の画面で PDF を開く。noren はメールを送らない。運用者が手ですることは無い。

| どこ                  | 何を                                                                                                                                                                                                                                                                                                                   |
| --------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 設定 → 税 → 税率      | 日本・消費税 (JCT)・10%・**税込み** の税率を作り、`txr_…` を `STRIPE_INVOICE_TAX_RATE` に。Stripe Tax (自動の税) は使わない                                                                                                                                                                                            |
| 設定 → 請求書 → 税 ID | 登録番号を `jp_trn` (`T` + 13 桁) で入れ、`txi_…` を `STRIPE_INVOICE_TAX_ID` に (請求書に毎回付ける)                                                                                                                                                                                                                   |
| 設定 → 請求書         | 会社名・住所・ロゴ。顧客へのメール (確定した請求書・支払い) は切る                                                                                                                                                                                                                                                     |
| 開発者 → API キー     | 制限付きキーなら、Invoices・Credit Notes・Balance Transactions・Application Fees・Tax Rates・Tax IDs の読み取りと、Invoices・Credit Notes の書き込みと、v2 の Accounts の書き込み (customer の構成を足す)・Customers の残高の取引の読み書き (サンドボックスで、Invoice Items と Products の書き込みも要るかを確かめる) |

- 2 つの設定の片方だけ・形の違う値では起動しない。2 つとも無ければ請求書を出さない (起動のログに 1 行)。回のはじめに税 ID (`jp_trn`・自分のもの) と税率 (有効・税込み・10%・JP・JCT) を Stripe で確かめ、違えば何も出さずにログ (`[fee-invoice] 設定を確かめられない`)
- 初めて動かすと、各アカウントを入れた月の前の月から、扱える最後の月 (2 日からは前の月、1 日はその前の月) までを 1 回で出す。出し終えた (アカウント, 月) は control の `fee_invoice` に入る (本番とテストのキーで別)
- 失敗はログ (`[fee-invoice] <アカウント> の <月> の…を出せませんでした`)。そのアカウントは次の日の回でその月から続きを出す (ほかのアカウントは止まらない)。閉じたアカウントなど、ずっと失敗するものは毎日ログが出る
- Stripe で取り消した (void・uncollectible) noren の請求書は無いものとみなし、作り直す (同じ鍵が 24 時間生きているので、作り直しは次の日の回になる)
- 支払い済みの請求書は取り消せない。まちがいは Stripe でその請求書に credit note を出して直す (noren は出し直さない)。noren が credit note を出した請求書には、手で credit note を出さない (後の返金の credit note が総額を超えて出せなくなる)
- 初めにサンドボックス (テストモードでは Accounts v2 の customer の構成を試せない) で、フルのダッシュボードの連結アカウントに customer の構成を足せること・¥50 未満の請求書のあとに顧客の残高が 0 に戻ること・その請求書にも credit note (Stripe の外での返還) を出せること・請求書の PDF に登録番号と税率ごとの税が出ること・credit note の総額が返した額になること・手数料の返金がみな `application_fee_refund` の残高の取引になることを確かめる

## 管理者とスタッフのログイン(OIDC)

どの IdP でも、やることは同じ:

1. Web アプリ(confidential client)を作り、戻り先に `https://shop.example.com/login/callback` を入れる
2. クライアント ID とシークレットを `OIDC_CLIENT_ID` / `OIDC_CLIENT_SECRET` に、issuer の URL(`<issuer>/.well-known/openid-configuration` が開ける URL)を `OIDC_ISSUER` に
3. 管理者に `admin`、スタッフに `staff` のロール(値は `OIDC_ADMIN_ROLE` / `OIDC_STAFF_ROLE` で変えられる)を割り当て、
   id_token に載るようにする。id_token の署名は RS256 だけ受ける

| IdP               | ロールの載せ方                                                                                                                                                               |
| ----------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Entra ID          | アプリの登録に「アプリ ロール」`admin` と `staff` を作り、エンタープライズ アプリケーションでユーザーかグループに割り当てる。id_token の `roles` に載る(既定のままでよい)    |
| Keycloak          | レルムのロール `admin` / `staff` を作って割り当て、`OIDC_ROLE_CLAIM=realm_access.roles`。id_token に載らないときはクライアント スコープ `roles` のマッパーで id_token に足す |
| groups を出す IdP | グループの名前を `admin` / `staff` にする(または `OIDC_ADMIN_ROLE` / `OIDC_STAFF_ROLE` をグループ名に)。ロールは `roles` と `groups` の両方から読む                          |

ログインに失敗すると、理由(ロールが無い・署名が合わない など)を画面に出す。ロールは控えを作ったときのもので、
ロールを外した人も控え(最長 7 日)が切れるまで入れる。すぐ止めるなら DB の `session` からその行を消す。

### `saas` の店の管理者 (Google・Microsoft)

`saas` では `OIDC_*` を使わず、店の管理者とスタッフは `auth.<SAAS_BASE_DOMAIN>` で Google か Microsoft にログインする。プラットフォームの運営者が 1 回だけ登録する (どちらか片方だけでもよい。両方無ければ管理画面とスタッフ画面は 404):

Google:

1. Google Cloud の「API とサービス」→「OAuth 同意画面」で外部向けのアプリを作る (scope は `openid`・`profile`・`email` だけ。`email` は買う人のログインが使う)
2. 「認証情報」で OAuth クライアント ID (ウェブ アプリケーション) を作り、承認済みのリダイレクト URI に `https://auth.<SAAS_BASE_DOMAIN>/oidc/google` (管理者) と `https://auth.<SAAS_BASE_DOMAIN>/oidc/buyer-google` (買う人) の 2 つだけを入れる
3. クライアント ID とシークレットを `GOOGLE_CLIENT_ID` / `GOOGLE_CLIENT_SECRET` に

Microsoft (Entra ID の `common`。職場・学校のアカウントと個人の Microsoft アカウント):

1. Microsoft Entra 管理センターの「アプリの登録」→「新規登録」。サポートされているアカウントの種類は「任意の組織ディレクトリ内のアカウントと個人の Microsoft アカウント」
2. リダイレクト URI は「Web」で `https://auth.<SAAS_BASE_DOMAIN>/oidc/microsoft` (管理者) と `https://auth.<SAAS_BASE_DOMAIN>/oidc/buyer-microsoft` (買う人) の 2 つだけ。暗黙的な許可 (ID トークン・アクセス トークン) は入れない
3. 「証明書とシークレット」でクライアント シークレットを作り、「概要」のアプリケーション (クライアント) ID と一緒に `MICROSOFT_CLIENT_ID` / `MICROSOFT_CLIENT_SECRET` に。シークレットには期限 (最長 2 年) があるので、切れる前に新しいものを足して差し替え、古いものを消す (切れると Microsoft のログインだけが止まる)
4. API のアクセス許可は既定の Microsoft Graph の `User.Read` のままでよい (noren は `openid profile` だけを求め、Graph は呼ばない)。`tid`・`oid`・`name` は ID トークンに既定で載る

両方:

- DNS で `auth.<SAAS_BASE_DOMAIN>` も店と同じアプリへ向ける
- `GOOGLE_ISSUER` / `MICROSOFT_ISSUER` は手元と e2e の偽の IdP のためだけで、`SAAS_BASE_DOMAIN` が `localhost` でなければ起動しない

人は Google の `sub`、Microsoft の `<tid>:<oid>` (テナントとその中の人。`sub` はアプリの登録ごとに違うので使わない) で決まり、アドレスは読まない。
同じ人が Google と Microsoft で入ると別の人になる。役は店ごとの `member` から毎回引くので、外せばすぐ入れない (控えも消える)。
メンバーは店の owner が `/admin/members` で招待する ([docs/saas.md](saas.md) の「PR 12a」)。

### `saas` のプラットフォームの管理者と店の登録

店は、プラットフォームの管理者が `app.<SAAS_BASE_DOMAIN>` で作る (登録は招待だけ。[docs/saas.md](saas.md) の「PR 12b」)。

- `PLATFORM_ADMINS` に、`,` 区切りで `google:<sub>` か `microsoft:<tid>:<oid>` を入れる (形が違うと起動しない)。画面から足す道は無い。自分の値は、`app.<SAAS_BASE_DOMAIN>` で一度ログインすると 403 の画面に出るので、それを入れて起動し直す
- DNS で `app.<SAAS_BASE_DOMAIN>` も同じアプリへ向ける
- 「新しい店」に slug を入れると、店と最初の owner の招待のリンク (7 日・1 回きり) を一度だけ出す。開いてログインした人がすぐ owner になるので、頼んだ本人に直に渡す。リンクを失くした・使わずに切れたときは、同じ slug でもう一度「新しい店」を押すと出し直す (owner のいない店だけ。古いリンクは使えなくなる)
- **owner を失った店は戻せない。** 店には owner を 2 人以上置くよう伝える (メンバーの画面で招待し、役を owner にする)。owner が全員ログインできなくなった店は、新しい店を作る。新しい店は別の slug になる。古い店は下の「店を止める」で止める

### `saas` の買う人のログイン (Cloudflare Turnstile)

`saas` の買う人は、店の `/me` の「ログイン」から `auth.<SAAS_BASE_DOMAIN>` へ行き、メールのコードかリンクでログインする ([docs/saas.md](saas.md) の「PR 11a」)。
ログインのメールを送る前に Cloudflare Turnstile で人かを確かめるので、プラットフォームの運営者が 1 回だけ登録する (無ければ `/me` は 404):

1. Cloudflare のダッシュボードの「Turnstile」でウィジェットを足す。ホスト名は `auth.<SAAS_BASE_DOMAIN>` だけ、モードは「マネージド」
2. サイトキーを `TURNSTILE_SITE_KEY`、シークレットキーを `TURNSTILE_SECRET_KEY` に (片方だけでは起動しない)

- `TURNSTILE_VERIFY_URL` は手元と e2e の偽の siteverify のためだけで、`SAAS_BASE_DOMAIN` が `localhost` でなければ起動しない。手元で本物を試すなら Cloudflare のテスト用のキーを使う
- `CLIENT_IP_HEADER` があれば、その IP を siteverify にも渡し、IP ごとの上限もかける
- ログインのメールは下の「`saas` のメール (Amazon SES)」から送る。ログインのメールはプラットフォーム全体で 1 時間 1000 通まで (超えると全部の店のログインのメールがその 1 時間止まる。答えはいつも「送りました」)
- 上の管理者の Google・Microsoft の登録があれば、買う人も同じクライアントで Google・Microsoft のボタンから入れる ([docs/saas.md](saas.md) の「PR 11b」)。戻り先の `/oidc/buyer-google`・`/oidc/buyer-microsoft` をクライアントに足しておく (足さないと IdP が戻り先の違いで断る)。アドレスでつなぐのは Google の確かめた `@gmail.com` か `hd` の合うアドレスだけで、Microsoft の人はアドレスの無い人になり、10 分のうちにメールのコードでつなげる
- 一度ログインすると `auth.` に 30 日の控えが残り、ほかの店では「(店の host) に知らせてログインする」を押すだけで入れる。店でログアウトすると、その控えと、そこから入った店の控えも消える

### `saas` の店を止める・報告と問い合わせ

[docs/saas.md](saas.md) の「PR 17a」。

- `app.` の「店を止める・戻す」に今の正式な slug を入れる。止めた店は一覧・商品の画面・購入と申し込み・`/me`・商品の画像が 503 になる。管理・スタッフ・注文のページ・ダウンロード・特商法の表記は動き、止める前の Checkout が後で払われても今のとおり納品する。Stripe には何もしないので、返金などは店が自分のダッシュボードでする。`audit` に `platform.pause`・`platform.resume`
- アプリを PR 17a より前の版に戻すと、止めた店がまた開く (印の列を読まないため)
- 報告・問い合わせ (規約に反する店の報告・売り手の情報の開示の請求・苦情) は、店の足元と特商法の表記から `auth.<SAAS_BASE_DOMAIN>/buyer/report` で受け、`app.` の「報告・問い合わせ」に並ぶ。上の Turnstile が要り (同じウィジェット。action は `report`)、無ければ口もリンクも無い。返事は運営者がアドレスへ手で送る (アドレスは確かめていない)。開示の請求の行には、その店の表記の販売業者・所在地・電話番号・問い合わせ先が出る
- `PLATFORM_NOTIFY_WEBHOOK_URL` (任意) に運営者の chat の incoming webhook (`{"text": …}` を受けるもの。Matrix の hookshot・Mattermost・Slack) を入れると、報告を受けるたびに種類と slug だけを流す (本文とアドレスは流さない。全体で 1 時間 100 通まで)。店ごとの `NOTIFY_WEBHOOK_URL` は `saas` では今も使えない
- プライバシーポリシーに、報告のアドレス・本文・IP を残すことを書く (残す期間は要確認)

### `saas` の店の独自ドメイン (Cloudflare for SaaS)

[docs/saas.md](saas.md) の「PR 18」。店の owner が管理画面の「ドメイン」で足し、CNAME と TXT (`_noren.<ドメイン>`) を置いて「正式にする」。

1. `SAAS_BASE_DOMAIN` のゾーンで Cloudflare for SaaS を有効にし、fallback origin (店の CNAME の向け先。Tunnel に向く proxied の記録) を作る。その名前を `CUSTOM_DOMAIN_TARGET` に
2. ゾーンの ID を `CLOUDFLARE_ZONE_ID`、そのゾーンの **SSL and Certificates の書き込み** だけの API トークンを `CLOUDFLARE_API_TOKEN` に (3 つのうち一部だけでは起動しない)
3. Tunnel の公開ホスト名に、独自ドメインの Host をアプリへ通す道を足す (fallback origin に来た要求を Host のまま渡す)

- 持ち主の確認は noren の TXT を DNS over HTTPS (`cloudflare-dns.com`) で読む。Cloudflare の状態は写さず、画面を開いたときと 1 時間ごとの仕事で読む (`moved`・`deleted` は PATCH で確かめ直させる)
- 正式なドメインが壊れて owner が入れないときは、`app.` の「店のドメインを放す」に host を入れる。確かめないままの行は `CUSTOM_DOMAIN_UNVERIFIED_DAYS` 日 (既定 7) で 1 時間ごとの仕事が外す (急ぐときは放す)
- Custom Hostname は数で課金される (店に 3 つまで)
- `CLOUDFLARE_API_URL`・`DNS_JSON_URL` は手元と e2e の偽のためだけで、`SAAS_BASE_DOMAIN` が `localhost` でなければ起動しない
- 要確認: Tunnel が fallback origin 経由の独自ドメインの Host をそのままアプリへ渡すか。Cloudflare の一覧の `hostname.exact` の絞り込みが本物で効くか

### セルフホストの店を `saas` に取り込む

[docs/saas.md](saas.md) の「PR 19」。画面は無く、運用者が流す。

1. 古いアプリで商品を全部非公開にして新しい注文を止める
2. 古い Stripe のダッシュボードで、届いていないイベントと終わっていない返金が無いのを確かめる。払われうる注文 (決済前・入金待ち) が終わるまで古いアプリを動かしておき、終わったら止める
3. `app.` で店を作る (招待のリンクはまだ渡さない)
4. 古いアプリを止めたあとに、シェルのあるイメージの一時の Pod でアプリの PVC を付け、古い `noren.db` (`-wal` があれば一緒に) と `PRODUCTS_DIR` を `SHOPS_DIR` の外に置く
5. アプリと同じ環境変数・PVC の一時の Pod で `/usr/src/app/Noren import-shop <slug> <置いた noren.db> <置いた PRODUCTS_DIR>` を流す。0 なら済み、1 なら理由を読んで直し、流し直す (何度でも流せる)。終わらない注文は、古いダッシュボードで終わっている (取り消した) のを確かめてから、その注文の番号 (`code`) を `--failed <code,…>` で渡す
6. 置いたものを消す。`app.` で owner の招待のリンクを出し直して渡す
7. owner が新しい Stripe のアカウントを作り、今のドメインを独自ドメインにし (`/orders/<token>` と QR が生きる)、古いアカウントの Webhook の送り先を消す

- 古いアカウントで返した・返金が失敗した取り込んだ注文は、owner が注文の一覧の「返金済みにする」「支払い済みに戻す」で合わせる (古いアカウントのイベントは届かない)
- リンク (シンボリック・ハード) と、古いアプリでも使わない名前のファイルは断るか飛ばす。古い DB は写しを開くだけで、置いたものには書かない

## メール(SMTP)

送信用の SMTP なら何でもよい(Microsoft 365 / Google Workspace の SMTP リレー、Amazon SES、Postmark、自前の Postfix など)。

- 587 番は STARTTLS、465 番は最初から TLS。認証は AUTH LOGIN(`SMTP_USER` / `SMTP_PASSWORD`)。
  `SMTP_USER` を空にすると認証しない(IP で許可するリレー向け)
- 差出人(`MAIL_FROM`)のドメインには SPF・DKIM・DMARC を設定しておく。届かない・迷惑メールに入るのはたいていここ

### `saas` のメール (Amazon SES)

`saas` のメールは、プラットフォームの送信ドメインから Amazon SES の SMTP で送る ([docs/saas.md](saas.md) の「PR 16」)。店のメールは「店の名前 (via `SERVICE_NAME`) <noreply@`MAIL_FROM_DOMAIN`>」で Reply-To が店の問い合わせ先、ログインのメールは「`SERVICE_NAME` <noreply@login.`MAIL_FROM_DOMAIN`>」。店への注文の控えは送らない (注文は管理画面にある)。プラットフォームの運営者が 1 回だけ設定する:

1. SES (東京など 1 つのリージョン) で、ドメインの ID を 2 つ作る: `MAIL_FROM_DOMAIN` と `login.<MAIL_FROM_DOMAIN>`。どちらも Easy DKIM の CNAME を DNS に入れる (2 組)。Return-Path は SES の既定のままでよい (DMARC は DKIM で揃う)。`MAIL_FROM_DOMAIN` に DMARC のレコードを入れる。`MAIL_FROM_DOMAIN` は `SAAS_BASE_DOMAIN` と同じでもその下でもないドメインにする (起動しない)
2. 本番のアクセス (サンドボックスを出る) を申し込む。1 日の上限は、注文のメールの見込みに 24000 通 (ログインのメールの上限) を足したより大きくしておく
3. アカウントの抑止リストは **バウンスだけ** にする (`aws sesv2 put-account-suppression-attributes --suppressed-reasons BOUNCE`)。苦情を入れると、1 つの店のメールを迷惑と押した人が、どの店のログインのコードも受け取れなくなる
4. 「SMTP の設定」で SMTP の資格情報を作る。IAM のユーザーには `ses:SendRawEmail` を上の 2 つの ID だけに許す。エンドポイント (`email-smtp.<region>.amazonaws.com`) を `SMTP_HOST`、資格情報を `SMTP_USER` / `SMTP_PASSWORD` に。`SMTP_PORT` は 587 (既定。STARTTLS) か 465
5. `MAIL_FROM_DOMAIN` と `SERVICE_NAME` (1〜64 文字) を入れる。どれかが無いと `saas` は起動しない (`SAAS_BASE_DOMAIN` が `localhost` のときだけ、`SMTP_*` が無ければ標準出力に出し、`SMTP_STARTTLS=false` を受ける)
6. 任意: 2 つの ID に別々の configuration set を既定として付ける (送った数・バウンス・苦情を分けて見る。noren は configuration set を選ばない)

- 届かなかったアドレスは SES が抑止リストに入れ、noren は何も持たない。抑止リストのアドレスへのメールは SES が受けてから捨てるので、客から「ログインのコードが届かない」「注文のメールが来ない」と言われたら、SES のコンソールか `aws sesv2 delete-suppressed-destination --email-address <アドレス>` で外す
- SES が断った (上限・1 秒の通数を超えた) ときは、決済の注文のメールは Webhook の 500 で Stripe が再送し、申し込みと予約のメールはログだけ (注文は残り、客は注文のページを持つ)、ログインのメールは送れない (客は送り直す)。失敗のログには SES の答えの文を出さない (宛先が入ることがある)。段階と番号だけ
- 1 通は 40 MB まで。添付は 20 MB まで (base64 で約 27 MB) なので収まる
- `saas` の申し込みと予約は、ログインしてアドレスのある買う人だけ (確かめていないアドレスに送らない)。買う人のログイン (Turnstile) が無ければ、申し込みと予約のボタンは出ない

## Square POS(当日販売、任意)

Square の開発者ダッシュボードでアプリを作り、アプリケーション ID を `SQUARE_APPLICATION_ID` に。
「Point of Sale API」の Web の戻り先(Web callback URL)に `https://shop.example.com/staff/square` を登録する
(別の URL にするなら `SQUARE_CALLBACK_URL`)。スタッフの Android 端末に Square POS アプリを入れ、同じアカウントでログインしておく。
会計の画面は Android の intent で開くので、iOS では使えない(現金の記録は使える)。

## 前段のプロキシ

- `PUBLIC_URL=https://shop.example.com` を必ず入れる。メールのリンク・Stripe の戻り先・QR・OIDC の戻り先と、フォームの `Origin` の確認はこの origin で行い、
  `Host` ヘッダには頼らない(空だとリクエストの Host から作るので、Host を偽られると他人宛のメールに別のドメインのリンクが載る)
- TLS は前段で終え、`X-Forwarded-Proto: https` を付けて渡す(付けないと http として扱い、ログインのクッキーに Secure が付かない)
- アプリは本文の大きさを縛らない(Webhook だけ 1 MB)。管理画面から大きなファイルを送るなら、プロキシ側の本文の上限とタイムアウトを上げる
  (アップロードの進み具合が 100% のあとの「サーバで保存しています」はディスクへの書き込み)
- 予約・申し込みはログイン無しの口で、アプリは同じメールアドレスから 1 時間に 5 件までしか止めない。
  アドレスを変えた連投は止まらないので、前段で IP ごとの回数の制限を付ける(`POST /items/*` に)
- 買う人のログイン (`BUYER_LOGIN=email`) を開くなら、前段が客の IP を必ず付け直すヘッダの名前を `CLIENT_IP_HEADER` に入れる
  (Cloudflare なら `CF-Connecting-IP`。客が値を足せる `X-Forwarded-For` は使わない)。ログインのメールに IP ごとに 1 時間 20 通の上限がかかる。客が自分で付けたヘッダが届く前段では入れない
  (偽の IP で上限を逃れられる)。入れなければ、アドレスごと・店全体の上限だけになる

## データとバックアップ

イメージは chiseled(シェル無し)で、uid 1000:1000 で動く。

| 何を                       | どこ(Docker イメージ)          |
| -------------------------- | ------------------------------ |
| SQLite(商品・注文・設定)   | `/usr/src/app/data/noren.db`   |
| 買う人のログイン(使うとき) | `/usr/src/app/data/control.db` |
| フォームの改ざん防止の鍵   | `/usr/src/app/data/keys`       |
| 商品の画像と送るファイル   | `/usr/src/app/files`           |

鍵は `DB_PATH` と同じフォルダの `keys/` に置く(入れ替えても開いていた画面のフォームが通る)。どれもバックアップする。

鍵の束は証明書で包める(`saas` では必ず)。`DATAPROTECTION_CERT_PATH` に PEM の証明書、`DATAPROTECTION_KEY_PATH` に PEM の RSA の秘密鍵を入れる
(Kubernetes なら `kubernetes.io/tls` の Secret をファイルでつなぐ。自己署名でよい。パスワードつきの PFX は受けない)。
証明書と秘密鍵は鍵の束とは別にバックアップする(無くすと鍵の束を読めず、開いていた画面のフォームとログインの途中が通らなくなる)。
替えるときは、古い証明書と秘密鍵を 1 つにした PEM(`cat tls.crt tls.key`)を `DATAPROTECTION_OLD_CERTS` に入れる(`;` 区切りで いくつでも。読むだけに使う)。
古い鍵が期限 (90 日) を過ぎてから外す。前から包まずに置いてある鍵もそのまま読める。

`saas` では、前段で Cloudflare などがフレームや Origin を書き換えないこと(他所からの `POST` は `Origin` と `Sec-Fetch-Site` で断る)。

SQLite は WAL で動いている。動かしたまま写すなら、ボリュームを別のコンテナにつないで `sqlite3 noren.db ".backup out.db"`
(アプリのイメージには sqlite3 が無い)。VolSync などのスナップショットで写すのでもよい。

DB の形は起動のときに新しい版へ進む。足すだけの版なら前のイメージに戻せる。足すだけで済まない版のあとは前のイメージに戻さない
(版を知るイメージは起動を止めるが、版を持つ前のイメージは確かめない。[`Migrations.cs`](../src/Noren/Data/Migrations.cs))。

複数のプロセスで同じ DB を開くのは、入れ替えの数秒間だけを想定している(`busy_timeout` で待つ)。
台数を増やして同時に動かす作りではない。

## メールが届かないとき

注文のメールは、送る前に注文の `mailedAt` を立ててから送る(同じ Webhook が同時に 2 回届いても 1 通にするため)。
送れなければ戻して Stripe の再送で送り直すが、**送っている途中でプロセスが落ちる**(デプロイの入れ替えなど)と
`mailedAt` が立ったまま残り、再送が来ても送らない。客から「メールが来ない」と言われたら、管理画面の注文でメールの日時を見て、
注文ページのリンク(`/orders/<token>`、DB の `purchase.token`)を直接伝えるか、`mailedAt` を空にしてから Stripe のダッシュボードでそのイベントを再送する。
