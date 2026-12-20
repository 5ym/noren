# SaaS にする計画

**状態: 「第 1 段」と PR 5〜19 は決定で、全部入った (2026-12-06。PR 19 は #191)。「ここから下は未確定」より下は下書きで、作る前にそれぞれ設計のレビューをします。**

noren を、セルフホストのまま、たくさんの店が載る SaaS にもする計画です。

## 決まっていること (持ち主の決定)

- パスワードはどこにも持たない
- 店の管理者は OIDC だけでログインする
- 買う人はメールの確認 (リンクかコード) と OIDC でログインでき、どの方法でも同じ 1 人。`/orders/<token>` のリンクはそのまま使える
- 店ごとに公開の URL・Stripe・メールの差出人を持つ
- セルフホストは今のまま動く

## 原則

- **作りは小さく、画面は少なく、同じ情報を二か所に持たない。**
- **Stripe でできることは Stripe に任せる。** 決済画面 (Checkout)・登録と本人確認 (Account Links)・領収書・返金・不審請求・入金・請求書と税は Stripe の画面とダッシュボードで行い、noren では作り直さない
- **Stripe の状態を noren の表に写さない。** 要るときに Stripe から取るか、ダッシュボードへのリンクを置く。例外は納品を止めるのに要る印 (全額の返金) だけ
- noren が自分でするのは、Stripe が知らないことだけ (納品・ダウンロード・会場での受け渡し・店とログイン)

## 第 1 段の前の形 (main の 3875131)

| もの          | 今                                                                                   | SaaS で困ること                       |
| ------------- | ------------------------------------------------------------------------------------ | ------------------------------------- |
| DB            | SQLite 1 つ (`DB_PATH`)。起動のたびに `CREATE TABLE IF NOT EXISTS`。版の仕組みは無い | 行に店の区別が無い                    |
| DB の読み書き | `Db` は DI の singleton                                                              | 店ごとに `Db` が違う                  |
| ファイル      | `PRODUCTS_DIR/<slug>/`                                                               | 店ごとの置き場が無い                  |
| URL           | `PUBLIC_URL` 1 つ。Host ヘッダは信じない                                             | 店ごとに origin が違う                |
| ログイン      | OIDC の IdP 1 つ、ロールは ID トークン                                               | 店ごとのメンバーの表が要る            |
| 買う人        | 注文ごとのトークンのリンクだけ                                                       | ログインが要る                        |
| 決済          | Stripe のキー 1 組                                                                   | 店ごとにお金の行き先が違う            |
| メール        | SMTP 1 つ                                                                            | 店ごとの差出人と上限                  |
| 返金          | Stripe のダッシュボードで返すが、アプリは知らない                                    | 返した注文がダウンロードできる (今も) |

## 第 1 段 (決定。済み)

`single` (セルフホスト) の中で閉じます。`NOREN_MODE`・control の DB・`saas` のコードはまだ入れません。

| PR             | 中身                                            | 動きの変わり方                                                                                 |
| -------------- | ----------------------------------------------- | ---------------------------------------------------------------------------------------------- |
| 2 (済み、#160) | DB の版 (`Data/Migrations.cs`)                  | 無し (今の DDL が版 1)                                                                         |
| 3 (済み、#161) | `ShopContext`。店のデータをリクエストごとに作る | 無し                                                                                           |
| 4 (済み、#163) | Webhook の注文の引き方と、全額の返金            | 金額の合わない決済で納品しない。全額を返した注文は止まる。Stripe の送り先に足すイベントが 2 つ |

### 決まり (後の段も守る)

1. **DB の変更は足すだけ** (表・既定値のある列・索引を足す。UNIQUE・CHECK・トリガー・既定値の無い NOT NULL の列は古いアプリの書き込みを落とすので足すだけに数えない)。足すだけで済まない変更は `minReader` を上げ、別のリリースにする
2. **店のデータは `ShopContext` からだけ取る。** `Data/` の外で `new Db(` しない
3. **Webhook の本文は信じない。** 注文は Session ID で引き、金額を照らす。返金の状態は Stripe から取り直す

### PR 2: DB の版

- 版は `PRAGMA user_version`。`Migrations.Shop` の i 番目が版 i + 1。前の版は書き換えず末尾に足す
- 版 1 は今の DDL。版を持たない今の DB (0) は、版 1 を流しても変わらず版 1 になる
- 足りない版を古い順に、版ごとに 1 つのトランザクション (`BEGIN IMMEDIATE`) で流し、`user_version` も同じトランザクションで書く。書く権利を取ってから版を読み直す (入れ替えの間に 2 つのプロセスが開いても二度流さない)
- ファイルがアプリより新しいときは何も流さない。足すだけで済まない版 (`Step.Breaking`) は表 `_noren_schema` に `minReader` を書き、アプリの知る版の数がそれより小さければ例外で止まる。PR 2 より前のアプリはこれを読まないので、その版を入れたら PR 2 より前には戻せない (リリースの手順に書く)。第 1 段には無い
- 版の SQL が失敗したら、その版は戻り、起動が止まる
- テスト: 空のファイル・版を持たない DB (データが残る)・二度開く・足りない版だけ流す・失敗で戻る・足すだけの新しい版は古いアプリで開ける・`minReader` が上なら止まる・8 つ同時に開いても各版は 1 回

### PR 3: ShopContext

- `ShopContext` は店の `Db` と商品のフォルダを持つ。`IShopResolver.Current()` が今の店を返す
- `SingleShop` は `builder.Build()` より前に 1 回だけ作り (WAL と版の移行もここで 1 回。失敗すれば起動が止まる)、いつも同じ店 (id `default`) を返す
- 店のデータを使うクラス (商品・設定・注文・控え・ダウンロード・納品・Checkout・Webhook・SMTP の送り手) は scoped。`Db` は DI に登録しない。`Notifier` と `StripeApi` は singleton のまま。`ValidateScopes` と `ValidateOnBuild` を入れる
- テストの DI も `SingleShop` を差し替える (`Db` を singleton で差し替えない)
- テスト: 店のデータのクラスが scoped で `Db` が無い・`Current()` はいつも同じ・ルートのコンテナから取れない・2 つの店に同じ slug の注文を作っても互いに見えない・`src/Noren` の `Data/` の外に `new Db(` が無い・今の単体と e2e が通る

### PR 4: Webhook の注文の引き方と、全額の返金

noren がするのは 2 つだけです。**払っていない決済で納品しない**ことと、**全額を返した注文でダウンロードと受け渡しを止める**こと。
一部の返金・不審請求・入金は Stripe のダッシュボードで扱い、noren には持ちません。管理画面の注文に、ダッシュボードのその決済へのリンクを置きます (`https://dashboard.stripe.com/[test/]payments/<PaymentIntent>`。`test/` はキーが `_test_` を含むとき)。

版 2 で `purchase` に足す列は `paymentIntentId` (索引つき) だけ。状態に `refunded` (返金済み) を足します。

**決済のイベント** (`checkout.session.*`):

- 注文は Session ID だけで引く (`metadata[order]` は使わない。書き写した別の Checkout で注文が進むため)。引けなければ 200 で止めて店に知らせる
- `Checkout.Start` は注文に Session ID を書いてから決済画面の URL を返す (Session ID の無い注文で客が払うことは無い)。`adaptive_pricing[enabled]=false` を送る (換算されると円で照らせない)
- 状態を進める前に、`currency` が `jpy` で `amount_total` が注文の金額と同じかを見る。違えば (無くても) 状態を進めず納品もせず、200 で止めてログと通知を出す (Session ID だけで引くので起きないはずの守り。印や列は持たない)
- `expired`・`async_payment_failed` は金額を見ない (状態を終わらせるだけ)。注文の無い Session のこの 2 つは知らせずに 200
- 支払いの済んだ Session の `payment_intent` を `paymentIntentId` に書く (入っていれば書き換えない)
- 「返金済み」は決済のイベントの再送で戻らない (`CompleteCheckout` は決済前と入金待ちからしか動かさない)

**返金のイベント** (`charge.refunded`・`refund.updated`。`charge.refund.updated` は一部の決済手段でしか来ない):

- 本文の値は使わず `GET /v1/charges/<id>` (`refund.updated` は本文の refund の `charge`) を取り直し、全額か (`refunded`、または `amount_refunded >= amount`) と `payment_intent` を読む
- 注文は `paymentIntentId` で引き、無ければ (版 2 より前の注文) `GET /v1/checkout/sessions?payment_intent=` の Session で引いて `paymentIntentId` を書く。Stripe に聞けなければ 500 (再送で引き直す)。注文の無い決済は 200 で捨てる
- 返金のイベントはプロセスの中の 1 つの錠で 1 つずつ扱い、書いたあとに charge を取り直して、書いた状態と違えば扱い直す (3 回まで。入れ替えの間の別のプロセスの割り込みで古い状態が残らないため)
- 全額なら「返金済み」にする (決済前・入金待ちでも)。メールを送る権利は「支払い済み」の注文でだけ取る (返金済みには送らない)。「返金済み」はダウンロードも受け渡しもできない (「支払い済み」だけを通す今の条件のまま)。一部の返金では何も変えない
- 全額でなくなった (返金が失敗・取り消された) ら、先に Session を取り直し (取れなければ何も変えず 500)、「返金済み」を決済前 (`open`) に戻して、その Session を `completed` と同じ道 (金額の確かめを含む) で評価し直す。評価し直すのは、「返金済み」か、決済前か、支払い済みでまだメールを送っていない注文 (納品が失敗して再送されたときも同じ道を通る)
- 状態を変えたとき (返金済みにした・外した) だけ店に知らせる。客には送らない (Stripe の送信メールの設定で「返金」を入れる。deploy.md に書く)
- deploy.md: 送り先のイベントに `charge.refunded`・`refund.updated` を足し、制限付きキーには Charges の読み取りを足す (動いている店は無いので、上げるときの手順は持たない)

テスト:

- 単体: 書き写した別の Session で進まない・金額や通貨が違う/無い決済で進まず納品しない (コンビニ払いも)・`adaptive_pricing` を送る・URL の前に Session ID を書く・全額で止まる (二度来ても同じ)・書いたあとに状態が変わっていたら扱い直す・本文の嘘より Stripe の状態・一部の返金で変わらない・返金の失敗で支払い済みに戻る・返金済みは決済の再送で戻らない・納品より先の全額の返金でメールを送らず、その取り消しで納品する・`paymentIntentId` の無い注文・注文の無い決済は 200・Stripe に聞けなければ 500・ダッシュボードのリンクの `test/`
- e2e: 払ってから `charge.refunded` を送ると、注文のページが「返金済み」になりダウンロードが 404

## PR 5: ログインの控えをトークンのハッシュで持つ (済み、#166)

DB が漏れても、生きているログインの控えを使えないようにする。`single` だけで閉じ、control の DB は最初に要る PR 6 で作る。

- 版 3 で表 `login` (`tokenHash` が主キー・`subject`・`name`・`role`・`createdAt`・`expiresAt`) を足し、古い `session` の行を全部消す (表は残す。足すだけ)。上げるとみなログインし直す
- クッキー `noren_session` の値は今と同じランダムなトークン。DB には SHA-256 (base64url) だけを書き、引く・消すときもハッシュで引く
- 前の版に戻すと、前の版は `session` を使うのでログインし直すだけ
- テスト: DB にトークンがそのまま無い・クッキーで引ける・ログアウトで消える・切れた控えは通らない・版 3 で古い `session` の行が消える・前の版の DB (版 2) から上げられる

## PR 6: 買う人のメールのログイン (`single`。済み、#167)

`BUYER_LOGIN=email` のときだけ開く。無ければ口も control の DB も無い (今のまま)。買う人は自分の注文の一覧を見られるだけで、`/orders/<token>` は今のまま。

**control の DB**: `CONTROL_DB_PATH` (無ければ `DB_PATH` の横の `control.db`)。版の仕組みは PR 2 と同じで、列は `Migrations.Control`。表は §1 の名前で 3 つ:

- `buyer` (`id`・`email` UNIQUE・`createdAt`)。アドレスは ASCII だけを受け、ASCII の小文字に整えた値で引き、その値へ送る (Unicode の大文字と小文字の変換で別のアドレスと重ならないため)
- `login_challenge` (`id`・`email`・`bindHash`・`codeHash`・`linkHash`・`ip`・`failures`・`createdAt`・`expiresAt`)。使い終わった・置き換えた確認はハッシュを消して使えなくするだけで、行は 24 時間残す (上限を数えるため)
- `session` (`tokenHash` が主キー・`kind` (`buyer`)・`shopId`・`buyerId`・`expiresAt`)。30 日

**画面は `/me` の 1 つだけ。** ログインしていなければアドレスの欄、送ったあとはコードの欄、ログインしていれば自分の注文の一覧 (状態と `/orders/<token>` へのリンク) とログアウト。

流れ:

1. アドレスを POST: 10 分の確認を作り、ランダムな値のクッキー `noren_login` (その確認に結ぶ。DB にはハッシュ) を付け、リンクと 6 桁のコードを 1 通で送る。前の確認は消さない (他人が同じアドレスで頼んでも、本人の確認は生きる。同じブラウザでは `noren_login` が替わるので前の確認は使えない)。答えはいつも「送りました」(アドレスの有無も上限も漏らさない)
2. リンク `/me/link?t=…` は開くだけでは何もせず、ボタンの POST で使う (メールの検査が先に開くため)。`noren_login` のハッシュが確認の `bindHash` と合うときだけ通す。合わなければ「頼んだブラウザで開くか、そのブラウザでコードを入れてください」
3. コードは `noren_login` の確認に対してだけ試せる。比べる前に 1 本の UPDATE で `failures` を 1 増やし、条件に「この確認で 5 回未満」と「同じアドレスの 24 時間の合計が 10 未満」を入れる (増やせなければコードは受けず、リンクだけ。他人がわざと外して本人のコードを止められるが、リンクは使えるので受け入れる)。合っていたら、確認を使えなくする同じトランザクションで 1 戻す (数えるのはまちがいだけ)
4. 通ったら確認を使えなくし、`buyer` を作るか引き、控え `noren_buyer` (30 日。DB にはハッシュ。PR 5 と同じ形) を付ける
5. 注文は `purchase.email` が同じ (大文字と小文字を区別しない) で、作ってから 1 年以内のもの (§4。アドレスの持ち主が替わるため)。「決済前」は出さない

上限 (超えたら確認を作らない。`noren_login` は今のものを残し、無ければ何にも結ばない値を付ける): アドレスへ 1 時間 5 通・24 時間 10 通、店全体で 1 時間 100 通 (いつもかける。アドレスを替え続けて SMTP を使い切られないため)。`CLIENT_IP_HEADER` があれば、そのヘッダの IP から 1 時間 20 回 (前段が必ず付け直すときだけ設定する。deploy.md に書く)。無ければ IP の上限はかけず、起動のときに警告を出す (前段の 1 つの住所を全員で分け合うため)。

ハッシュとトークンは PR 5 と同じ (256 ビットの乱数の SHA-256)。コードのハッシュは確認の id を混ぜ (リンクは 256 ビットなので混ぜない)、比べるのは時間が一定の比較。管理者・スタッフの控え (`noren_session`) とは別のクッキーと別の DB で、互いに通らない。

受け入れたこと (持ち主の判断): 他人がわざと外すと本人のコードがその日止まる (リンクは使える)。メールを送れなかったときも上限に数える。上限に当たったかが答えの速さで分かることがある (アドレスの有無は分からない)。

テスト:

- 単体: `BUYER_LOGIN` が無いと `/me` は 404 で control.db を作らない、リンクは別のブラウザ (`noren_login` が無い・違う) では通らない、GET では使われない、期限・使い回し、コードの 5 回 (同時に 20 本送っても 5 回まで) と 24 時間の 10 回 (送り直しても数える)、アドレスの上限 (1 時間と 24 時間。送り直しても数える。超えたあとも前のコードで入れる)、IP の上限はヘッダがあるときだけ、答えがアドレスの有無と上限で変わらない、他人の注文と 1 年より前の注文が見えない、ASCII でないアドレスを断る、店全体の上限、`noren_buyer` で `/admin` に入れない・`noren_session` で `/me` の注文が見えない
- e2e: アドレスを入れ、偽の SMTP のメールのコードでログインし、自分の注文だけが一覧に出る。リンクでもログインできる

## PR 7: 買う人の OIDC (`single`。済み、#168)

`BUYER_OIDC_ISSUER`・`BUYER_OIDC_CLIENT_ID`・`BUYER_OIDC_CLIENT_SECRET` (と、ボタンに出す名前の `BUYER_OIDC_NAME`) がそろい、`BUYER_LOGIN=email` のときだけ開く (メールで確かめる道が要るため。無ければ起動のときに警告して閉じる)。**IdP の `email` もロールも読まない** (§4: `BUYER_OIDC_*` は決してアドレスでつながない)。scope は `openid` だけ。

- control の版 2: `buyer` を作り直す (`email` は NULL を許し UNIQUE のまま、128 ビットの乱数の `key` (NOT NULL UNIQUE、既定値は `randomblob` の式なので PR 6 のイメージの INSERT でも入る) と `mergedInto` を足す。`session` は消して作り直す。ログインし直しになるだけ)。`buyer_identity` (`issuer`・`subject` が主キー・`buyerId`・`createdAt`) と `login_challenge.linkBuyerId` を足す
- 店の版 4: `purchase.buyerKey` を足す。店の DB に書くのは `buyer.key` だけで、整数の id は出さない (control を作り直して id が振り直されても、他人の注文にならない)
- `/me` のボタン → `/me/oidc` (管理者と別のスキーム、戻りは `/me/oidc/callback`)。プロトコルと署名の確かめ方は管理者の OIDC と同じ組み立てを使う。通ったら `OnTokenValidated` の中で `buyer_identity` から `buyer` を引くか、アドレスの無い `buyer` を作り、`noren_buyer` を付けて `HandleResponse()` で止める (**管理者の控え `SessionAuthHandler` には決して渡さない**)
- **注文に結ぶ (a)**: 決済や予約のときに `noren_buyer` が通れば、注文の `buyerKey` に書く (メールのログインの人も同じ)
- **アドレスをつなぐ (b)**: アドレスの無い `buyer` の控えが OIDC から戻って 10 分以内なら、`/me` に「(名前) のアカウントにアドレスをつなぐ」として PR 6 と同じアドレスの欄を出し、確認の `linkBuyerId` に今の `buyer` を書く。10 分を過ぎたら欄は出さない (共用の端末に残った前の人の控えに、後の人のアドレスがつながらないため)。コードかリンクが通ったとき、`linkBuyerId` が今の控えの `buyer` と同じで、まだ 10 分のうちなら、ログインし直す代わりに次のようにする (でなければつながず、メールの人にも替えずにそう伝える):
  - そのアドレスの `buyer` が無ければ、今の `buyer` にアドレスを書く
  - あれば、今の `buyer` の `mergedInto` をそちらにし (消さない。店の DB は書き換えない)、そちらの控えを付け直す。OIDC でログインしたときも、控えを引くときも `mergedInto` の先を使う (まとめた人の古い控えでつなぎ直せない)。つなぐ・まとめる UPDATE は `email IS NULL AND mergedInto IS NULL` のときだけ。アドレスのある `buyer` はまとめる先にしかならないので、たどるのは 1 段だけ
  - つないだアドレスは替えない
- 一覧は PR 6 の条件か、`buyerKey` が自分か自分にまとめた `buyer` の `key` のもの (こちらは 1 年で切らない)

テスト: 単体 (IdP の `email` が既にある `buyer` と同じでもつながない、ID トークンに `role: admin` があっても `noren_session` はできない、同じ `sub` は同じ `buyer`、別の `issuer` の同じ `sub` は別、つなぐとまとめる、OIDC から 10 分を過ぎた控えではつながない、`linkBuyerId` の違う控えではつながない、まとめた人の古い控えではつながない、版 2 の DB に PR 6 の INSERT で `buyer` を作れて `key` が入る、他人の `buyerKey` の注文は見えない、版 2 で前の `buyer` が残る)。e2e (偽の IdP でログイン → 買うと一覧に出る → コードでアドレスをつなぐとアドレスの注文も出る)。

## PR 8: `saas` の土台 (済み、#169)

`NOREN_MODE=saas` で、Host から店を決め、店ごとの DB とフォルダを読む。この PR の `saas` は検証用で、店を作る道はコード (`Shops.Create`) とテストだけ (登録は PR 12)。`single` の動きは変わらない。

- **設定**: `NOREN_MODE` が無いか `single` なら今のまま、`saas` で切り替え、ほかの値では起動しない。`saas` は `SAAS_BASE_DOMAIN` (`host` か `host:port`。小文字で、スキーム・パス・末尾の点は無い) が無いと起動しない。店の origin は `https://<slug>.<SAAS_BASE_DOMAIN>` (host が `localhost` のときだけ http)。`MAIL_FROM_DOMAIN` はメールの PR 16 から要る
- **店ごとに分けていない設定は `saas` で受けない**: `PUBLIC_URL`・`OIDC_ISSUER`・`BUYER_LOGIN`・`BUYER_OIDC_ISSUER`・`STRIPE_SECRET_KEY`・`STRIPE_WEBHOOK_SECRET`・`SQUARE_APPLICATION_ID`・`SQUARE_CALLBACK_URL`・`SMTP_HOST`・`MAIL_FROM`・`SHOP_MAIL_TO`・`NOTIFY_WEBHOOK_URL` のどれかがあれば起動しない。なので管理画面・スタッフ画面・`/me` は閉じ (404)、オンライン決済は無く、メールは標準出力に出る。それぞれを店ごとにする PR で開ける。見本の商品は入れない。`PUBLIC_URL` が要るという起動の確かめは `single` だけ
- **control の版 3**: `shop` (`id` 主キー・`slug` NOT NULL UNIQUE が正式な slug・`createdAt`) と `shop_slug` (`slug` 主キー・`shopId`・`createdAt`)。`shop_slug` は使った slug を全部持ち、行を消さない (一度使った slug は別の店に渡さない)。`id` は 128 ビットの乱数の小文字 16 進 (slug は変わるので、パスと `ForBackground` には `id` を使う)
- **slug**: `^[a-z0-9](?:[a-z0-9-]{0,30}[a-z0-9])?$` で `--` を含まない (`xn--` を断る)。予約語 (`www`・`app`・`auth`・`account`・`admin`・`api`・`mail`・`static`) は断る。`Create(slug)` と `Rename(id, slug)` は 1 つのトランザクションで、`shop_slug` に別の店の行があれば断る (自分の古い slug には戻れる)
- **置き場**: 店は `SHOPS_DIR/<id>/noren.db` と `SHOPS_DIR/<id>/products/`。`SHOPS_DIR` の既定は `DB_PATH` の横の `shops/`、control は今の `CONTROL_DB_PATH`、`saas` では DataProtection の鍵を control の横の `keys/` に置き (`single` は今の `DB_PATH` の横のまま)、`DB_PATH` のファイルと `PRODUCTS_DIR` を使わない。`id` は開く前に形を確かめる (パスを外へ出さない)。店の `Db` はプロセスで 1 つを使い回す (版の移行は初めて開いたときに 1 回)
- **入口 (`UseShop`)**: `UseForwardedHeaders` のすぐ後、認証より前。`/api/health` だけは店を決めずに入口がそのまま答える (後ろの門番は店を使うので通さない)。Host (小文字にし、port 込み) が `<label>.<SAAS_BASE_DOMAIN>` で、`label` が slug の形のときだけ `shop_slug` を引く。引けなければ (base そのもの・予約語・入れ子・末尾の点・port 違いも) 本文つきの 404 (店を使う `/not-found` の画面は出さない)。正式でない slug なら、正式な origin + パス + クエリへ 301 (`Cache-Control: no-store`。古い slug に戻した店で、ブラウザに残った 301 が輪にならないため)。正式なら `ShopContext` (`Origin` は control の slug から組む) を `HttpContext.Items` に置く。`single` も同じ入口で、いつも同じ店を置く
- **`ShopContext` (scoped)** は `HttpContext.Items` の店からだけ作り、無ければ例外。`Site.Origin` とフォームの `Origin` の確認は、店の `Origin` があればそれ (`saas`)、無ければ今の `PUBLIC_URL` の道 (`single`)
- **`IShopResolver.ForBackground(shopId, reason)`**: Host 以外で店を開く唯一の道。`shop` の行に無い id (`single` は `default` 以外) は例外。`saas` は開く前に id と理由をログに残す。呼んでよい型は構成のテストの一覧で縛る (今は無い)

テスト (店をまたがないことを先に):

- 単体: 同じ slug の商品・注文・設定を持つ 2 つの店が Host ごとに分かれる、Host の判定 (大文字・port 違い・入れ子・末尾の点・base そのもの・予約語・知らない slug は店にならない。古い slug はパスとクエリを保って 301)、slug の規則と、使った slug を別の店に渡さない (名前を替えたあとも)、置き場が `id` で分かれ形の違う `id` は開かない、`ForBackground` は知らない id で例外、`ForBackground` を呼ぶ型の一覧、`saas` の設定の検査 (無い・ほかの値・分けていない設定)、今の単体と e2e (`single`) が通る
- e2e: `saas` のアプリをもう 1 つ上げ、店 a と b に別の商品を入れる。`a.localhost` には a の商品だけが出て、b の商品のページと画像は a で 404。名前を替えた店の古い slug は新しい slug へ 301 (パスとクエリを保つ)。知らない slug・base・`auth.` は 404 で、`/api/health` は 200。`/admin` と `/me` は 404

## PR 9: `saas` のクッキーと CSRF (済み、#170)

店どうしは same-site なので、`saas` ではクッキーを兄弟の店から守り、他所からの要求を Origin と Fetch Metadata で断る (§2)。`single` で変わるのは、枠の禁止・Square の 1 回きりの値・DataProtection の証明書 (任意)・`/me` の `Referrer-Policy` だけ。

- **クッキー**: 名前と属性はアプリのクッキー (`noren_session`・`noren_buyer`・`noren_login`) もフォームの改ざん防止のクッキーも 1 か所で決める。`saas` (要求に店の `Origin` がある) では名前に `__Host-` を付け、`Secure`・`Path=/`・`Domain` 無し。要求が http でも `Secure` を付ける (本番は前段で https。`*.localhost` のブラウザは http でも受ける)。改ざん防止のクッキーは `__Host-noren_af` (`SameSite=Strict` のまま)。`single` は今の名前と属性のまま。OIDC のハンドラのクッキーは `saas` にまだ無い (OIDC を開ける PR 10 で同じ形にする)
- **他所からの要求 (`saas`)**: GET と HEAD 以外は、`Origin` があれば店の正式な origin と同じときだけ、無ければ `Sec-Fetch-Site` が `same-origin` のときだけ通し、ほかは 403 (`Origin: null` も。なのでフォームのある画面は `Referrer-Policy: no-referrer` にせず、`/me` は `same-origin` にする)。外す口は 1 か所の一覧で、今は `/api/stripe/webhook` だけ (サーバーからの要求で、中は署名で守る。SES の知らせは PR 16 で足す)。置き場所は `UseShop` のすぐ後 (店の origin が要る。古い slug の 301 はその前で、状態を変えない)
- **GET で状態を変える口 (`saas`)**: `/staff/square` へは、メソッドによらず `Sec-Fetch-Dest` が `document` でないと 403 (画像や fetch で踏ませない)。OIDC の戻り (`/login/callback`・`/me/oidc/callback`。PR 10a の `/login/complete` も) は state・nonce・PKCE (引換券は 1 回きりと bind のクッキー) でも結ばれているので、`Sec-Fetch-Dest` があって `document` でないときだけ 403 (Fetch Metadata を送らない Safari 16.4 より前でもログインできる)。IdP からのログアウトの口 (`/signout-oidc`) は GET で控えを消せるので閉じる。パスは大文字と小文字と末尾の `/` を区別しない (ルーティングと同じ)。上と同じ所で確かめる
- **枠の禁止 (`single` でも)**: 全部の応答 (入口の 404 と `/api/health` も) に `Content-Security-Policy: frame-ancestors 'none'` と `X-Frame-Options: DENY`。`UseForwardedHeaders` のすぐ後 (`UseShop` の前) で付ける。改ざん防止が付ける `SAMEORIGIN` は止める
- **`/staff/square` の 1 回きりの値 (`single` でも)**: 当日販売で Square の注文を作るとき 256 ビットの乱数を作り、そのハッシュを注文に書き (店の版 5 `purchase.squareNonce`)、`REQUEST_METADATA` を `<番号>.<値>` にする。戻りは、番号の注文が当日販売の Square で、値のハッシュが合う (時間が一定の比較) ときだけ済ませる。済んだ注文への同じ戻り (再読み込み) は済んだと出すだけで、取り消し・期限切れの注文には出さない。上げる前に作った会計待ちは値が無いので戻りで済まない (会計をやり直す)
- **DataProtection の証明書**: `DATAPROTECTION_CERT_PATH` (PEM の証明書) と `DATAPROTECTION_KEY_PATH` (PEM の RSA の秘密鍵) で鍵の束を包む (`ProtectKeysWithCertificate`)。片方だけ・読めない・証明書と鍵が合わない・RSA でないときは起動しない。`saas` では無いと起動しない。`single` は任意で、無ければ今のまま。替えるときは古いものを `DATAPROTECTION_OLD_CERTS` (`;` 区切りで、1 つが証明書と秘密鍵を 1 つにした PEM) に入れ、`UnprotectKeysWithAnyCertificate` で読むだけに使う。古いものは、それで包んだ鍵で守ったものが要るあいだ外さない (DataProtection は鍵を包み直さない。今は鍵の寿命の 90 日。長く残す秘密を置く PR では、外す前に包み直す手順を決める)。前から包まずに置いてある鍵もそのまま読める。パスワードつきの PFX は受けない。deploy.md に書く

テスト:

- 単体: 枠の 2 つのヘッダが店の画面・入口の 404・`/api/health` に付く (`single` と `saas`)。`saas` の POST・PUT・DELETE は、同じ origin の `Origin` か、`Origin` が無く `Sec-Fetch-Site: same-origin` なら通り、別の店の origin・`null`・`same-site`・どちらも無いものは 403。`/api/stripe/webhook` はヘッダが無くても通る。`saas` の一覧の口は `Sec-Fetch-Dest` が `image`・大文字のパス・末尾の `/` で 403、`document` で通り、無いときは `/staff/square` だけ 403。`single` は `Origin` の無い POST が今のまま通る。`saas` のクッキーは `__Host-` で http でも `Secure`、`single` は今の名前。Square は値の違う・無い戻りで済まず、合う戻りで済み、2 度目は済んだと出す。DataProtection は証明書で包んだ鍵の束に平文の鍵が無い、古い証明書を `DATAPROTECTION_OLD_CERTS` に入れれば新しい証明書でも前の値を読め、入れなければ読めない、設定の誤り (片方だけ・鍵が合わない・RSA でない・`saas` で無い) で起動しない
- e2e: `saas` の店で無料の商品を申し込める (改ざん防止の `__Host-` のクッキーが http の `*.localhost` で通る)。`saas` の応答の `Set-Cookie` がみな `__Host-` で `Secure`。別の店の `Origin` の POST は 403。`single` の Square の e2e は `<番号>.<値>` で済む

## PR 10a: 店の管理者のログイン (`auth.` と引換券・Google・`member`・`IMembership`。済み、#171)

`saas` で管理画面とスタッフ画面を開ける。IdP は Google だけで、Microsoft は PR 10b。メンバーを足す道はコード (`Admins.AddMember`) とテストだけ (招待と登録は PR 12)。`single` の動きは変わらない。

- **設定**: `GOOGLE_CLIENT_ID`・`GOOGLE_CLIENT_SECRET` (`saas` だけが読む)。無ければ管理画面とスタッフ画面は今のように 404 で、起動のときに警告する。`GOOGLE_ISSUER` は偽の IdP のためだけで、`SAAS_BASE_DOMAIN` が `localhost` のときしか受けない (起動しない。人の鍵は発行元を含まないので、偽の発行元が本番に残ると好きな `sub` で既にいる人になれるため)。既定は `https://accounts.google.com` で、そのときだけ `iss` の `accounts.google.com` も受ける。Google に登録する戻り先は `https://auth.<SAAS_BASE_DOMAIN>/oidc/google` (deploy.md に書く)
- **control の版 4**: `admin_user` (`id`・`provider`・`subject`・`name`・`createdAt`、`(provider, subject)` UNIQUE)・`member` (`shopId`・`userId`・`role` は `owner`・`admin`・`staff`・`createdAt`、主キー `(shopId, userId)`)・`login_ticket` (`tokenHash` が主キー・`kind`・`shopId`・`bindHash`・`userId`・`expiresAt`) を足し、`session` に `userId` を足す。人の鍵は `(provider, subject)` で、Google は `sub` (アドレスは読まない)。`provider` は設定の名前 (`google`) で、`iss` の書き方の揺れに依らない
- **`IMembership`**: 門番・`/logout`・画面の名前は、今の人を `IMembership` から読む。`single` は今の `Sessions` と `OIDC_*` のロールのまま。`saas` は control の `session` を **トークンのハッシュ・今の店・種類 `admin`** の 3 つで引き、役は毎回 `member` から引く (外せばすぐ通らない。外すときはその人のその店の控えも同じトランザクションで消し、足し直しても古い控えは生き返らない)。`owner` と `admin` は管理画面とスタッフ画面、`staff` はスタッフ画面だけ。控えは 7 日 (`single` と同じ。PR 12a で 12 時間)。クッキーは `__Host-noren_session` (PR 9 の形)

流れ (§2 の窓口):

1. 店の `/login` (GET) は Google のボタンだけの画面で、ボタンは POST `/login/start` (`to` つき。PR 9 の門が Origin を確かめる)。店は 256 ビットの乱数のクッキー `__Host-noren_handoff` (10 分。PR 11a で 30 分・生きていれば値を使い回す) を付け、`<auth>/start?shop=<店の id>&bind=<そのハッシュ>&to=<SafeReturn(to)>` へ 303
2. `auth.<SAAS_BASE_DOMAIN>` (port 込み) の要求は、店の入口 (`UseShop`) より前の別の枝で扱い、`/start` と `/oidc/google` のほかは 404。店のデータも店のクッキーも読まない。店の Host の `/oidc/*` は 404。`/start` は `shop` が control の `shop` にあり `bind` が 43 文字の base64url のときだけ Google へ (`prompt=select_account`。shop・bind・to はハンドラの state に入る)。ほかは 400。ハンドラのクッキー (相関・nonce) は `__Host-`・`Secure`・`Path=/`・`SameSite=Lax`。戻り先 (`redirect_uri`) は `SAAS_BASE_DOMAIN` から組む (Host から組まない)
3. 戻りで ID トークンを PR 7 と同じ組み立てで確かめたら、`admin_user` を `(provider, sub)` で作るか引いて `name` を書き替え、60 秒・1 回きりの引換券 (256 ビット。DB にはハッシュ) を作り、**state の shop の control の slug から組んだ正式な origin** の `/login/complete?t=<券>&to=<to>` へ送る。auth は控えを持たない (毎回 IdP を通す)
4. 店の `/login/complete` (PR 9 の OIDC の戻りと同じ扱い。`Sec-Fetch-Dest` があって `document` でないときだけ 403。Fetch Metadata を送らない古いブラウザでもログインできる) は、券を 1 本の `DELETE … RETURNING` で消してから確かめる (外れた券も二度と使えない): 期限内・`shopId` が今の店・`kind` が `admin`・`bindHash` が `__Host-noren_handoff` のハッシュと同じ (時間が一定の比較)。`__Host-noren_handoff` は結果によらず消す。通れば、今の店の `member` に居るときだけ前の控えを消して控えを作り、`SafeReturn(to)` (無ければ役の画面) へ。居なければ 403「この店のメンバーではありません」。ほかの外れは 403「ログインをやり直してください」
5. `/logout` (POST) は control の控えを消す
6. `to` は `SafeReturn` を通す。`/` で始まり、`//` で始まらず、`\` と制御文字 (U+0000〜U+001F・U+007F) を含まないものだけ (ブラウザはタブと改行を取り除くので `/%09/evil` が `//evil` になる)。ASCII でない文字は UTF-8 の `%XX` にする (Location に書けず、券を使ったあとで 500 になるため)。`single` の `/login` も同じ

テスト:

- 単体: 券は 1 回きり (2 度目は通らない)・60 秒で切れる・別の店・別の `bind`・クッキーの無い要求では通らず、どれも券は消える。控えは別の店と別の種類で通らず、`member` を外すとすぐ通らない。`staff` は `/admin` で 403。`auth.` の Host は `/start` と戻りのほかは 404 で、店の Host の `/oidc/google` は 404。`/start` は知らない店・形の違う `bind` で 400。券は `to` に別の origin を入れても state の店の正式な origin へ送られ、`to` は店の中のパスだけ (`/%09/x`・`/%0a/x`・`/\x` は `/`)。外して足し直したメンバーの古い控えは通らない。偽の Google で通しで (Host ヘッダを付けて)。`single` の今のテストが通る
- e2e: `a.localhost` の `/admin` → ボタン → 偽の Google → `/admin` が開く。同じブラウザで `b.localhost` の `/admin` はログインの画面のまま (a のメンバーだけ)。使った券の URL をもう一度開くと 403

## PR 10b: 店の管理者の Microsoft (`common`。済み、#173)

`saas` の管理者のログインに Microsoft (Entra ID の `common`。職場・学校のアカウントと個人の Microsoft アカウント) を足す。窓口・引換券・`member`・控えは PR 10a のまま。`single` は変わらない。

- **設定**: `MICROSOFT_CLIENT_ID`・`MICROSOFT_CLIENT_SECRET` (`saas` だけが読む)。`MICROSOFT_ISSUER` は偽の IdP のためだけで、`GOOGLE_ISSUER` と同じく `SAAS_BASE_DOMAIN` が `localhost` のときしか受けない。既定は `https://login.microsoftonline.com/common/v2.0`。Google か Microsoft のどちらかがあれば管理画面とスタッフ画面を開け、両方無ければ今のように 404 と警告。戻り先は `https://auth.<SAAS_BASE_DOMAIN>/oidc/microsoft`。Google と同じく毎回 `prompt=select_account` (会場の共用の端末で、前の人の Microsoft のセッションで入らないため)
- **発行元**: `common` の discovery の `issuer` は `https://login.microsoftonline.com/{tenantid}/v2.0` で、`iss` はトークンごとにテナントが違う。ハンドラの `IssuerValidator` を `AadIssuerValidator` (Microsoft.IdentityModel.Validators) にする: トークンの `tid` を discovery の `issuer` に埋めたものが `iss` と同じときだけ通す (v1 の `sts.windows.net` の発行元は通さない)。jwks の鍵に `issuer` があれば、それもトークンのテナントと合うときだけ通す (`EnableAadSigningKeyIssuerValidation`)。discovery はハンドラと同じ 1 つの `ConfigurationManager` から読む (`AadIssuerValidator` には、そのマネージャを返す provider を渡す。v1 用の別のマネージャを作らせない。http は loopback のときだけ)
- **人の鍵**: `(microsoft, "<tid>:<oid>")`。`sub` はアプリの登録ごとに違うので使わない。`tid` か `oid` が無い・空なら断る。アドレスは読まない (同じ人が Google と Microsoft で入ると別の `admin_user`)。名前は `name`
- **画面**: `/login` は設定のある IdP のボタンを並べる。ボタンは POST `/login/start` に `provider` (`google`・`microsoft`) を付け、店はそれを auth の `/start?provider=` へ渡す。`provider` が無ければ `google` (上げる前に開いた画面のボタン)。設定の無い・知らない値は 400。ほかは PR 10a のまま
- **deploy.md**: Entra の登録 (アカウントの種類は「任意の組織のディレクトリ内のアカウントと個人の Microsoft アカウント」・Web の戻り先・クライアントシークレットの期限 (最長 2 年) と替え方・`openid profile` で `tid`・`oid`・`name` が ID トークンに載る)

テスト:

- 単体: 偽の Microsoft (discovery の `issuer` が `{tenantid}` の形、トークンに `tid` と `oid`) で通しで入れ、鍵は `<tid>:<oid>`。同じ `oid` で別の `tid` は別の人。`iss` のテナントと `tid` が違う・`tid` か `oid` が無い・jwks の鍵の `issuer` が別のテナント・v1 の発行元のトークンは断る。`MICROSOFT_ISSUER` は `localhost` のときだけ。`provider` の知らない値・設定の無い IdP は 400 で、無ければ Google。Microsoft の authorize に `prompt=select_account`。Microsoft だけの設定でもボタンが出て開く
- e2e: `a.localhost` の `/admin` → Microsoft のボタン → 偽の Microsoft → `/admin` が開く

## PR 11a: 買う人を `auth.` に載せる (メール・Turnstile・30 日の控え・初めての店の確認。済み、#174)

`saas` で `/me` を開ける。ログインは `auth.<SAAS_BASE_DOMAIN>` で PR 6 のメールの確認をそのまま使い、PR 10a の引換券で店へ渡す。IdP (Google・Microsoft) とアドレスでつなぐ表 (§4) は PR 11b、Apple は後。`single` は変わらない。`saas` のメールは PR 16 から SES で送る。

- **設定**: `TURNSTILE_SITE_KEY`・`TURNSTILE_SECRET_KEY` (`saas` だけが読む)。両方無ければ買う人のログインは閉じ (店の `/me` と auth の `/buyer*` は 404)、起動のときに警告する。片方だけなら起動しない。`TURNSTILE_VERIFY_URL` は偽の検証のためだけで、`SAAS_BASE_DOMAIN` が `localhost` のときしか受けない (既定は `https://challenges.cloudflare.com/turnstile/v0/siteverify`)。運用者は Cloudflare で Turnstile のウィジェットを作り、ホスト名に `auth.<SAAS_BASE_DOMAIN>` を入れる (deploy.md)
- **control の版 5** (足すだけ): `login_challenge` に `shopId`・`handoffHash`、`login_ticket` と `session` に `authHash` (`session(authHash)` に索引)、`buyer_consent` (`buyerId`・`shopId` が主キー・`createdAt`)・`provision_log` (`id`・`buyerId`・`shopId`・`createdAt`。書くときに 3 年より前の行を消す)。`login_ticket.userId` は種類が `buyer` なら `buyer` の id

流れ:

1. 店の `/me` は、控えが無ければ「ログイン」のボタンだけ (POST `/me/start`)。店は PR 10a と同じ `__Host-noren_handoff` を付け、`<auth>/buyer?shop=<店の id>&bind=<そのハッシュ>` へ 303。控えがあれば注文の一覧とログアウト (PR 6・7 のまま)。`saas` の `/me/link` と `/me/oidc` は 404
2. auth の `GET /buyer` は、`shop` が control の `shop` にあり `bind` が 43 文字の base64url のときだけ (ほかは 400)。auth の控え (`__Host-noren_buyer`、種類 `auth`・`shopId` は空・30 日) があり、その買う人にその店の `buyer_consent` があれば黙って券を出す。控えがあって `buyer_consent` が無ければ確認の画面 (「<店の host> に x@… を知らせてログインします」のボタンと「別のアドレスで」)。控えが無ければアドレスの欄と Turnstile (「<店の host> にログインし、アドレスをこの店に知らせます」と書く)
3. アドレスの POST (`/buyer/email`。`shop`・`bind` は隠しの欄で、2 と同じく確かめ直す) は、Turnstile を確かめてから PR 6 の `Start` を呼び、確認の行に `shopId` と `handoffHash` (= `bind`) を書く。Turnstile が通らなければ確認を作らず「確認できませんでした。もう一度お試しください」。上限と答え (いつも「送りました」と、いつもコードの欄) は PR 6 のまま。ただし店全体の 1 時間 100 通は確認の行の `shopId` ごとに数える (`single` は `shopId` が無い行どうし。1 つの店への濫用で、ほかの店のログインを止めないため)。プラットフォーム全体では断らない (`shop` は送る人が選べるので、全体の上限は誰でも全部の店を止められる。送る量の守りは SES の PR 16 で決める)。メールのリンクは `<auth>/buyer/link?t=…`
4. コード (`POST /buyer/code`) とリンク (`GET /buyer/link` は画面だけ、`POST /buyer/link` で使う) は PR 6 と同じ確かめ方 (auth の `__Host-noren_login` に結ぶ)。コードを受けるのは、`__Host-noren_login` の生きている確認の `shopId`・`handoffHash` が隠しの欄の `shop`・`bind` と同じときだけ (別の店で頼んだ確認のコードで、別の店へ戻さない)。`GET /buyer` がコードの欄を出すのも同じときだけ (アドレスの POST の答えは 3 のとおりいつも出す)。戻る店と `bind` は確認の行のものを使う。通ったら `buyer` を作るか引き、前の auth の控えを消して (下の「auth の控えを消す」) 新しい auth の控えを作り、その店の `buyer_consent` を書き (その店のためにアドレスを入れたので)、券を出す
5. 確認の画面のボタン (`POST /buyer/consent`。`shop`・`bind` は隠しの欄で、2 と同じく確かめ直す) は、auth の控えが生きているときだけ `buyer_consent` を書いて券を出す。「別のアドレスで」(`POST /buyer/logout`) は auth の控えを消して (下の「auth の控えを消す」)、同じ `shop`・`bind` のアドレスの欄を出す
6. 券は PR 10a の `login_ticket` (60 秒・1 回きり・DB にはハッシュ)。種類 `buyer`・`userId` は買う人 (まとめた人はまとめ先)・`authHash` は出したときの auth の控えのハッシュ。送り先は control の slug から組んだ店の正式な origin の `/me/complete?t=<券>`
7. 店の `GET /me/complete` は PR 10a の `/login/complete` と同じ確かめ方 (1 本の `DELETE … RETURNING` で先に消す・期限・今の店・種類 `buyer`・`__Host-noren_handoff` のハッシュ。`__Host-noren_handoff` は結果によらず消す)。券の `authHash` の auth の控えが生きているときだけ通す (券のあとにログアウトや「別のアドレスで」があれば 403)。通れば前の買う人の控えを消し、店の控え (種類 `buyer`・券の `authHash`・期限は 30 日と auth の控えの期限の早いほう) を作り、`provision_log` に書いて `/me` へ。外れは 403「ログインをやり直してください」
8. 店のログアウトは、その控えと、その `authHash` の auth の控えを消す (下の「auth の控えを消す」)

**auth の控えを消す** (4 の置き換え・5 の「別のアドレスで」・8 のログアウトのどれも): その auth の控えと、`authHash` がそれと同じ控え (そこから入った店の控え) を 1 つのトランザクションで消す (共用の端末で人が替わったあと、前の人の店の控えが残らないため)。

**`__Host-noren_handoff`** (管理者と買う人で 1 つ) は 30 分。`/login/start` と `/me/start` は、生きているものがあれば値を替えずに期限だけ延ばす (ログインを押し直しても、待っているコードが外れないため。1 回きりは券が守る)。PR 10a の 10 分と、押すたびに値を替えることを、これで置き換える

守り:

- auth の POST は PR 9 の門と同じ確かめ (`Origin` が auth の origin と同じか、無ければ `Sec-Fetch-Site: same-origin`。ほかは 403)。`GET /buyer` は券を出すことがあるので、`/login/complete` と同じく `Sec-Fetch-Dest` があって `document` でないとき 403。店の `/me/complete` も同じ一覧に入れる
- auth のクッキーは店と同じ形 (`__Host-`・`Secure`・`Path=/`・`SameSite=Lax`)。auth の枝は要求に `saas` の印を置き、`Guard.Saas` はそれも見る (クッキーの名前と属性は今の 1 か所の helper のまま)。auth の要求は店のデータも店のクッキーも読まない (店は host だけで示す)
- Turnstile は、答え (`cf-turnstile-response`) が 1〜2048 文字で、siteverify (`secret`・`response`、`CLIENT_IP_HEADER` があれば `remoteip`) の答えが `success` 真・`action` が `buyer-login`・`hostname` が auth の host (port を除く) のときだけ通す。Cloudflare に届かない・10 秒で答えない・形が違うときも通さない
- 券に入れるのは買う人の id だけ。店はアドレスを control の `buyer` から引き、店の Host の画面でだけ出す

テスト:

- 単体: Turnstile (偽の検証で通る。`success` が偽・`action` や `hostname` が違う・届かない・空や長すぎる答えでは確認を作らない。`TURNSTILE_VERIFY_URL` は `localhost` のときだけ・片方だけで起動しない・無ければ `/me` と `/buyer` が 404)。通しで (Host ヘッダを付けて): 店の `/me/start` → auth → コード → 券 → 店の `/me` に自分の注文。リンクでも。初めての店は確認の画面で、黙って券を出さない。確認した店は黙って出す。券は別の店・別の `bind`・種類 `admin` の券で買う人の控えにならず、買う人の券で管理者の控えにならない。auth の他所からの POST は 403。auth の `Set-Cookie` はみな `__Host-` で `Secure`。券のあとにログアウトすると券で入れない。店ごとの上限 (別の店の確認は数えない)。店のログアウトで auth の控えとほかの店の控えも消える。`provision_log` に書く。`saas` の `/me/link` は 404。`single` の今のテストが通る
- e2e: `a.localhost` の `/me` → ログイン → auth でアドレス (Turnstile のスクリプトは Playwright で偽に差し替え、検証は偽の siteverify) → 標準出力のメールのコード → a の `/me`。続けて `b.localhost` の `/me` → ログイン → 確認の画面 → 押すと b の `/me`

## PR 11b: 買う人の Google・Microsoft (`auth.`) と、アドレスでつなぐ表 (済み、#175)

`saas` の auth の買う人の窓口に Google と Microsoft を足し、§4 の表のときだけアドレスでつなぐ。PR 7 の「アドレスをつなぐ (b)」を `saas` でも使えるようにする。Apple は後。`single` は変わらない。control の版は 5 のまま (表も列も足さない)。

- **設定**: 管理者と同じ `GOOGLE_*`・`MICROSOFT_*` (同じクライアント。`*_ISSUER` の縛りも PR 10a・10b のまま)。買う人のログインが開いていて (Turnstile)、その IdP の設定があるときだけ使える。スキームは管理者と別 (`buyer-google`・`buyer-microsoft`) で、戻り先は `https://auth.<SAAS_BASE_DOMAIN>/oidc/buyer-google`・`/oidc/buyer-microsoft` (運用者がクライアントに足す。deploy.md)。scope は Google が `openid email`、Microsoft が `openid profile`。毎回 `prompt=select_account`。発行元の確かめ方 (Microsoft は `AadIssuerValidator`)・署名・ハンドラのクッキー・戻り先を設定から組むことは PR 10a・10b と同じ
- **人の鍵**: `buyer_identity` の `issuer` に設定の名前 (`google`・`microsoft`。URL でないので `single` の `BUYER_OIDC_ISSUER` と重ならない)。`subject` は管理者と同じ (Google は `sub`、Microsoft は `<tid>:<oid>`)
- **つなげるアドレス** (§4 の表): Google だけ。ID トークンの `email_verified` が JSON の `true` で、`email` が `Buyers.Normalize` を通り、そのドメイン (`@` の後ろ) が `gmail.com` か、`hd` と同じ (ASCII の大文字と小文字を区別しない) ときだけ。Microsoft はアドレスを読まない

流れ:

1. auth のアドレスの画面 (11a の 2・5 の、控えが無いときの画面) に、設定のある IdP のボタンを並べる (POST `/buyer/oidc`。`provider`・`shop`・`bind` は隠しの欄)。`/buyer/oidc` は `shop`・`bind` を 11a の 2 と同じく確かめ直し、設定の無い・知らない `provider` は 400。state に `shop`・`bind` を入れてその IdP へ
2. 戻り (auth の `/oidc/buyer-*`) で ID トークンを確かめたら、`Buyers.SignInAuthOidc` が 1 つのトランザクションで:
   - `buyer_identity` を (`provider`, 鍵) で引く (まとめた人はまとめ先)。無ければ、つなげるアドレスがあればそのアドレスの `buyer` (無ければ作る)、無ければアドレスの無い `buyer` を作り、`buyer_identity` を書く
   - 引けた `buyer` にアドレスが無く、つなげるアドレスがあれば、PR 7 の「つなぐ・まとめる」と同じ UPDATE (そのアドレスの `buyer` が無ければ書き、あればそちらへまとめる)。アドレスのある `buyer` は替えない
   - 前の auth の控えを消し (11a の「auth の控えを消す」)、その `buyer` の新しい auth の控えを作る
     そのあと、state の店の `buyer_consent` を書いて (「アドレスをこの店に知らせます」と書いた画面で押したので) 券を出し、店の `/me/complete` へ 302。state の店が control に無ければ断る。外れ (署名・発行元・鍵が無い) は 403「店のログインのボタンからやり直してください」
3. auth の控えはアドレスの無い買う人でもよい (`FindAuth` はアドレスを縛らない)。アドレスの無い買う人は、アドレスの代わりに `buyer_identity` の `issuer` から IdP の名前を出す: 確認の画面は「<店の host> に Microsoft のアカウントでログインします」(「別のアカウントで」も並べる。共用の端末で前の人の控えだと気づけるため)、店の `/me` は「Microsoft のアカウントでログインしています」
4. **アドレスの無い買う人にアドレスを書くか、まとめるとき** (2 のつなぐ・下の (b) のどちらも) は、同じトランザクションでその買う人の控えを種類 (`auth`・`buyer`) も端末も問わず全部消し、`buyer_consent` は今アドレスを知らせる店 (2 は state の店、(b) は確認の行の店) のほかを消す。そのあと今のブラウザの新しい auth の控えを作る (アドレスの無いときに押した確認や、そのとき作った別の端末の店の控えで、後のアドレスを黙って別の店に見せない。まとめたときは、まとめ先の `buyer_consent` と控えはそのまま)。`single` の PR 7 のつなぎ方は変えない
5. 券を出す `Buyers.IssueTicket` (11a の 2・4・5 と、ここ) は、同じトランザクションで auth の控え (`authHash`) が生きているときだけ `buyer_consent` と券を書く。消えていれば何も書かず、画面は「店のログインのボタンからやり直してください」(4 と同時に別の端末で確認を押しても、消したあとに確認が残らない)

**アドレスをつなぐ (b)** (`saas`。PR 7 の決まりを auth で):

- 10 分は **auth の控えを作った時刻** から数える (OIDC で入った時刻。店の控えは黙った券でも後から作られるので見ない)。`Buyers.Find` の `SessionCreatedAt` は、店の控えに `authHash` があればその auth の控えの時刻にする
- 店の `/me` は、アドレスの無い買う人で 10 分のうちなら「メールアドレスをつなぐ」ボタン (POST `/me/start` に `link=1`) を出し、店は auth の `/buyer` に `link=1` を付けて送る。過ぎていれば PR 7 と同じく「ログアウトしてログインし直してください」と出す
- auth の `GET /buyer?…&link=1` は、auth の控えがアドレスの無い買う人で 10 分のうちのときだけ、つなぐためのアドレスの欄 (Turnstile つき。`link=1` を隠しの欄に) を出す。ほかは 400「つなげません。店でログアウトし、ログインし直してから 10 分のうちにつないでください」
- アドレスの POST に `link=1` があれば同じことを確かめ直し、確認の `linkBuyerId` に auth の控えの買う人を書く (11a の上限と答えのまま)
- コードかリンクが通ったとき、確認に `linkBuyerId` があれば `Buyers.LinkAuth` が 1 つのトランザクションで、今の auth の控え (クッキー) が生きていて買う人が `linkBuyerId` と同じで、まだ 10 分のうちのときだけ、PR 7 と同じくつなぐかまとめ、前の auth の控え (と店の控え) を消して、その買う人 (まとめたらまとめ先) の新しい auth の控えを作る。そのあと確認の行の店に `buyer_consent` を書いて券を出す。満たさなければつながず、メールの人にも替えずに 400「アドレスをつなげませんでした」

テスト:

- 単体 (偽の Google・偽の Microsoft で、Host ヘッダを付けて通しで): ボタン → 戻り → 店の `/me`。初めての店に `buyer_consent` が書かれる。Google の `@gmail.com`・`email_verified: true` は既にあるメールの人と同じ買う人。`email_verified` が偽・文字列の `"true"`・無い、gmail でなく `hd` が無い・違う、`Normalize` を通らないアドレスはつながない (アドレスの無い買う人)。`hd` が合えばつなぐ。Microsoft は `email` があってもつながず、鍵は `<tid>:<oid>`。同じ鍵は同じ買う人。アドレスの無い買う人が後で gmail を確かめるとつなぐ (既にあればまとめる)。アドレスのある買う人のアドレスは替えない。前の auth の控えと、そこから入った店の控えが消える。知らない・設定の無い `provider` は 400、設定の無い IdP のボタンは出ない。アドレスの無いときに b を確認した買う人が a でアドレスをつなぐと (2 でも (b) でも)、b はまた確認の画面になり、別のブラウザの b の店の控えと auth の控えも通らなくなる (まとめたときも)。消えた auth の控えで `IssueTicket` を呼んでも確認も券も書かない。(b): 10 分のうちならつないで、アドレスの注文が出る。10 分を過ぎた・アドレスのある・`linkBuyerId` と違う買う人の auth の控えではつながない。黙った券で後から入った店の控えでも、10 分は auth の控えの時刻で数える。`single` の今のテストが通る
- e2e: `a.localhost` の `/me` → ログイン → auth の Microsoft のボタン → 偽の Microsoft → a の `/me` (アドレス無し) → 「メールアドレスをつなぐ」→ 標準出力のメールのコード → a の `/me` がそのアドレスの人になる (注文の一覧は単体で)。Google の確かめた gmail でも、そのアドレスの人で a の `/me` へ入れる

## PR 12a: 招待・メンバーの画面・管理者の控えを 12 時間に・操作の記録 (済み、#176)

`saas` の店の owner が、メンバーを招待・承認・役替え・外しをする。プラットフォームの管理者と店の登録は PR 12b。`single` は変わらない (メンバーは今の `OIDC_*` のロール、控えは今の 7 日)。

- **control の版 6** (足すだけ): `invite` (`tokenHash` 主キー (行の鍵はこれだけ。消した招待の鍵が新しい招待に使い回されない)・`shopId`・`email`・`role`・`createdBy`・`acceptedBy`・`acceptedAt`・`createdAt`・`expiresAt`)、`audit` (`id` 主キー AUTOINCREMENT・`shopId`・`userId`・`action`・`detail`・`createdAt`)、`login_ticket` に `inviteHash`・`email`
- **管理者の控えは 12 時間** (`saas` だけ。作った時から数え、使っても延ばさない)。`Admins.Find` は `createdAt` から 12 時間を過ぎた控えを通さない (上げる前に 7 日で作った控えも、作って 12 時間で切れる)。ログインし直し (IdP で確かめ直す) は求めない
- **操作の記録**: メンバーの画面の書き込み (招待を作る・取り消す・承認する、役を替える、外す) と、招待のアドレスが合ってすぐメンバーになったときに、同じトランザクションで `audit` に 1 行書く (`action` は `invite.create`・`invite.cancel`・`invite.approve`・`invite.join`・`member.role`・`member.remove`、`detail` は相手 (宛先のアドレスか `userId`) と役)。画面は作らず、消す道も作らない (運用者が DB で読む)。PR 12b のプラットフォームの管理者の操作も同じ表に書く

**メンバーの画面** (`/admin/members`。`saas` の owner だけ。owner でなければ 403、`single` は 404。管理画面のタブは owner にだけ出す。GET とタブも、控えを引くたびに `member.role` が `owner` かを見る (`Admins.Find` は畳む前の役も返す)):

- メンバー (名前・IdP・役。役を替える・外す)、招待 (宛先・役・状態 (まだ / <名前> (<IdP>) が受けて承認待ち)・期限。承認・取り消す)、招待を作る欄 (アドレスと役)
- POST はどれも、今の人が今の店の owner (毎回 `member` から) で控えが生きていることを、書き込みと同じトランザクションの中で確かめる (門番の読みのあとに降ろされた owner の操作を通さない)。招待の行は `tokenHash`、メンバーの行は `userId` で、どれも今の店の `shopId` と合わせて引く。外れは何も書かずに 403
- owner は店に 1 人以上: 役を替える・外すで 0 人になるものは断る (1 つのトランザクションで数える)。外すとその人のその店の控えを消す (PR 10a のまま)。**外す・owner から降ろすときは、同じトランザクションでその店のまだ済んでいない招待 (承認待ちも) を全部消す** (外した人・降ろした owner が、前からある招待で戻れないため。どの招待が誰のものかを数え分けない。画面に「招待は取り消しました。要るものは作り直してください」と出す)
- 招待を作ると、リンク `<店の origin>/invite?t=<トークン>` を一度だけ画面に出す (256 ビット。DB にはハッシュ。7 日・1 回きり)。メールは送らない (owner が本人に渡す)。アドレスは `Buyers.Normalize` を通るものだけ

**招待を受ける** (§3: 確認の画面だけで、POST とログインで受ける)。**生きている招待** = その店の、期限内で、承認待ちでもよい (承認か取り消しで消える)。この先の「招待」はみな生きている招待で、期限切れの行は無いものとして扱う (owner の画面には期限切れと出し、取り消すことだけできる。要るなら作り直す):

1. 店の `GET /invite?t=` は確認の画面 (店の名前・役・宛先と IdP のボタン)。生きていない招待 (無い・別の店・期限切れ・済んだ) は「この招待は使えません。メンバーならログインの画面から入れます」(`/login` へのリンク)。`Cache-Control: no-store`・`Referrer-Policy: same-origin`
2. ボタンは `POST /invite/start` (`t`・`provider`)。店は `/login/start` と同じく `__Host-noren_handoff` を付け、auth の `/start` に `invite=<t>` を渡す。auth は招待が生きているか確かめて (違えば 400) その `tokenHash` を state に入れる
3. 戻りで state に招待があれば、券に招待の `tokenHash` と、**IdP がアドレスを今も持つと言える** ときのアドレス (PR 11b の Google の決まり。Microsoft は無い) を書く。管理者の Google の scope に `email` を足す。受けるのは店の `/login/complete` で券と bind が通ってから (auth で受けると、bind の無い他人のブラウザで踏ませて受けさせられる)
4. `/login/complete` は券に招待があれば、1 つのトランザクションで、上から順に:
   - 招待を `tokenHash` と今の店で引き、生きていなければ招待を無視していつものログイン (承認のあとにリンクを踏み直したメンバーも入れる。メンバーでなければ今の 403)
   - 既にその店のメンバーなら、券のアドレスが宛先と同じときだけ役を替えずに招待を消し、違えば招待に触れない (宛先でない人が踏んでも招待は残る)。どちらもいつものログイン
   - 券のアドレスが招待の宛先と同じなら、承認待ちでも (先に別の人が受けていても) メンバーにして招待を消す
   - まだ誰も受けていなければ `acceptedBy` を書いて承認待ちにする。承認待ちの招待をほかの人が受けようとしたら 403「この招待は使えません」
     そのあとはいつものログイン
5. `/login/complete` でメンバーでなく、その店に自分の生きている承認待ちがあれば 403「招待を受けました。owner が承認するとログインできます。照合の番号: <番号>」。番号は店と人で 1 つに決まる 6 桁 (`<店の id>:<acceptedBy>` の `SHA-256` の先頭から。同じ人が同じ店の招待をいくつ受けても同じ番号)。owner の画面の承認待ちの行にも、その行の `acceptedBy` の番号を出す
6. 承認は生きている承認待ちの招待だけで (期限切れは 403)、招待の役でメンバーにして招待を消す (既にメンバーなら役を替えない)。owner は本人に照合の番号を聞いて合うときだけ承認する (名前は本人が IdP に書いたもので見分けに使えない。リンクを横取りされた本人は番号を持たない。番号は秘密ではなく誰でも自分の番号を計算できる。確かめるのは「承認待ちの行の人が、いま話している本人か」だけ)

テスト:

- 単体: 管理者の控えは作って 12 時間で通らない (上げる前の 7 日の控えも)。画面の POST は owner でない・別の店の行で通らず、何も書かない。書き込みのたびに `audit` に 1 行 (断ったものは書かない)。owner を 0 人にする役替えと外しは断る。招待: Google の確かめた同じアドレスはすぐメンバー、違うアドレスと Microsoft は承認待ちで `/login/complete` が 403、承認でログインできる、取り消すと受けられない、承認待ちをほかの人は受けられないが確かめた同じアドレスの人は受けてメンバーになる、承認待ちの 403 と owner の画面の照合の番号が同じ、期限切れ・別の店の `/invite/start` は受けられない、既にいる owner が staff の招待を受けても owner のまま、メンバーを外す・owner を降ろすとその店のまだ済んでいない招待が全部消える。`single` の今のテストが通る
- e2e: `a.localhost` の owner (偽の Google) が `/admin/members` → staff の招待 → 別のブラウザで招待のリンク → 偽の Google の別の人 → 承認待ち (照合の番号が owner の画面と同じ) → owner が承認 → その人が `/staff` を開ける → 外すと入れない

## PR 12b: プラットフォームの管理者・店の登録 (招待だけ。済み、#177)

プラットフォームの管理者が `app.<SAAS_BASE_DOMAIN>` の 1 つの画面で新しい店を作り、その最初の owner を招く (登録は招待だけ)。owner の戻し方は作らない (下の「owner を失ったら」)。`single` は変わらない。control の版は 6 のまま (表も列も足さない)。

- **設定**: `PLATFORM_ADMINS` (`saas` だけ)。`,` 区切りの `<provider>:<subject>` (`admin_user` の鍵と同じ。Google は `google:<sub>`、Microsoft は `microsoft:<tid>:<oid>`)。画面から足す道は作らない。形が違う (provider が `google`・`microsoft` でない・subject が空) と起動しない。空なら誰も入れない (`app.` は開くが、ログインはみな 403)。`app.` の 403 は、その人の `<provider>:<subject>` を「これを `PLATFORM_ADMINS` に入れると入れます」と出す (最初の管理者が自分の値を知る道。券と bind が通った本人にだけ出す)
- **`app.` の枝**: `auth.` と同じく店の入口 (`UseShop`) より前の別の枝で、店のデータも店のクッキーも読まない。口は `GET /`・`POST /login/start`・`GET /login/complete`・`POST /logout`・`POST /shop` で、ほかは 404。POST は `Origin` が `app.` の origin のとき (無ければ `Sec-Fetch-Site: same-origin`) だけ通す (PR 9 と同じ確かめ方)。`/login/complete` は PR 9 の OIDC の戻りと同じ扱い (`Sec-Fetch-Dest` があって `document` でないとき 403)。クッキーは `__Host-` で `Secure`
- **ログイン**: 店と同じ窓口 (PR 10a) を使う。`POST /login/start` は `__Host-noren_handoff` を付けて auth の `/start?platform=1&bind=…&provider=…` へ。auth は `platform=1` なら `shop` を見ず、券の種類を `platform` (`shopId` は空) にして `app.` の `/login/complete` へ送る。`app.` は券を 1 本の `DELETE … RETURNING` で消してから確かめ (期限・種類 `platform`・bind のハッシュ)、人の `<provider>:<subject>` が `PLATFORM_ADMINS` にあるときだけ control の `session` (種類 `platform`・`shopId` は空) を作る。無ければ 403 で控えを作らない。控えは管理者と同じ 12 時間で延ばさず、引くたびに `PLATFORM_ADMINS` にいるかを見る (外せば次の要求から通らない)。店の控えと券は `app.` で、`platform` の控えと券は店で通らない (種類で引く)
- **画面** (`GET /` の 1 つ): 「新しい店」の欄 (slug) だけ。`POST /shop` は 1 つのトランザクションで、店を作り (PR 8 の slug の決まり。使った slug・予約語・形の違うものは断る)、その店に **最初の owner の招待** を作り、`audit` に書く (`platform.shop`)。ただし slug が今の正式な slug の店で、その店にメンバーが 0 人なら、店を作らずにその店の招待を全部消して最初の owner の招待を作り直す (`audit` は `platform.invite`。リンクを失くした・ボタンを 2 度押した・期限が切れたときも同じ slug でやり直せる。別の店に slug を渡すのではないので PR 8 の決まりのまま。古いリンクは使えなくなる。出し直したときは、別の人の店のリンクを黙って消したと気づけるよう、画面に「owner のいない既にある店です。前のリンクは使えなくなりました」と出す)。リンク `<店の origin>/invite?t=` をその応答で一度だけ出す。メールは送らない (運用者が頼んだ本人に直に渡す)
- **最初の owner の招待** は PR 12a の `invite` の行で、役は `owner`、宛先は空の文字列 (店の owner が作る招待は `Buyers.Normalize` を通るアドレスしか持たないので、空は最初の owner の招待だけ)。期限は 7 日・1 回きり。受け方は PR 12a のまま (確認の画面 → IdP → `/login/complete`) で、次だけ違う: 店にまだメンバーが 1 人もいないときだけ、受けた人をすぐ owner にして招待を消す (承認は無い。リンクを持つ人が owner になる。運用者が頼んだ本人に直に渡すので、これで足りるとする (持ち主の決定)。メンバーのいない店は、データがあっても受けた人が owner になる (この画面で作る店は空。PR 12b より前にコードで作った店は検証の環境だけにある))。メンバーがいれば、この招待は使えない (403「この招待は使えません」)。店の `/invite` の画面は「この店の owner として招待されています。ログインすると owner になります」と出す。PR 12a のアプリへ戻しても、この招待は承認待ちになるだけで、承認できる owner がいないので誰も入れない
- **リンクを失くしたか期限が切れたら**、同じ slug でもう一度「新しい店」を押す (上のとおり、owner のいない店ならリンクを出し直す)
- **owner を失ったら**: owner の戻し方は作らない。店は owner を 2 人以上にしておく (メンバーの画面で招待して役を owner にする)。owner が全員ログインできなくなった店は戻せず、新しい店を作る。新しい店は別の slug になり (使った slug は渡さない)、古い店はプラットフォームの管理者が止める (「PR 17a」)。deploy.md と、最初の owner の招待の確認の画面に書く
- **記録**: `POST /shop` は同じトランザクションで `audit` に 1 行 (`shopId` はその店、`userId` はプラットフォームの管理者、`action` は作ったとき `platform.shop`、出し直したとき `platform.invite`、`detail` は slug)。最初の owner が受けたときは PR 12a の `invite.join`。消す道は作らない

テスト:

- 単体: `PLATFORM_ADMINS` の形 (違えば起動しない・空なら誰も入れず、403 に自分の鍵が出る)。`PLATFORM_ADMINS` にいない人は 403 で控えを作らない。外すと次の要求から通らない。12 時間で切れる。`platform` の券・控えは店で、店の券・控えは `app.` で通らない。別の店の origin からの `app.` の POST は 403。`app.` の知らない口は 404。`POST /shop` は使った slug (古い slug も・メンバーのいる店の slug も)・予約語・形の違う slug を断り何も書かず、メンバーのいない店の slug なら店を作らずに招待を出し直し古いリンクは使えない、控えの無い・切れた人は 403。最初の owner の招待: Microsoft でも受けた人がすぐ owner になり、招待は消える。2 度目は使えない。メンバーのいる店では使えない。7 日で切れる。店の owner が作る招待は今のまま (宛先の無い招待は作れない)。`audit` に `platform.shop`・`platform.invite`・`invite.join`。`single` の今のテストが通る
- e2e: `app.localhost` でプラットフォームの管理者 (偽の Google) が店 `d` を作る → 別のブラウザで招待のリンク → 偽の Google の別の人 → その人が `d` の `/admin/members` を開ける (owner)

## PR 13: Stripe Connect の決済 (`saas`。済み、#178)

`saas` の店で、プラットフォームの Stripe のキーと店の連結アカウントで Checkout を出す (direct charges)。連結アカウントを作る道は PR 14 で、この PR ではコードとテストだけが行を入れる (PR 8 の店と同じ)。手数料の返金は PR 15。`single` は変わらない (今のキーとスナップショットのイベント)。

- **設定**: `saas` でも `STRIPE_SECRET_KEY` (プラットフォームのキー) と `STRIPE_WEBHOOK_SECRET` (下の送り先の署名の秘密) を受ける (`Unsplit` から外す)。`saas` で `STRIPE_SECRET_KEY` があるときは `PLATFORM_FEE_PERCENT` (0 以上 100 未満、小数 2 桁まで。数字は持ち主が決める) が要り、無い・形が違うと起動しない。読んだら整数の万分率 (`bp`) にして持つ (浮動小数で切り捨てない)
- **control の版 7**: `stripe_account` (`id` 主キー (`acct_…`)・`shopId`・`createdAt`、`(shopId, createdAt)` の索引)。行は消さない。店の今のアカウントは、その店の行で `rowid` が一番大きいもの (行は消さないので `rowid` は増えるだけ。時計が戻っても入れた順。「PR 14」で `createdAt` から替えた)。古いアカウントの行は、そのアカウントのイベントから店を引くためだけに残る
- **店の版 6**: `purchase.feeAmount` (INTEGER、NULL 可)。`saas` の Checkout の注文にだけ書く (`single`・0 円・当日払いは NULL)
- **呼び出しの型**: 連結アカウントへの呼び出しは、アカウントの id を必ず持つ値 (`StripeApi.For(account)`) からだけ組み、`Stripe-Account` を付ける。`saas` では id の無い呼び出しは例外 (プラットフォームのアカウントで決済を作らない・読まない)。`single` は今のまま付けない。Webhook の中の Stripe の呼び出し (Session・charge・refund・PaymentIntent・`sessions?payment_intent=`・返金を書いたあとの charge の確かめ) は全部 `For(context)`。プラットフォームの側の呼び出しは、この PR には無い (使う PR 14 で足す)
- **Checkout** (`saas`): 店の今のアカウントで Session を作り、手数料 `fee = 金額 × bp / 10000` (整数の切り捨て) を注文の `feeAmount` に書いてから作る (Session ID を書く順は今のまま)。`fee > 0` なら `payment_intent_data[application_fee_amount]` に付け、0 なら付けない。`metadata[origin]` は付けない (店の origin は control から組む)。今のアカウントが無い店とキーの無いときは、購入のボタンを出さない (今の `StripeApi.Configured` が偽のときと同じ)。Stripe が断ったときは注文を消す (400 なら「この店は今、決済を受け付けていません」。「PR 14」)
- **`/thanks`** (`saas`): Stripe に聞かない。今の店の DB で Session ID の注文を引き、無ければ 404、支払い済みなら注文ページのリンク、ほかは「お支払いの確認が取れ次第」(URL から誰でも Stripe を呼ばせない。別の店の Session は引けない。Stripe に聞かないので宛先のアドレスは出さない)
- **Webhook の送り先**: `api.<SAAS_BASE_DOMAIN>` の `POST /stripe/webhook` の 1 つ。`auth.`・`app.` と同じく店の入口より前の別の枝で、ほかの口は 404。本文の上限 (1 MB・413) は今の口と同じ。Stripe の送り先 (event destination) は `event_payload: thin`・`events_from: ["@accounts"]` で、イベントは `v1.checkout.session.completed`・`…async_payment_succeeded`・`…async_payment_failed`・`…expired`・`v1.charge.refunded`・`v1.refund.updated` (deploy.md に書く。制限付きキーには Checkout Sessions・PaymentIntents・Charges・Refunds の読み取りと Checkout Sessions の書き込み)。店の Host の `/api/stripe/webhook` は `saas` では何もせず 404 (送り先を店の Host に登録しまちがえたら Stripe の画面で失敗と分かる)
- **イベントの扱い** (本文で信じるのは署名の通った `type`・`livemode`・`context`・`related_object.id` だけ):
  1. 署名 (今と同じ `EventUtility.ValidateSignature`)。違えば 400
  2. `type` の先頭の `v1.` を外して今の扱うイベントの一覧と比べる。知らない `type`、`livemode` がキー (`sk_live_`・`rk_live_` なら本番) と違う、`context` が `stripe_account` に無い、のどれかなら 200 で捨てる
  3. `context` の行の店を `ForBackground(shopId, "stripe webhook")` で開き、`HttpContext.Items` に置いてから店のサービス (`Webhook` など) を取る (口の引数では受けない。ほかの店の注文は引けない)。`api.` の `/api/health` は今のとおり入口が答える
  4. `related_object.id` の今の状態を `For(context)` で取り直す (Session・charge。refund は取り直して `charge` を読み、無ければ今と同じく 200 で捨てる)。展開 (`expand`) はしない (今の処理と同じ形のまま渡す)。取れなければ 500 (再送)
  5. 取り直したものを今の `single` と同じ処理 (Session ID で引く・金額・返金) に渡す。納品のリンクは店の正式な origin (`metadata[origin]` は読まない。店は自分のキーで書き換えられる)。`api.` の口は `ForBackground` を呼んでよい型の一覧に足す
- **納品する前にそろえるもの**: (1) Session ID で注文を引く、(2) `currency` が `jpy` で `amount_total` が注文の金額 (ここまで今のまま)、(3) `saas` では、支払いの済んだ Session (入金待ちの記録も) で PaymentIntent を `For(context)` で 1 回取り (コンビニの期限もこの 1 回から読む。**取れなければ 500 で再送**させ、手数料を無いものとして読まない)、`application_fee_amount` (無ければ 0) が `feeAmount` (無ければ 0) と同じ。(3) が違えば金額の違いと同じく 200 で止め、納品しない (ログ。運用者がログを見る)。§5 の (4) (`application` がプラットフォーム) は見ない: 注文は noren がプラットフォームのキーで作った Session の ID でしか引けず、その Session の PaymentIntent はみなプラットフォームが作ったもの (店が自分で作った Checkout や Payment Links は注文に当たらず 200 で捨てる。`saas` ではよくあることなのでログは情報の段で、エラーにしない) なので、(1) が (4) を含む。設定 (`ca_…`) を 1 つ減らす (§5 の (4) はこの PR で外した)
- 店への通知 (`NOTIFY_WEBHOOK_URL`) は `saas` では今も無い (ログだけ)。客へのメールは PR 16 で SES から送る。全額の返金で手数料を返すのは PR 15 (それまでは返さない。この PR の連結アカウントはコードとテストだけで作る)
- 管理画面の注文の Stripe へのリンクは今のまま (`https://dashboard.stripe.com/[test/]payments/<PaymentIntent>`。店が自分の Stripe のダッシュボードにログインして開く。`test/` はプラットフォームのキーで決める)
- 返金のイベントの錠 (`RefundGate`) はプロセスに 1 つのままで、全部の店の返金を 1 つずつ扱う (今は足りる)
- 戻すとき: PR 12 のアプリは `saas` で `STRIPE_SECRET_KEY` があると起動しないので、キーを外してから戻す (`api.` は 404 になり、Stripe が 3 日再送する。3 日を過ぎたイベントは Stripe のダッシュボードのイベントから送り直す。deploy.md に書く)

テスト:

- 単体: `saas` の Checkout が `Stripe-Account`・`application_fee_amount` を送り `feeAmount` を書く (切り捨て。0 なら送らない)、`metadata[origin]` を送らない、アカウントの無い店はボタンが無く Checkout も作らない、`saas` で `For` を通らない呼び出しは例外、`PLATFORM_FEE_PERCENT` の形 (無い・範囲外・小数 3 桁で起動しない。`12.34` が 1234 bp)、今のアカウントは新しい行、`/thanks` は Stripe を呼ばず別の店の Session は 404。Webhook: 別の店の `context` では注文を引けない (同じ Session ID の注文を 2 つの店に作っても、`context` の店だけが進む)、知らない `context`・`livemode` 違い・知らない `type` は 200 で何もしない、本文に何を書いても取り直した Session で決まる、取り直せなければ 500、`application_fee_amount` が違えば納品しない (手数料 0 で無いのは通る)、PaymentIntent を取れなければ 500 で再送で納品する、`paymentIntentId` が書かれる、古いアカウントの `context` でも店を引ける、`refund.updated` は refund から charge を引いて全額で止まる、返金の取り消しで評価し直せる、店の Host の Webhook は 404 で何もしない、納品のリンクは `metadata[origin]` でなく店の origin、署名違いは 400。`single` の今のテストが通る
- e2e: 偽の Stripe に `Stripe-Account` と thin のイベントを足す。`a.localhost` の商品を買う → 偽の Stripe の決済 → `api.localhost` に thin のイベント → 注文のページが支払い済み。b の店の注文は変わらない

## PR 14: 連結アカウントを作る (`saas`。済み、#179)

`saas` の店の owner が、管理画面から Stripe の連結アカウント (Accounts v2) を作り、本人確認と口座を Stripe の画面 (Account Links) で済ませる。**「決済できるか」は noren に写さない** (印も、ページごとの Stripe の呼び出しも持たない)。`single` は変わらない。

- **画面** `/admin/payments` (「決済」のタブ。`saas` の owner だけ。owner でなければ 403、`single` は 404。メンバーの画面と同じ形): 開いたときだけ `StripePlatform` で `GET /v2/core/accounts/<id>?include[0]=configuration.merchant` を聞いて (`include` が無いと v2 は `configuration` を返さない)、`configuration.merchant.capabilities.card_payments.status` が `active` なら「決済を受け付けています」、ほかは「まだ決済を受け付けていません」と出す。聞けなければ「Stripe から状態を取れませんでした」と出し、ボタンはそのまま使える。ボタンは「Stripe で登録を続ける」(`active` でないときだけ。アカウントが無ければ「Stripe のアカウントを作る」) と、Stripe のダッシュボードへのリンク (テストのキーなら `test/`。PR 13 と同じ)。`saas` でもキーが無ければ 404 でタブも出さない。ほかの欄 (要る書類など) は出さない (Stripe の画面が出す)
- **作る・替える** (POST。1 つの操作): フォームは画面を出したときの今のアカウント `replaces` (`acct_…` か `none`) を送る。まず owner を確かめ (違えば Stripe を呼ばず 403)、`replaces` が今もその店の今のアカウントでなければ何もせず「画面を開き直してください」。合えば `POST /v2/core/accounts` を `Idempotency-Key: noren-account-v1-<shopId>-<replaces>` で呼ぶ (`v1` は本文の版。本文を替えたら上げる。`Stripe-Version` は本文でないので上げない)。本文は店の id だけに依る決まった値 (`dashboard: full`・`identity.country: jp`・`card_payments` を求める・`defaults.currency: jpy`・`defaults.responsibilities` の `fees_collector` と `losses_collector` は `stripe`・`metadata.shop`)。店の名前やアドレスを入れない (同じ鍵で本文が変わると Stripe が 30 日断る)。返った id を、owner をもう一度確かめるのと同じトランザクションで足し (この店に既にあれば何もしない、別の店の id なら断る、今のアカウントがもう `replaces` でなければ何もしない)、`audit` に `stripe.account` を書いてから、下の「登録を続ける」へ進む。同じ画面から 2 人が押しても、送り直しても、鍵が同じなので同じアカウントが返り、行は増えない。書く前に落ちても、押し直すと同じアカウントが返る (30 日押されなければ Stripe に使わないアカウントが残るが、害は無い)
- アカウントがあるときは、同じ操作を「新しいアカウントに替える」として出す (確認の欄に印を付けたときだけ。断られたアカウントで店が止まらないため。画面に「新しいアカウントの登録が済むまで購入できません」と書く)。PR 13 のとおり新しい行が今のアカウントになる。古いアカウントの決済のイベントは、残した行から店を引く
- **登録を続ける** (POST): owner を確かめ (違えば Stripe を呼ばず 403)、今のアカウントで `POST /v2/core/account_links` (`account_onboarding`・`configurations: ["merchant"]`。`return_url` と `refresh_url` はどちらも `<店の origin>/admin/payments`) を呼び、owner をもう一度確かめて `audit` に `stripe.link` を書いてから、返った `url` へ送る。**戻りは何も決めない** (画面を開き直すだけ)。作る・登録を続けるで Stripe が断った・つながらないときは、画面に「Stripe とのやり取りに失敗しました」と出し、ログに Stripe の言葉
- **呼び出しの型**: プラットフォームの側は別の型 `StripePlatform` (`/v2/core/*` と、PR 15 の `/v1/application_fees`。`Stripe-Account` を付けない。JSON の本文で `Stripe-Version` に `StripePlatform.ApiVersion` を付ける。上げるのは手で: Stripe の API の changelog で v2 の /v2/core/accounts・account_links・thin events と /v1/application_fees の破壊的な変更を確かめ、`OnboardingTests` の偽物の答えを合わせてから定数を上げる)。連結アカウントの側は今の `StripeApi.For` のまま
- **購入**: 購入のボタンは今のとおり、今のアカウントがあれば出す。`saas` で Checkout の Session を作るのを Stripe が 400 で断ったら、注文を消して「この店は今、決済を受け付けていません」と出す (ログに Stripe の言葉)。ほかの状態 (キーの 401・403、429、5xx) とつながらないときは今のまま
- **イベント**: 足さない。アカウントの状態は上の画面と Checkout がそのときに Stripe から読む
- 運用者がすること (deploy.md): Connect で Accounts v2 を使えるようにし、制限付きキーなら v2 の Accounts の読み書きと Account Links の書き込みを足す (名前は Stripe の画面で確かめる)

テスト:

- 単体: 作るが鍵 `noren-account-v1-<shopId>-none` と決まった本文で呼び、行と `audit` を書く。送り直し・同じ画面の 2 人で同じアカウントが返っても行は 1 つ。`replaces` が今のアカウントでなければ Stripe を呼ばない。替えると鍵が今のアカウントになり、新しい行が今のアカウント。Stripe を呼んだあとに降ろされた人は行を書かない。owner でない・控えが切れた人は Stripe を呼ばず 403。登録を続けるは今のアカウントの `account_links` を呼び 303、`audit` を書く。状態の表示 (`active`・ほか・取れない)。`saas` の Checkout が 400 なら注文を消してその言葉、500 は今のまま。`StripePlatform` は `Stripe-Account` を付けない。`single` は 404
- e2e: 偽の Stripe に v2 のアカウントと Account Links を足す (作ったアカウントは登録を済ませるまで Checkout を 400 で断る。`include` が無ければ `configuration` を返さない)。owner が作る → 「まだ」→ 購入はその言葉 → 偽の登録の画面で済ませて戻る → 「受け付けています」→ 購入が偽の決済画面へ進む

## PR 15: 全額の返金で手数料を返す (`saas`。済み、#180)

決めたことの 10 (全額の返金なら手数料を返す) だけをする。適格請求書は別の PR にする (下)。`single` は変わらない。

- **いつ**: `saas` の返金のイベント (`v1.charge.refunded`・`v1.refund.updated`) で、PR 4 の引き方 (`paymentIntentId`、無ければ Session) で引いた noren の注文があり、その `feeAmount` が 0 より大きく、取り直した charge が全額の返金で、**その charge の返金 (`GET /v1/refunds?charge=<id>`、連結アカウントの側) に `pending`・`requires_action` が 1 つも無い**とき (一覧に続きがある `has_more` も決まっていないとみなす) (コンビニ・振込の返金は客が口座を入れるまで決まらず、失敗すると注文は戻り店がお金を持つ。決まっていない間は返さず 200 で、決まると来る `refund.updated` でまたここを通る)。注文を「返金済み」にするのと同じ道の続きで、注文が既に「返金済み」でも毎回する (再送で続きをやり直すため)。一部の返金では返さない
- **何を**: 取り直した charge の `application_fee` (id。`feeAmount` があるのに無ければ、ログを出して 200) を、プラットフォームの側 (`StripePlatform`、`Stripe-Account` を付けない) で `GET /v1/application_fees/<id>` し、`refunded` が偽なら `POST /v1/application_fees/<id>/refunds` (額を付けない = 残りを全部) を `Idempotency-Key: noren-fee-refund-<id>` で呼ぶ。**noren には何も書かない** (返したかは Stripe の `refunded` が持つ。二度来ても、間に割り込んでも、Stripe の状態と鍵で 1 回になる)
- 手数料の `application_fee` の `account` が、イベントの `context` と違う・手数料が無い (404) ときは返さず、ログを出して 200 (再送しても変わらない。別のアカウントや別のプラットフォームの手数料を返さない)
- **失敗**: 手数料・返金の一覧を取れない・返せないときは 500 で Stripe に再送させる (注文は既に「返金済み」で、通知は状態が変わったときだけなので繰り返さず、再送で手数料だけをやり直す。鍵つきの失敗は Stripe が 24 時間同じ答えを返すことがあり、遅れるだけ)。3 日の再送が尽きたら、運用者がログを見て Stripe のダッシュボードで返す (deploy.md)
- **返金が取り消されたとき**: 返金が決まってから返すので、返したあとに戻るのは、決まったカードの返金が Stripe の側で失敗したとき (まれ) だけ。そのとき注文は PR 4 のとおり戻るが、返した手数料は取り戻さない (取り戻す API が無い。受け入れる損)
- 管理画面・注文の画面には出さない (店は自分の Stripe のダッシュボードで手数料の返金を見られる)
- 運用者がすること (deploy.md): 制限付きキーなら Application Fees の読み取りと書き込み (refunds) を足す

適格請求書は、この PR では作らない (「PR 15b」)。

テスト:

- 単体: 全額の返金で `application_fees/<id>` を取り、`refunded` が偽なら `refunds` を鍵つきで呼ぶ (`Stripe-Account` は付けない)。`refunded` が真なら呼ばない。一部の返金・手数料 0 の注文・注文の無い charge では呼ばない。返金が `pending` の間は返さず 200、`succeeded` になった `refund.updated` で返す。`account` が `context` と違う・手数料が 404 なら返さず 200。取れない・返せないときは 500 で、注文は「返金済み」のまま、再送で返す。返金の取り消しでは何もしない。`single` の返金は手数料に触れない
- e2e: 偽の Stripe に application fee を足す。a の店で買って払い、全額の返金のイベント → 注文が「返金済み」で、偽の Stripe の手数料が返っている

## PR 15b: 手数料の適格請求書 (`saas`。済み、#182)

集めた手数料の適格請求書を、連結アカウントごとに月 1 枚、Stripe の Invoicing で出す。返した手数料は元の請求書への credit note (返還の請求書) にする。請求書と credit note は Stripe だけが持ち、noren が持つのは「(アカウント, 月) を出し終えた」印だけ。運用者が手ですることは無い (失敗したアカウントは次の日の回でやり直す)。`single` は変わらない。

- **税: 1 つの決まった税率** (Stripe の Tax Rate。日本・消費税・10%・税込み (`inclusive`))。Stripe Tax (自動の税) は使わない。請求書の総額が手数料の額と同じになり、客の所在地が要らず、1 枚ごとの Stripe Tax の料金もかからない。請求書には税率ごとの税が出る
- **設定**: `STRIPE_INVOICE_TAX_ID` (`txi_…`。登録番号の税 ID) と `STRIPE_INVOICE_TAX_RATE` (`txr_…`)。片方だけ・形が違えば起動しない。どちらも無い・`STRIPE_SECRET_KEY` が無いときは仕事も一覧も無い (起動のログに 1 行)。回のはじめに `GET /v1/tax_ids/<id>` (`type` が `jp_trn`・`owner.type` が `self`) と `GET /v1/tax_rates/<id>` (`active`・`inclusive`・`percentage` が 10・`country` が `JP`・`tax_type` が `jct`) を確かめ、違えばログを出してその回は何もしない
- **いつ**: アプリの中の 1 つの仕事が、起動の 1 分後とそのあと 24 時間ごとに回る (プロセスの中は錠で 1 つずつ。入れ替えで 2 つのプロセスが重なっても、下の鍵と選び方で同じものになる)。日本時間の月 M は、次の月の 2 日 0 時から扱える
- **control の版 8**: `fee_invoice` (`account`・`month` (`yyyy-MM`)・`live` (キーが本番なら 1)・`doneAt`、主キー `(account, month, live)`)。行は、下の (A, M) が全部エラー無く済んだときだけ書く (`INSERT OR IGNORE`)
- **どれを扱うか**: `stripe_account` の行ごとのアカウント A について、その行を入れた月 (日本時間) の前の月から扱える最後の月まで (時計のずれの守り)、`fee_invoice` に無い月を古い順に (`fee_invoice` は回のはじめに読む)。A の月 M でエラーになったら、その回は A のそれより後の月を扱わない (次の回で M からやり直す)。ほかのアカウントは続ける。行を入れる前の手数料は無い (Checkout は今のアカウントの行がある店でしか作らない)
- **(A, M) でする事** (M の範囲は日本時間の M の初めから次の月の初め。手数料と返金の一覧は回の中で月ごとに 1 回読み、全部のページを読む):
  1. 手数料 F: `GET /v1/application_fees?created[gte]&created[lt]` のうち `account` が A で `currency` が `jpy` のものの `amount` の和 (返したかに関わらず元の額)
  2. 返した手数料 R_K: `GET /v1/balance_transactions?type=application_fee_refund&created[gte]&created[lt]&expand[]=data.source.fee` (`source` は手数料の返金、その `fee` が手数料) のうち、手数料の `account` が A で `currency` が `jpy` のものの額の絶対値を、手数料の `created` の月 K ごとに足したもの
  3. F も R_K も無ければ、Stripe を呼ばずに済み
  4. A に customer の構成を足す (`POST /v2/core/accounts/A` で `configuration.customer`。毎回。同じ値なので二度でも変わらない)
  5. F > 0 なら (A, M) の請求書を `paid` にし (下)、A の顧客の残高を 0 に戻す (下)
  6. R_K ごとに、(A, K) の請求書 (下の探し方で `paid` のもの。K は M 以前で、古い順に扱うので済んでいる) に credit note を出す (下)。無ければエラー
- **請求書を探す**: `GET /v1/invoices?customer_account=A` (全部のページ。回の中で A ごとに 1 回、作った・進めたものは手元でも替える) で `metadata[noren_fee_month]` が M で、`status` が `draft`・`open`・`paid` のもの (`void`・`uncollectible` は無いものとみなす)。2 枚以上なら、`paid` があればその中で、無ければ全部の中で `created` が一番古い (同じなら id の小さい) ものを使う (重なった 2 つのプロセスが同じものを選ぶ)
- **請求書 (A, M)** (1 枚に 1 行):
  1. 無ければ `POST /v1/invoices` (`customer_account=A`・`currency=jpy`・`collection_method=charge_automatically`・`auto_advance=false` (Stripe は取り立てない)・`account_tax_ids[0]`・`discounts=` (空。顧客の割引を引き継がない)・`metadata[noren_fee_month]=M`・`footer` に「この手数料は決済のときにお支払い済みです」)。鍵 `noren-fee-invoice-v1-<A>-<M>`
  2. 下書きで行が無ければ `POST /v1/invoices/<id>/add_lines` (`price_data` の `product_data.name` 「プラットフォーム手数料 (M)」・`unit_amount` = F・`currency=jpy`、`quantity=1`、`tax_rates[0]` = 税率、`period` は M)。鍵 `noren-fee-lines-v1-<invoice>`
  3. `draft` なら `POST /v1/invoices/<id>/finalize` (`auto_advance=false`)
  4. `open` なら `POST /v1/invoices/<id>/pay` (`paid_out_of_band=true`。手数料は決済のときに取ってあるので、お金は動かない)
  5. `paid` なら済み。支払いは `status` だけで見る (今の API の版の請求書には `paid_out_of_band` が無い。Stripe の外か残高かの内訳は下の残高で揃える)
- **残高を 0 に戻す**: ¥50 (円の最小の請求額) 未満の請求書は、確定のときに Stripe が顧客の残高の借りで払ったことにし、その額が A の次の請求書に載る。なので請求書のあと毎回 `GET /v1/customers/A/balance_transactions` (アカウントの id をそのまま使える。全部のページ) の `amount` の和 (残高) を読み、0 でなければ `POST /v1/customers/A/balance_transactions` (`amount` = 和の符号を替えたもの・`currency=jpy`) で戻す。鍵 `noren-fee-balance-v1-<A>-<読んだ取引の数>` (並び順に依らない)。請求書の総額と税は変わらない (支払いの内訳だけ)。A の顧客の残高を使うものは noren のほかに無い
- **credit note** ((A, K) の請求書 I に、M に返した R_K): `GET /v1/credit_notes?invoice=<I>` (全部のページ) に `status` が `void` でなく `metadata[noren_refund_month]` が M のものが無いときだけ、`POST /v1/credit_notes` (`invoice`・`amount` = `out_of_band_amount` = R_K (税込みの総額。Stripe が税に割る)・`email_type=none`・`metadata[noren_refund_month]=M`)。鍵 `noren-fee-credit-v1-<I>-<M>`。作ると決まる
- **失敗**: エラーはログ (アカウント・月・段階・Stripe の言葉) で、その (A, M) は済みにしない。次の回で Stripe の状態から続きをする (探す・行が無い・`paid` でない・credit note が無いものだけをする。鍵つきの失敗は Stripe が 24 時間同じ答えを返すことがあり、遅れるだけ)。ログには Stripe のエラーの `code` も出す。ずっと失敗するアカウント (閉じたなど) は毎日ログを出し続け、ほかのアカウントは止めない
- **店に見せる** (`/admin/payments`。開いたときだけ): 店の `stripe_account` の全部の行 (替えた前のアカウントも) ごとに `GET /v1/invoices?customer_account=<A>&status=paid&limit=24` と `GET /v1/credit_notes?customer_account=<A>&limit=24` (`void` は出さない。直近 24 件ずつ。アカウントごとに取れなければそのアカウントだけ「取れませんでした」) を読み、月と金額と PDF (`invoice_pdf`・`pdf`) のリンクを出す (「PDF を保存してください」)。取れなければ「Stripe から請求書を取れませんでした」。noren はメールを送らない
- 運用者がすること (deploy.md): 税率と税 ID を作って設定に入れる・請求書の設定 (会社名・住所・顧客へのメールを切る)・制限付きキーの権限。サンドボックス (テストモードでは Accounts v2 の customer の構成を試せない) で、フルのダッシュボードのアカウントに customer の構成を足せること・¥50 未満の請求書のあとに顧客の残高が 0 に戻り、その請求書にも credit note を出せること・credit note の総額が R_K になり PDF に税率ごとの税が出ること・手数料の返金 (PR 15 の道とダッシュボードの道) がみな `application_fee_refund` の残高の取引になることを確かめる (作るのを止めない)

要確認 (税理士。作るのを止めない):

- 手数料の請求書を `paid_out_of_band` で出し、管理画面の PDF で渡すのが「交付」に当たるか。受け取る側の名前に連結アカウントの登録の名前 (Stripe が出す) で足りるか
- 返した手数料を、返した月に元の月の請求書への credit note (返還インボイス) にする形でよいか (1 万円未満は義務が無いが、全部出す)。credit note の税は Stripe が 1 枚ごとに丸めるので、元の請求書の税の按分と 1 円違うことがある
- 手数料の役務の区分 (電気通信利用役務か、ふつうの役務か) と、税込みの 1 行で端数処理が 1 回になること。請求書の日付は確定の日 (次の月の 2 日ごろ) で、月の末日にしなくてよいか (要るなら `effective_at`)

テスト:

- 単体: 前の月の手数料をアカウントごとに足し、customer の構成・下書き (`account_tax_ids`)・行 (税率・額)・確定・`pay` (`paid_out_of_band`) を順に呼び、(A, M) を済みにする。二度回しても請求書は 1 枚 (済んだ (A, M) は Stripe を呼ばない)。途中で落ちた下書き・`open` は続きだけ。止まっていた古い月も出る。`stripe_account` に無いアカウント・`jpy` でない・0 円は出さない。`void` は無いものとみなす。2 枚あれば古い方。残高が 0 でなければ戻す (二度目は戻さない)。税 ID・税率がまちがっていれば何も作らない。返した手数料は元の月の請求書への credit note (`amount` = `out_of_band_amount` = 返した額)、二度目は作らない、同じ月に取って返した分も同じ回で出る、元の請求書が無ければその (A, M) は済まない。A の失敗で A の後の月は扱わず、ほかのアカウントは済む。次の回で A の続きが出る。月の境目は日本時間。テストのキーと本番のキーの印は別。設定の形。`/admin/payments` の一覧 (前のアカウントの分も・`void` の credit note は出ない) と取れないとき。`single` では仕事が無い
- e2e: 偽の Stripe に請求書と credit note の一覧を足し、`a` のアカウントの支払い済みの請求書を種に入れると、`a` の店の「決済」に請求書の PDF のリンクが出る (仕事は単体で確かめる。e2e では 1 分を待たない)

## PR 16: `saas` のメールを SES で送る (済み、#181)

`saas` の店のメール (客への注文の控え) と auth のログインのメールを、Amazon SES の SMTP の口からプラットフォームの送信ドメインで送る。**確かめていないアドレスには送らない。** `single` は変わらない (今の SMTP と `MAIL_FROM`。件名の改行だけ下のとおり)。control と店の DB の版は変えない。

- **送り方**: SES の SMTP の口 (`email-smtp.<region>.amazonaws.com`) に今の `Smtp.Send` で渡し、依存を足さない (SDK・自前の署名と比べた表は PR に)。`saas` の `SMTP_PORT` は 587 (STARTTLS) か 465 (最初から TLS) だけを受ける (`localhost` のときは任意)。`saas` でも `SMTP_HOST`・`SMTP_PORT`・`SMTP_USER`・`SMTP_PASSWORD` を受ける (`Unsplit` から `SMTP_HOST` を外す。`MAIL_FROM`・`SHOP_MAIL_TO` は受けないまま)
- **設定** (`saas`): `MAIL_FROM_DOMAIN` (小文字の host で port は無く、`SAAS_BASE_DOMAIN` の host と同じでもその下でもない。店の slug が送信のサブドメインを名乗れないため) と `SERVICE_NAME` (表示名に出すサービスの名前。1〜64 文字で制御文字は無い) と `SMTP_HOST`・`SMTP_USER`・`SMTP_PASSWORD` が要り、無い・形が違うと起動しない。ただし `SAAS_BASE_DOMAIN` の host が `localhost` のときだけ、`SMTP_*` は無くてよく (今のように標準出力に出す)、`SMTP_STARTTLS=false` を受ける (ほかでは起動しない。SES の鍵を平文で送らない)
- **差出人** (`saas`。アドレスは設定だけから組み、店の値を入れない。From は表示名とアドレスを別々に `Smtp` へ渡し、文字列に組んで読み直さない):
  - 店のメール: `<店の名前> (via <SERVICE_NAME>) <noreply@<MAIL_FROM_DOMAIN>>`。Reply-To は店の問い合わせ先で、`Buyers.Normalize` を通り `<>"(),;:[]\` を含まないときだけ `<addr>` で付ける
  - ログインのメール: `<SERVICE_NAME> <noreply@login.<MAIL_FROM_DOMAIN>>` (送信のサブドメインを分け、受け取る側の評判を分ける。§4。SES のアカウントごと止まるのは防げないので、上の「確かめていないアドレスには送らない」で守る)
  - 表示名は Unicode の Cc・Cf・Zl・Zp (制御・向きの文字・行と段落の区切り) と `@`・`<`・`>` を除き、店の名前は 64 文字までにして、ASCII でも必ず RFC 2047 の encoded-word にする (店の名前の `"`・`<`・`,` でアドレスを偽らせない。名前にアドレスらしいものを見せない)
  - configuration set は noren で選ばない (運用者が SES で 2 つの ID の既定にする)
- **確かめていないアドレスに送らない** (`saas`。プラットフォームの名前で他人のアドレスへ送らせると、苦情で SES のアカウントごと止まり全部の店のメールが止まるため):
  - ログインのメールは今のとおり Turnstile と上限のあとで送る
  - 決済の注文 (Checkout) のメールは今のとおり (お金を払わないと送れない。店が自分で払えば手数料だけで送れるが、店は招待だけで、店ごとの上限は PR 17)
  - 申し込みと予約 (`Reserve`。今はログイン無しの口) は、`saas` ではログインしていてアドレスのある買う人だけができる。アドレスの欄は出さず (名前の欄は残す)、注文のアドレスはその人の確かめたアドレス (POST のときの控えから引く) にして、今のとおり控えを送る。ほかの人には申し込みのボタンの代わりに「ログインして申し込む」(`/me` へ。ログインしたら商品の画面へ自分で戻る。アドレスの無い人には「メールアドレスをつないでください」) を出し、POST も断る。買う人のログインが閉じていれば (Turnstile が無い) 申し込みのボタンを出さない (キーの無いときの購入のボタンと同じ)。申し込みでは、他人のアドレスでその人の上限を使い切る・一覧に混ぜることもできなくなる
- **店への控え** (`saas`): 送らない (宛先の店の問い合わせ先は店の管理者が自由に書け、確かめていない。注文は管理画面にある。確かめた宛先と一緒に PR 17 で決める)。Reply-To は客が自分で返信するだけなので、確かめずに付ける
- **ログ** (`saas`): SMTP の失敗のログと例外には、SES の答えの文 (宛先のアドレスが入ることがある) を入れず、段階と番号だけを出す
- **件名の改行** (`single` でも): `Smtp` は件名の CR・LF を空白にする (店や商品の名前に改行が入っても注文のメールが止まらない)。宛先・差出人の改行は今のとおり断る
- **届かなかったアドレス**: SES のアカウントの抑止リストに任せ、noren は何も持たない。理由は**バウンスだけ** (苦情を入れると、1 つの店のメールを迷惑と押した人が、どの店のログインのコードも受け取れなくなるため。deploy.md)。`mail_suppression`・EventBridge の受け口・送る箱 (`mail_outbox`・`mail_due`) は作らない。送れなければ今のとおり、決済の注文のメールは Webhook の 500 で Stripe が再送し、申し込みと予約はログだけで送り直さず (注文は残る)、ログインのメールは失敗しても上限に数える
- **量**: ログインのメールはプラットフォーム全体で 1 時間 1000 通まで (control の `login_challenge` を店を問わず数える。行は 24 時間で消えるので索引は足さない。超えたら確認を作らず、答えは今のとおり「送りました」)。SES の送信の上限 (1 日と 1 秒の通数) は注文のメールと分け合うので、Turnstile を解かせて店を替え続けても注文のメールの分を使い切らせないため (超えると全部の店のログインのメールが 1 時間止まる。受け入れる)。本番の SES の 1 日の上限は、注文のメールの見込みに 24000 通を足したより大きくしておく (deploy.md)。SES が断ったときは上と同じ。店ごとの通数の上限は PR 17
- 店の SMTP の持ち込み・「この店を報告する」・よく知られた名前の確認は作らない (PR 17 と後のプラン)
- `Me.cshtml` の店ごとの送り手でのメールは `single` だけ (`saas` の `/me` はコードを送らない。今もフォームを出さないが、送る所でも `saas` を断る)
- deploy.md: SES の手順 (2 つのドメインの ID とそれぞれの Easy DKIM・DMARC (DKIM で揃う。Return-Path は SES の既定のまま)・本番のアクセス・アカウントの抑止リストはバウンスだけ・SMTP の資格情報 (2 つの ID だけに送れる IAM)・任意の configuration set・抑止リストに入ったアドレスは、客から「コードが届かない」と言われたら SES のコンソールか `aws sesv2 delete-suppressed-destination` で外す・1 通は 40 MB まで (添付は今の 20 MB で収まる))

テスト:

- 単体: 設定 (`MAIL_FROM_DOMAIN`・`SERVICE_NAME` が無い・形が違う・`MAIL_FROM_DOMAIN` が `SAAS_BASE_DOMAIN` と同じかその下、`SMTP_HOST` が無い (`localhost` では通る)、`SMTP_STARTTLS=false` は `localhost` だけ、`MAIL_FROM` は今も断る)。店のメールの From と Reply-To (`"`・`<`・改行を含む店の名前でもアドレスは設定のまま。問い合わせ先の形が違えば Reply-To が無い。店への控えは無い)。ログインのメールの From (店の要求の中で送っても `login.`)。申し込みは、ログインしていない・アドレスの無い人は POST も断り、ログインした人はアドレスの欄が無くその人のアドレスへ送る (フォームの `email` は読まない)。買う人のログインが閉じていればボタンが無い。`SMTP_USER`・`SMTP_PASSWORD` が無いと起動しない (`localhost` は通る)。`SMTP_PORT` は 587・465 だけ。ログインのメールの全体の 1 時間 1000 通 (別の店の確認も数える。`single` は数えない)。件名の改行は空白。`single` の From と申し込みのメールは今のまま
- e2e: `saas` のアプリを偽の SMTP につなぐ。ログインのコードは偽の SMTP のメールから読み、From が `noreply@login.<MAIL_FROM_DOMAIN>`。ログインした人が店で無料の商品を申し込むと、客への控えの From が `noreply@<MAIL_FROM_DOMAIN>` で Reply-To が店の問い合わせ先。ログインしていなければ申し込みのボタンの代わりに「ログインして申し込む」

## PR 17a: 店を止める・報告と問い合わせ (`saas`。済み、#183)

プラットフォームの管理者が店を止め・戻せる。誰でも店を報告・問い合わせできる。取引デジタルプラットフォーム消費者保護法に当たるものとして作り、売り手の情報の開示の請求と苦情の窓口を、報告と同じ 1 つの口にする。`single` は変わらない。

- **control の版 9**: `shop` に `pausedAt` (止めた時刻。NULL なら動いている) を足す。`report` (`id`・`shopId`・`email`・`kind`・`body`・`ip`・`createdAt`、索引 `(email, createdAt)`・`(ip, createdAt)`・`(createdAt)`) を足す。行は消さない (Turnstile を解き続ける相手に表を伸ばされるのは受け入れる)
- **止める・戻す** (`app.` の `POST /shop/pause`・`POST /shop/resume`。欄は slug): プラットフォームの管理者だけができる。相手は今の正式な slug の店だけで、古い slug・知らない slug は断る。`audit` に `platform.pause`・`platform.resume` (detail は slug) を書く。Stripe には何もしない
- **止めた店は、新しい注文を受けず、公開の画面を出さない。もうある注文と管理は今のとおり。**
  - 入口 (`UseShop`) の次の 1 か所で、次の下 (`StartsWithSegments`) と静的なファイル (`MapStaticAssets` の口) のほかを全部 503「この店は今、止まっています」(門番がそのまま返す)(報告の口へのリンクつき) (リンクは Turnstile があるときだけ) にする: `/admin`・`/staff`・`/login`・`/logout`・`/invite`・`/orders`・`/dl`・`/thanks`・`/tokushoho`・`/vendor/zxing` (QR の読み取り)
  - 止まるもの: 一覧・商品の画面と購入・申し込み・予約・お店について・`/me`・商品の画像 (管理画面の画像も出ない。受け入れる)。会場の販売 (`/staff/sell`) とダウンロードは続く (止めたいものは owner に消してもらう)
  - 止める前に作った Checkout が後で払われたら (コンビニ払いは数日後もある)、`api.` の Webhook は今のとおり納品し、注文のページとダウンロードも使える
  - 管理の画面の上に「この店はプラットフォームが止めています」と出す。手数料の請求書も今のとおり
  - アプリを PR 17a より前に戻すと、止めた店がまた開く (deploy.md)
- **報告の口** (`auth.` の `GET`・`POST /buyer/report?shop=<slug>`。店の外に置くので、ログインも店へのアドレスの同意も要らず、止めた店でも使える):
  - 店の足元 (`saas` だけ) と `/tokushoho` から「この店を報告する・問い合わせ」でリンクする (止めた店の画面と同じく、Turnstile があるときだけ)。slug は古いものでもよく、知らない slug は 404
  - 欄: 種類を 3 つから選ぶ (`report` 規約や法に反する店・商品 / `disclosure` 売り手の情報の開示の請求 / `complaint` 苦情・問い合わせ)、返事のアドレス (`Buyers.Normalize` を通るもの)、本文 (1〜2000 文字)
  - `auth.` の今の枝の確かめ (POST の Origin・`no-store`) に載せる。Turnstile を通ったときだけ書く (今の買う人のログインと同じ設定。action は `report` で、`Turnstile.Verify` は action を引数で受ける)。Turnstile が無ければ口は 404
  - アドレスごとに 24 時間で 5 件、`CLIENT_IP_HEADER` があれば IP ごとに 1 時間 10 件まで (超えたら書かずに「しばらくしてから」)。全体の上限で書くのを止めることはしない (窓口を塞がせない)。他人のアドレスで 5 件送られた人がその日送れないのは受け入れる
  - 送ると「受け付けました。運営から返事することがあります」と出す。メールは送らない (アドレスは確かめていないので、こちらから自動では送らない)
- **知らせ**: 受け付けたら `PLATFORM_NOTIFY_WEBHOOK_URL` (運用者の chat の incoming webhook。`{"text": …}`。無ければ黙る) に「報告 (<種類>) <slug> <app. の origin>」を送る (全体で 1 時間 100 通まで。超えた分は一覧にだけ出る)。送り方は今の `Notifier` (URL を引数で受ける形にする)。本文とアドレスは chat に載せない。店ごとの `NOTIFY_WEBHOOK_URL` は今のとおり `saas` で受けない (注文の知らせを運用者に流さない)
- **`app.` の画面**: 今の画面に 2 つ足す。
  - 「報告」: 新しい順に 50 件と「前へ」(`?before=<id>`)。時刻・店の今の slug・止めているか・種類・アドレス・本文。種類が `disclosure` の行には、その店の表記の販売業者・所在地・電話番号・問い合わせ先 (PR 17b の公開しない値も) を出す (`ForBackground` で開いた店の DB から `Settings` を作って読む。呼んでよい型に `PlatformHost` を足す。店の DB を開けなければ、その行だけ「読めません」)。外の人が書いた値はみな `Enc` を通す
  - 「店を止める・戻す」: slug の欄と 2 つのボタン
  - 返事は運用者がアドレスへ手で送る。報告の行を消す道は作らない
- PR 12b の「古い店の公開を止められない」は、これで止められる (deploy.md と 12b の文を直す)

要確認 (専門家。作るのを止めない): 取引デジタルプラットフォーム消費者保護法に当たるか。開示の請求に答える手順と、売り手が書いた所在地・電話番号 (確かめていない) で足りるか。報告の行 (IP も) を残す期間とプライバシーポリシーへの書き足し。

テスト:

- 単体: 版 9。止める・戻すはプラットフォームの管理者だけで、今の slug だけ、`audit` に残る。止めた店は一覧・商品・購入の POST・`/me`・商品の画像が 503 で、`/admin`・`/staff`・注文のページ・ダウンロード・`/thanks`・`/tokushoho`・静的なファイルと zxing は通り、管理画面に知らせが出る。止めても Webhook は納品する。報告: Turnstile が通らないと書かない。古い slug でも受け、知らない slug は 404。アドレスごと 5 件・IP ごと 10 件、知らせは 1 時間 100 通まで。種類・アドレス・本文が違えば 400。知らせに本文とアドレスが無い。`app.` の一覧と前へ、開示の行に表記の値。`single` の足元にリンクが無い
- e2e: `a` の足元から報告する → `app.` に出る → `a` を止める → `a` のトップが 503 → 戻すと開く

## PR 17b: 特商法の表記と最終確認 (済み、#184)

`saas` の店は、特商法の表記の必須の欄が埋まるまで注文を受けない。最終確認の表示は `single` にも出す。

- **必須の欄** (`saas`。判定は 1 つの関数): 問い合わせ先 (店のメールアドレス)・販売業者・運営責任者・所在地・電話番号・販売価格・商品代金以外の必要料金・支払方法・支払時期・商品の引渡時期・返品・キャンセル (動作環境は任意)。空か見本のまま (「(管理画面で設定してください)」と、所在地・電話番号の開示の文) なら欠けている。支払方法などの見本の文は、そのままでよい (noren の決済に合う文)
- **公開しない所在地と電話番号**: 「お店の設定」に「所在地と電話番号を公開せず、請求があれば開示する」を足す (両方の動き方。既定は切。入れたまま問い合わせ先を空にして保存することはできない (保存で断る))。入れても本当の値は欄に要る (判定は同じ)。入れると、`/tokushoho` はその 2 行に開示の文 (「請求があった場合、遅滞なく開示します。<問い合わせ先> までご請求ください」。報告の口があれば「か、報告・問い合わせの口から」を足す) を出し、本当の値は出さない。本当の値は店の DB の今の 2 行のままで、`app.` の開示の請求の行に出る (PR 17a)。個人の売り手のため
- **欠けているとき** (`saas`):
  - 商品の画面の購入・申し込み・予約のボタンの代わりに「この店は準備中です」を出す。POST も `Checkout.Start`・`Reserve` の頭で断る
  - 管理画面の「お店の設定」と最初の画面に、欠けた欄の名前を出す
  - スタッフの会場の販売は通信販売でないので止めない
- **表**: 今の `/tokushoho` の 1 つ (足元からのリンクは今もある)
- **最終確認** (特商法 12 条の 6。両方の動き方):
  - 商品の画面の購入・申し込み・予約のボタンの直前に、支払方法・支払時期・引渡時期・返品・キャンセルの 4 行と `/tokushoho` へのリンクを出す。数量と値段は今も同じ画面にある
  - Checkout の `custom_text[submit][message]` に、表記の URL を 1 行入れる (最後のボタンは Stripe の決済画面にあるため。1200 文字まで)

要確認 (専門家。作るのを止めない): 最後のボタンが Stripe の決済画面にあるとき、この表示で 12 条の 6 を満たすか。

テスト:

- 単体: 欠けた欄の判定 (空・見本のまま・問い合わせ先が空は欠け、支払方法の見本は埋まっている)。欠けた `saas` の店は、ボタンが無く POST を断る。埋めると買える。`single` は欠けても買える。公開しないを入れると表記に本当の値が出ず開示の文が出る (`single` は問い合わせ先だけを案内する)。最終確認の 4 行とリンクが出る。Checkout に `custom_text` が付く
- e2e: 種の店 `a` は表記を埋めておく。表記を埋めていない店 `b` の商品の画面に「準備中」

## PR 17c: 上限 (`saas`。済み、#185)

店ごとの上限を設定の値で持つ。数は仮で、持ち主が後で決める。プランは 1 つで、画面を作らない。`single` は変わらない。

- **設定** (`saas`): `SHOP_FREE_BUYERS_PER_MONTH` (既定 1000)・`SHOP_STORAGE_MB` (既定 1024)。正の整数でなければ起動しない
- **手数料の無い注文** (`channel` が `online` で `method` が `free`・`cash`。申し込みと当日払いの予約):
  - 店ごとに、注文の `createdAt` の日本時間の月で数える。店の DB の注文から数え、表は足さない
  - 数えるのは、その月に手数料の無い注文をしたアドレスの数 (同じ人の何件も 1 つ)。上限に達したら、その月にまだ数えていないアドレスの `Reserve` を断る (「この店は今月の申し込みの上限に達しました」)。同時に来て数件超えるのは受け入れる
  - 荒らしが多くのアドレスで使い切ったときは、運用者が設定の値を上げて起動し直す (店ごとの値と画面は作らない)
  - お金を払う注文と会場の販売は数えない (手数料を取る・通信販売でない。§7)
  - `saas` の店のメールは注文の控えだけで、手数料の無い注文の控えの宛先は申し込んだ本人の確かめたアドレス (アドレスごとに 1 時間 5 件。今の `Reserve`)。なので店ごとのメールの通数は別に数えない
- **ファイル** (送るファイルと商品の画像):
  - 店の `ProductsDir` の合計で数え (書きかけの `.uploading` も。落ちて残ったものは同じ名前で上げ直すと消える)、表は足さない
  - `saas` の送るファイルのアップロードには Content-Length が要る (無ければ 411)。「今の合計 − 同じ商品の同じ名前 (`SafeFileName` のあと) の古いファイルと書きかけ + Content-Length」が上限を超えれば、読む前に 413。画像は今の大きさの確かめに合計を足す
  - 同じ店のアップロードと画像の保存は、プロセスの中で 1 つずつ (`single` も。画像の番号もこの中で決める。確かめから書き終わりまで。大きいアップロードの間、同じ店の画像は待つ。入れ替えで 2 つのプロセスが重なる間に少し超えるのは受け入れる)
- **見せる**: 管理画面の最初の画面に「今月の申し込み・予約のアドレス N / 上限」と「ファイル X / Y MB」

要確認 (作るのを止めない): Cloudflare Tunnel を通っても、ブラウザのアップロードの Content-Length が届くか (届かなければ `saas` のアップロードが全部 411 になる)。

テスト:

- 単体: 設定の形。上限のアドレスの数で `Reserve` を断り (数えたアドレスは続けて申し込める)、払う注文と会場の販売は数えない。月の境目は日本時間。Content-Length が無いと 411、上限を超えると 413 で、どちらも何も残らない。同じ名前の置き換えは古い大きさを引く。画像も上限で断る。`single` は数えず Content-Length も要らない
- e2e: 無し (単体で足りる)

## PR 18: 独自ドメイン (`saas`。済み、#187)

店の owner が自分のドメイン (`shop.example.com` など) を店の正式な URL にできる。Cloudflare for SaaS の Custom Hostnames に任せ、Cloudflare の状態 (有効か・証明書) は noren に写さず、画面を開いたときと正式にするときに Cloudflare から読む。noren が持つのは、店とドメインの結び付き・持ち主の確認の値・どれを正式にしたかだけ。

- **設定**: `CLOUDFLARE_API_TOKEN` (SSL and Certificates の書き込み)・`CLOUDFLARE_ZONE_ID`・`CUSTOM_DOMAIN_TARGET` (店が CNAME を向ける先。Cloudflare の fallback origin の名前) の 3 つがそろえば開く。一部だけなら起動しない。`CLOUDFLARE_API_URL` と `DNS_JSON_URL` (既定は Cloudflare の DNS over HTTPS の JSON、`https://cloudflare-dns.com/dns-query`) は偽のためだけ (`SAAS_BASE_DOMAIN` が localhost のときだけ替えられる)
- **control の版 10**: `shop_domain` (`hostname` 主キー・`shopId`・`token`・`createdAt`・`verifiedAt`) と `shop.domain` (正式なドメイン。NULL ならサブドメイン)。`token` は行ごとの 128 ビットの乱数
- **持ち主の確認は noren の TXT** (`_noren.<ドメイン>` に `token`)。Cloudflare は CNAME が向いていれば有効にするので、Cloudflare の `active` だけでは「その店の」ドメインと言えない (先に足した別の店や、外したあとに残った CNAME で取られる)。行を消せば `token` も消えるので、古い TXT は次の行に効かない
- **足す** (owner だけ。画面は `/admin/domain`、`audit` に残す): 小文字の ASCII の host (ラベルは英数字と `-` で、端は `-` でない。ラベルは 63 文字まで・点を含み、最後のラベルは数字だけでない・253 文字まで。日本語のドメインは `xn--` の形で入れる) で、`SAAS_BASE_DOMAIN`・`MAIL_FROM_DOMAIN`・`CUSTOM_DOMAIN_TARGET` とその下は断る。別の店の行があれば断る。店に 3 つまで (Cloudflare は数で課金)。行が無ければ書き、そのあと Cloudflare を「整える」: 名前で引いて、無ければ作り (`POST /zones/{zone}/custom_hostnames`、`ssl: {method: "http", type: "dv"}`)、`moved`・`deleted` なら同じ `ssl` で `PATCH` して確かめ直させる (Cloudflare は時間切れのあと自分では確かめ直さない)。自分の店の行を足し直すと、行はそのままで整える。整えたあと行が消えていれば (同時に外した)、作ったものを消す (整えるのはどこでも同じ 1 つ)。apex は Cloudflare の apex の扱いが要るので、画面ではサブドメインを勧める (noren は確かめない)
- **見せる**: 画面を開いたときに Cloudflare から名前で引き (取れなくても画面は出す) (`hostname.exact`)、有効か・証明書・`verification_errors` と、置く 2 つの記録 (CNAME と TXT) を出す
- **正式にする** (owner): 先に Cloudflare を整え、そのときに `status` と `ssl.status` がどちらも `active` で、DNS over HTTPS で TXT が `token` と合えば (引用符を外し、分かれた文字列はつなぐ)、1 つのトランザクションで、行がまだ店のもので `token` も同じなら `verifiedAt` と `shop.domain` を書く。TXT は毎回見るので、消さずに残すと画面に書く。サブドメインと前の正式なドメインはここへ 301 (前のドメインは Cloudflare に残るので、古いリンクと QR が生きる)。クッキーは Host ごとなので、みなログインし直す。TXT を足した直後は DNS の否定のキャッシュで数分通らないことがあると画面に書く
- **外す** (owner): Cloudflare から消し (無ければ済み)、そのあと 1 つのトランザクションで行を消し、正式なドメインならサブドメインに戻す。Cloudflare で消せなければ何も変えない
- **整え直す仕事**: 1 時間ごとに、行のあるドメインをみな整える (無ければ作り、`moved`・`deleted` なら `PATCH`)。正式なドメインの DNS が一度壊れて直ったとき、owner が入れなくても (ログインの戻り先がそのドメイン) 誰も押さずに戻り、前の正式なドメインの 301 も切れない
- **確かめないままの行の期限** (PR 18 の続き): 他の店の名前を取ったままにすることと Cloudflare の数の課金を、運用者の手無しに限る
  - 期限切れ = `verifiedAt` が無く、`createdAt` から `CUSTOM_DOMAIN_UNVERIFIED_DAYS` 日 (既定 7。正の整数でなければ起動しない) を過ぎたこと。`createdAt` は書き換えないので、一度切れた行は戻らない
  - 期限切れの行は正式にできず (書くトランザクションで見る)、足し直し・「確かめ直す」も断る (Cloudflare を整えない)。続けるなら外して足し直す (新しい行と新しい TXT の値)
  - 整え直す仕事は、期限切れの行を整えずに消す: Cloudflare から消し、行がまだ期限切れなら消して `audit` に残す (人は無し)。そのあとどの店にもその名前の行が無ければ、もう一度 Cloudflare から消す (その間に作られたもの)。Cloudflare で消せなければ行を残し、次の時間にまた試す
  - 仕事が Cloudflare を消す間に、同じ名前の正式なドメインはできない: 期限切れの行は正式にできず、行を消す道 (外す・放す・この仕事) はどれも先に Cloudflare を消すので、外して足し直した行の Cloudflare は作り直しで、有効までに分の単位がかかる。消された新しい行の Cloudflare は次の整え直しで戻る
  - 画面は確かめていない行に期限を出し、切れた行には「外して足し直す」とだけ出す
- **入口**: Host (port を外す) が店の `shop.domain` ならその店、`verifiedAt` のある別の行ならその店の正式な origin へ 301、確かめていない行は店にしない。入口の 301 はどれも `no-store` (「PR 8」の古い slug と同じ。戻したときにブラウザが古い行き先を覚えていない)。店の origin は control の `shop.domain` か slug から組む (1 か所)。手元と e2e では `http://<ドメイン>:<SAAS_BASE_DOMAIN の port>`
- **戻れないとき**: 正式なドメインの DNS が壊れると、ログインの戻り先も壊れたドメインになり owner は入れない。他の店が先に足して確かめないままのドメインもある。どちらも運用者に頼み、プラットフォームの管理者が `app.` でドメイン (host を入れる) を放す: 外すと同じこと (Cloudflare から消し、行を消し、正式ならサブドメインに戻す) を店に代わってする。行は始めに読んだ店のものだけを消す (その間に外され別の店が足した行は消さない)。`audit` に残す
- 受け入れること: TXT は確かめるときに 1 回見るだけなので、正式なドメインの登録が切れて他人の手に渡ると、ログインの券とクッキーはそちらへ行く (独自ドメインに付きもの)

テスト:

- 単体: 設定の形。足す名前の決まり (日本語のままは断る)・3 つまで・別の店の行・自分の行の足し直し・Cloudflare に残ったものを使う・`moved` は PATCH で確かめ直させる (足す・正式にする・仕事)。`active` でない・TXT が無い・違う・外したあとの古い TXT では正式にできない。入口 (正式なドメイン・サブドメインと前のドメインから 301・確かめていない行と外したドメインは店にしない)。放す。仕事は行のあるドメインを整え、期限切れの行は Cloudflare と行を消す (確かめた行は残す)。期限切れの行は正式にも足し直しもできない。owner でなければ何もしない
- e2e: 偽の Cloudflare と偽の DNS で owner が足して正式にし、ブラウザがそのドメインで店を開いてログインでき、サブドメインから 301 する (e2e のドメインは `*.localhost`。手元では `SAAS_BASE_DOMAIN` の port 込みで比べるので、`localhost` の下の名前も足せる)

## PR 19: セルフホストの店を取り込む (`import-shop`。済み、#191)

運用者が、セルフホストの noren の DB とファイルを `saas` の新しい店に写す。画面は作らない (まれな運用の作業)。

- **口**: `/usr/src/app/Noren import-shop <slug> <noren.db> <PRODUCTS_DIR> [--failed <code,…>]`。アプリと同じ環境変数の `saas` で動き、アプリの PVC を付けた一時の Pod で流す (イメージにシェルが無い。DB (`-wal` があれば一緒に) とファイルは、先にシェルのあるイメージの一時の Pod で同じ PVC の `SHOPS_DIR` の外に置く)。済めば 0、断れば理由を出して 1 (1 ならやり直す)。`import-shop` はアプリを組む前に分かれ、1 時間ごとの仕事などは動かさない。店の DB は `ForBackground(id, "import-shop")` で開く (呼んでよい型に取り込みの型を足す)
- **読むファイルの決まり (これ 1 つ)**: 置いたもの (DB・`-wal`・商品のファイル) は、リンクを辿らずに見て普通のファイルで `nlink` が 1 のものだけ、開いたものが同じファイル (dev・ino) なのを確かめて読む。違えば断る。フォルダもシンボリックリンクなら断る。読んだものは、取り込みが毎回新しく作る空のフォルダ `SHOPS_DIR/<id>/import-<乱数>/` に写す (DB と `-wal` は `db/`、商品のファイルは `products/`。`-shm` は写さない。SQLite が作り直す)。DB は写しだけを開くので、SQLite が書くのは写しだけで、置いたものと control.db には触れない。このフォルダは済んでも断っても消す (落ちて残ったものは店に使われず、運用者が消す)。Linux のほかでは断る
- **店の状態は 1 か所で決める**: 正式な slug の店 (「PR 12b」で作った店) で、メンバーが居れば断る。メンバーが 0 人で店の DB に商品か注文があれば「済み」、無ければ「空」(行のトランザクションは 1 つで、メンバーが 0 人の間は誰も店に書かないので)。始めにこれを読み、「済み」なら `shop.import` が無ければ書いて 0 で終わる。「空」なら control の 1 つのトランザクションでメンバーが 0 人なのを確かめ直してその店の招待を消す (`audit`)。owner の招待のリンクは済んでから `app.` で出す (「PR 12b」の出し直し)
- **古い DB は信用しない** (断れば店の行は何も書かない):
  - 写しを (版を流す `Db` を通さずに) 開き、`trusted_schema = OFF`。行は読むだけ
  - `user_version` が今の版より新しい・`integrity_check` が `ok` でない・トリガーかビューがある・`product`・`variant`・`purchase`・`purchase_item`・`setting` のどれかが普通の表でない (仮想表も断る)、なら断る
  - 読むのは版 1 の列だけ (どの版の DB にもある)。型が違う・知らない種類・状態・`channel`・形の違う商品の slug・負の値段・1 未満の数・先の `createdAt` は断る。`method` は Stripe の支払い方法の名前が入るので、64 文字までの文字列なら受ける。注文の `token`・`code` は `Rand` の作る形 (文字と長さ) でなければ断る
  - 設定は今の保存と同じ確かめ (リンクの形・長さ・HTML の消毒) を通す。無い欄は今の画面と同じ見本の値。通らなければ断る (古いアプリで直してから)
  - ファイルは、DB にある商品の、古いアプリが出すものだけを写す (送るファイルは `files/` の `.uploading` 以外、画像は `images/` の `NN.ext`。残りの名前は古いアプリも使わないので飛ばす)。上の決まりに合わないもの・`SafeFileName` のままでない送るファイルの名前は断る。合計の上限 (「PR 17c」) は見ない (超えれば店のアップロードが 413 になるだけ)
- **払われうる注文**は断る (古いキーの Checkout は払っても届かない): `open`・`pending` で、期限 (`expiresAt`、無ければ作って 24 時間。Checkout の Session と同じ) から 3 日 (Stripe の Webhook の再送の間) が過ぎていないもの、と `online` の `pending` で `expiresAt` が無いもの (銀行振込。Stripe の期限が分からない)。古いアプリを動かしたまま終わるのを待つ。終わらないものは、運用者が古いダッシュボードで終わっている (取り消した) のを確かめ、その注文の `code` (画面の番号) を `--failed` で渡す。期限から 3 日過ぎたものと渡したものは払われないので、`open` は `expired`、`pending` は `failed` で写す
- **写すもの**: id もそのまま。注文の `buyerKey` (セルフホストの control.db の人)・`feeAmount`・`paymentIntentId`・`squareNonce` は版 1 に無いので落ちる。`session`・`login` も写さない
- **順**: 状態を読み招待を消す → 確かめて `import-<乱数>/` に写す → 店の DB の 1 つの書くトランザクション (`BEGIN IMMEDIATE`。同時に流れた取り込みもここで 1 つずつになる) で状態を読み直し、まだ「空」なら行を書き、設定は `ON CONFLICT (key) DO UPDATE` で書き (設定だけの DB のやり直しは同じ値の書き直し)、店の `products/` を消して `import-<乱数>/products/` を rename で置き、commit。「済み」なら何も書かずに 0 の道へ → `shop.import` が無ければ `audit` (人は無し、detail は件数)。店の `products/` に触れるのはこのトランザクションの中だけ (行が無いうちは誰も読まない。commit のあとは消さない)。なので commit のあとに落ちても、やり直しは「済み」で `audit` を書くだけで、ファイルは残る
- **古いアカウントの返金**: 古いアカウントのイベントは届かないので、`saas` の注文の一覧で、取り込んだ Stripe の注文 (`sessionId` があり `feeAmount` が無い。`saas` の Checkout の注文はいつも `feeAmount` を持つ) に、owner だけ 1 つのボタンを出す: 支払い済みなら「返金済みにする (届けるのを止める)」、返金済みなら「支払い済みに戻す (返金が失敗・取り消しになったとき)」(古いダッシュボードではアドレスか金額で探す、と添える)。確かめのチェックが要る。control の 1 つのトランザクションの中で owner なのを確かめ、店の DB では取り込んだ注文 (上の条件) で今の状態が画面のときと同じ行だけを `paid` と `refunded` の間で替え、`audit` (`order.refund`・`order.unrefund`、detail は注文の `code`)
- **手順** (deploy.md): 古いアプリで商品を全部非公開にして新しい注文を止める → 古い Stripe のダッシュボードで届いていないイベントが無い (メールの送れなかった注文も残らない) のを確かめ、払われうる注文が終わったら古いアプリを止める → `app.` で店を作る → DB とファイルを PVC に置いて `import-shop` (1 ならやり直す) → 置いたものを消す → `app.` で招待のリンクを出して owner に → owner が新しい Stripe のアカウントを作り (「PR 14」)、今のドメインを独自ドメインにし (「PR 18」。`/orders/<token>` と QR が生きる)、古いアカウントの Webhook の送り先を消す

テスト:

- 単体: 写す (列・id・設定・ファイル・`-wal` の中身・知らない `method`・古いアプリが使わない名前は飛ばす。`buyerKey`・`feeAmount` が落ち、期限から 3 日過ぎた `open` は `expired`・`pending` は `failed`。置いたものは変わらない)。断る (店にメンバー・知らない slug、新しい版・トリガー・ビュー・表でない・型の違い・期限から 3 日の内の `open`・`pending`・`expiresAt` の無い `online` の `pending` (`--failed` に `code` を渡せば `failed`)・形の違う slug と種類・保存を通らない設定・シンボリックリンク (DB・`-wal`・ファイル・フォルダ)・ハードリンク・`SafeFileName` のままでない送るファイルの名前) ときは店の行もファイルも無いまま。招待は消える。前に落ちた取り込みのファイルは置き換わる。「済み」のやり直しは `audit` を書いて 0 で、ファイルは残る。同時に 2 本流しても行もファイルも 1 つ分。設定だけの DB のやり直しも 0。一時のフォルダは残らない。返金済みにする・支払い済みに戻す (owner だけ・取り込んだ注文だけ・画面のときと状態が違えば替えない・`saas` の Checkout の注文は `feeAmount` を持つ・`audit`)。`ForBackground` を呼ぶ型の一覧
- e2e: 無し (画面のボタン 1 つは単体で足りる)

# ここから下は未確定 (作る前にそれぞれ設計レビューする)

ここから下は SaaS の全体の下書きです。第 1 段のあとの PR は、作る前にその範囲の設計をこの文書で詰め、レビューを通してから作ります。

## 2 つの動き方

環境変数 `NOREN_MODE` で切り替えます。同じイメージ・同じコードです。

| もの             | `single` (既定。セルフホスト)               | `saas`                                             |
| ---------------- | ------------------------------------------- | -------------------------------------------------- |
| 店               | 1 つ (id `default`)                         | いくつも。Host から決める                          |
| DB・ファイル     | 今の `DB_PATH`・`PRODUCTS_DIR` (移行は無い) | 店ごと (1・8)                                      |
| URL              | `PUBLIC_URL`                                | `<slug>.<SAAS_BASE_DOMAIN>` と独自ドメイン         |
| 管理者・スタッフ | 今の 1 つの IdP とロール (`OIDC_*`)         | Google・Microsoft と店ごとの `member`              |
| 買う人のログイン | 既定で切る。`BUYER_LOGIN=email` で開く      | 使える                                             |
| 決済             | 今の Stripe のキー                          | プラットフォームの Stripe と店ごとの連結アカウント |
| メール           | 今の SMTP                                   | プラットフォームの送信ドメインか店の SMTP          |
| 料金と上限       | 無い                                        | プランで決める                                     |

どちらも店のデータは `ShopContext` から取ります (第 1 段の決まり)。`single` はいつも同じ店、`saas` は Host で引きます。

## 1. 店 (テナント) の持ち方

方向: 店ごとの SQLite (`SHOPS_DIR/<shopId>/`) と、店をまたぐものだけの共通の SQLite (`CONTROL_DB_PATH`)。セルフホストの DB がそのまま店 1 つ分。足りなくなったら PostgreSQL (Npgsql) へ。

- control の表: `shop`・`shop_slug`・`shop_domain`・`admin_user`・`member`・`invite`・`buyer`・`buyer_identity`・`buyer_consent`・`provision_log` (3 年残す)・`login_challenge` (まちがいの数もここで数える)・`login_ticket`・`session`・`stripe_account`・`fee_invoice`・`report`・`audit` (使った量の表は持たない。「PR 17c」)。形の変更は第 1 段の決まり
- **一度使った slug は別の店に渡さない** (印刷した QR と古いリンクが他人の店へ行くため)。`shop_domain` は UNIQUE で、正式なものは店に 1 つ
- `stripe_account` の id は UNIQUE で行を消さない (古いアカウントのイベントからも店を引くため)。入れるのはプラットフォームが作った id だけ。control の `session` は id をトークンのハッシュで持ち、**ハッシュ・今の店・種類 (管理か買う人か) の 3 つで引く**。役は控えに写さず毎回 `member` から引く
- `single` は買う人のログインを開いたときだけ `DB_PATH` の横に `control.db` を作る。DataProtection の鍵 (店の SMTP のパスワードを包む) は Secret の証明書で包む。証明書も別にバックアップし、替えるときは古いものを `UnprotectKeysWithAnyCertificate` に残す

店をまたいで見えないことの守り方:

- 店を決めるのは入口の `ShopResolver` だけ。知らない Host は 404。プラットフォームの Host (`auth.`・`app.`・`api.`・`account.`) からは店を決めない。Host に関係なく通すのは `/api/health` だけ
- **Host 以外で店を決める道は `ShopContext.ForBackground(shopId, reason)` だけ。** `shopId` は control の信頼できる行から引き、リクエストの値から作らない。呼んでよい型の一覧を構成のテストで確かめる。正式でない Host (古い slug・古いドメインなど) は何よりも先に正式な origin へ 301。ログインとフォームは正式な origin でだけ動く

## 2. 店の URL

方向: サブドメイン `<slug>.<SAAS_BASE_DOMAIN>` を基本、独自ドメインは後。IdP とのやり取りは `auth.<SAAS_BASE_DOMAIN>` の 1 か所。`www`・`app`・`auth`・`account`・`admin`・`api`・`mail`・`static` などの slug は予約する。

ログインの窓口 (`saas` だけ。`single` は今のように戻りで控えを作る):

1. 店の Host で「ログイン」(POST): ランダムな値のクッキー (30 分、その Host だけ。「PR 11a」) を付け、そのハッシュ (`bind`) を付けて auth へ。`to` は `/` で始まる店の中のパスだけ
2. auth が IdP とやり取りし、60 秒・1 回きりの引換券 (DB にはハッシュ。`bind`・種類) を作り、**control から組んだ店の正式な origin** へ送る (`to` や Host からは組まない)
3. 店は **1 のクッキーのハッシュが引換券と合い、種類が頼んだものと同じときだけ** 控えを作る (ログインの CSRF を断つ)。買う人の引換券で管理の控えは作らない。逆も同じ

クッキー・CSRF (店どうしは same-site なので SameSite=Lax が守りにならない。Public Suffix List には申請するが、載るまでも守れる形にする):

- `saas` では全部のクッキーを `__Host-` と `Secure` にする (兄弟のサブドメインからの上書きを断る)。e2e の `*.localhost` でも確かめる
- `Origin` は今の店の正式な origin と比べる (正式でない Host は先に 301)。メールのリンクも control の値で組む。`saas` では状態を変える要求で `Origin` が無く `Sec-Fetch-Site` も `same-origin` でないものを断る。外す口は 1 か所の一覧 (Stripe の Webhook と、後で SES の知らせ。OIDC の戻りは GET なので下の GET の一覧で守り、`/api/health` は入口が先に答える)
- 全部の応答に `frame-ancestors 'none'` と `X-Frame-Options: DENY` (`single` でも)。GET で状態を変える口は一覧のもの (`/staff/square`・`/login/complete`・OIDC の戻り) だけで、`Sec-Fetch-Dest` が `document` でないと断る (OIDC の戻りと `/login/complete` は、あって `document` でないときだけ。「PR 9」「PR 10a」)。`/staff/square` は 1 回きりの値を注文に書いて照らす

独自ドメイン: Cloudflare for SaaS (「PR 18」)。`SAAS_BASE_DOMAIN` は他と共有しない専用の登録ドメインの apex。

## 3. 店の管理者のログイン

方向: Google と Microsoft (`common`) を最初から、Apple と一般の OIDC は後。役は `owner` (Stripe・プラン・メンバー・削除。1 人以上)・`admin`・`staff`。`single` は今のロールのまま (`IMembership` を 2 つ)。

- 人の鍵は `(provider, subject)` (provider は設定の名前。「PR 10a」)。Microsoft は `<tid>:<oid>` (`sub` がアプリの登録ごとに違う)。発行元の確認は `AadIssuerValidator` (自前にしない)。招待のリンク (7 日) は確認の画面だけで、POST とログインで受ける。IdP がそのアドレスを今も持つと言える (4 の表) ときだけすぐメンバー、違えば owner の承認待ち
- **管理者とスタッフには auth の控えを持たない。** 毎回 IdP を通し `prompt=select_account` (会場の共用の端末のため)。`app.` の控えは店を持たず、店の Host で使えない。管理者の控えは 12 時間で、使っても延ばさない (ログインし直しは求めない。Stripe・メンバー・店の削除の操作は `audit` に残す。「PR 12a」)。役を外したら控えをすぐ消す
- owner の戻し方は作らない。店は owner を 2 人以上にし、全員がログインできなくなった店は新しい店を作る (「PR 12b」)。プラットフォームの管理者は環境変数 `PLATFORM_ADMINS` だけ (画面から足せない)。全部の操作を `audit` に残し、消す道を作らない

## 4. 買う人のログイン

方向: 1 通にリンクとコードを入れるメールの確認と、OIDC (Google・Microsoft・Apple、一般の OIDC は後)。どれでも同じ 1 人。`saas` では `auth.` で行い引換券で店へ渡す。`/orders/<token>` は今のままログイン無しで使える。パスワードは持たない。

- **リンクは頼んだのと同じブラウザでしか通さない** (違えばコード)。リンクは確認の画面だけで POST で使う。コードは 6 桁・10 分・5 回、DB にはハッシュ。**アドレスごとに 24 時間で 10 回まちがえたらリンクだけにする** (コードの 5 回だけでは 1 日 600 回試せる)
- 上限: アドレスへ 1 時間 5 通・IP から 1 時間 20 回。ログインのメールは店の枠でなくプラットフォームの枠で数える。IP は `CLIENT_IP_HEADER` で読む (Tunnel を通らずに届く道が無いときだけ信じる)
- `saas` ではログインのメールと認証の無い口に Turnstile。ログインのメールと注文のメールで SES の configuration set と送信のサブドメインを分ける。アドレスの有無を漏らさない。Apple は `form_post` なので、Apple のスキームだけ相関と nonce のクッキーを `SameSite=None; Secure` (auth の Host だけ)

アドレスでつなぐのは、IdP がそのアドレスを今も持つと言えるときだけです。

| 場面                                                                    | 決まり                                |
| ----------------------------------------------------------------------- | ------------------------------------- |
| メールで確かめた                                                        | そのアドレスの `buyer` を作る・つなぐ |
| Google の `email_verified` が真で `@gmail.com` か `hd` が合う           | つなぐ                                |
| Apple の `email_verified` が真で Apple 自身のアドレス                   | つなぐ                                |
| それ以外の Google・Apple、Microsoft の全部、`email_verified` が無い・偽 | つながない。コードを通したらつなぐ    |
| **店や人が登録した IdP・`single` の `BUYER_OIDC_*`**                    | **決してアドレスでつながない**        |
| 2 つの `buyer` をまとめる                                               | 両方にログインできた人だけ            |

- 注文は確かめたアドレスか `buyerId` で結ぶ。アドレスで結ぶのは注文を作ってから 1 年だけ (持ち主が替わるため)
- 控えは 30 日 (最長 90 日)。auth にも 30 日の控え。**初めての店には黙って引換券を出さない**: 本人が「アドレスを知らせます」を押したときだけ出し `buyer_consent` に、渡すたびに `provision_log` に書く
- 最初は店ごとに見せる。全部の店の一覧 (`account.`) は後で、店から預かった注文のアドレスで索引を作らない (委託の範囲を超える)。注文は店が持ち主で、プラットフォームは委託先。店を消すときは DB と CSV を owner に渡し 30 日のちに消す。管理者が店のファイルを開いたら記録する。規約とポリシーは持ち主が専門家と決める

## 5. 決済

方向: direct charges。連結アカウントは Accounts v2 で、フルのダッシュボード・手数料と損失は店。イベントは v2 の thin events だけ (v1 の OAuth・`charges_enabled`・`account.updated` は使わない)。

**Stripe でできることは Stripe に任せます。** 返金・不審請求・入金・領収書は、店が自分の Stripe のダッシュボードで扱い、noren に返金と不審請求の画面は作りません。Stripe の状態を noren の表に写すのは、取って来るかリンクで済まない所だけです (全額の返金で注文を止めるのは第 1 段のとおり)。

- アカウントは `POST /v2/core/accounts` で作り、本人確認と口座は Account Links v2 の画面で店がする。**戻りは何も決めない。** 決済できるかは noren に写さず、管理画面を開いたときと Checkout を作るときに Stripe から読む (「PR 14」)。リンクを作るのは owner だけで、`audit` に残す。既にある Stripe のアカウントはつながない (取り込む店も新しいアカウント)
- `StripeApi` を型で 2 つに分ける: 連結アカウントの側は `Stripe-Account` (v2 は `Stripe-Context`) が必須で無ければ例外、プラットフォームの側 (`application_fees`・`/v2/core/*`) は付けない
- 手数料は注文を作るときに `feeAmount` に書く。0 円と当日払いからは取らない
- Webhook は `api.` の 1 つの送り先。本文は信じない (第 1 段の決まり)。`context` で店を引き Stripe から読み直す。知らない `context` は 200 で捨て、読めなければ 500
- **納品する前にそろえる** (「PR 13」): (1) Session ID、(2) `amount_total`、(3) `application_fee_amount` が `feeAmount`。§5 の下書きにあった (4) (`application` がプラットフォーム) は (1) が含むので外した。失効と未入金は (1) だけ
- `livemode` がキーと違うイベントは捨てる。`saas` では `metadata[origin]` と `NOTIFY_WEBHOOK_URL` を読まない。店の Host の `/api/stripe/webhook` は何もせず 404 (「PR 13」)。手数料は全額の返金なら返す (`POST /v1/application_fees/<id>/refunds`、1 回だけ。店がダッシュボードで返すので `refund_application_fee` は付かない)
- 月ごとの適格請求書 (登録番号・税率ごとの税・返した手数料): **Stripe の Invoicing と税率 (Tax Rates) で出す** (持ち主の決定。「PR 15b」)。登録番号などは設定の値で、noren の状態は最小にし Stripe の持つものを写さない。確かめられない税の細部は「要確認 (税理士)」と書く

v2 にして残る穴 (作る前に確かめる):

- 取り込んだ店の古いアカウントの返金は届かない (「PR 19」の「返金済みにする」)。店がアカウントを閉じた・止められたときのイベントは受けない (Checkout を Stripe が断り「この店は今、決済を受け付けていません」と出る。「PR 14」)。`Stripe-Account` で作った決済の `application` (PR 13 の前)。コンビニ払いが direct charges で使えるか。署名は自前 (`StripeSignature`)、thin events の読み取りと v2 の API は HttpClient。v2 の `Stripe-Version` は `StripePlatform.ApiVersion` (1 か所)

日本の決まり (登録を開ける前に専門家に確かめる): 特商法の表記の必須の欄が埋まるまでお金を取る商品を公開しない (伏せる書き方も可)。Checkout の前に 12 条の 6 の最終確認を出す。取引デジタルプラットフォーム消費者保護法に当たるなら売り手の情報と開示・苦情の窓口。資金移動業に当たらないこと。Square POS の戻り先を店ごとに登録する必要があるか。

## 6. メール

方向: Amazon SES のプラットフォームの送信ドメインから送る (「PR 16」)。店の SMTP の持ち込みは後のプラン。`single` は今の SMTP。

- **表示名はいつも「店の名前 (via サービス名)」**、Reply-To は店。足元に「この店を報告する」。よく知られた名前の店は確認待ち
- **店の SMTP の SSRF**: 引いたあとの IP で私的・ループバック・リンクローカル・クラスタの範囲を断り、その IP にそのままつなぐ。ポートは 25・465・587。店ごとの通知の Webhook も同じ守りと https だけ
- 届かなかったアドレスは SES のアカウントの抑止リストに任せ、noren は持たない。送る箱 (`mail_outbox`・`mail_due`) も作らず、送れなければ Webhook の 500 で Stripe が再送する (「PR 16」)。店ごとの通数は数えない (「PR 17c」)

## 7. 料金と上限

方向: 最初は手数料 (税込みの割合) だけ、月額 (Stripe Billing) は後。数字は持ち主が決める。

- 月額が入るまで、有料の機能は管理者が `shop.plan` を入れた店だけ。手数料の無い取引は上限で抑える。登録は Google か Microsoft が要る。売り手の情報を集める。お金を取る商品は Stripe の確認と特商法の表記のあと。新しい店は `noindex`。報告の窓口と店を止める操作を置く

登録を開ける時期: 誰でも登録できるのは PR 12・15・17 が入り、規約・ポリシー・登録番号・専門家の確認が済んでから。それまで登録は招待だけ (PR 12b)。招待だけでも、本物の客を受けるのは docs/deploy.md の「`saas` を本番に出す前に」が済んでから。

## 8. ファイルの置き場

方向: 最初は店ごとのフォルダ。`IFileStore` の後ろに隠し、R2 は要るときに AWSSDK.S3 で (署名を自前にしない)。使った量は表に持たず、そのとき数える (「PR 17c」)。
`saas` では、Content-Length が無い・1 ファイルの上限を超える・店の枠を超えるアップロードを読む前に断る (「PR 17c」)

## 9. セルフホストから SaaS へ、と切り替え

`NOREN_MODE` を入れなければ `single` で、今の環境変数のまま動きます。起動時に `NOREN_MODE` で `IShopResolver`・`IMembership`・`IPayments`・`IMailSender` を替えます。

- 取り込みは「PR 19」(`import-shop`)

## 10. PR の分け方

どの PR もそれだけでマージでき、`single` は今のとおり動きます。PR 2〜4 は第 1 段です。テストは各 PR の設計レビューで決めます。

5. 控えをトークンのハッシュで持つ (上の「PR 5」)
6. control の DB の土台と、買う人のメールのログイン (上の「PR 6」)
7. 買う人の OIDC (上の「PR 7」)
8. `saas` の土台: 店の表・Host から店・301・店ごとのファイル・`ForBackground`。**店をまたいで見えないこと**
9. `saas` のクッキーと CSRF (`__Host-`・`Origin`・枠の禁止・GET の口・鍵の置き場)
10. 店の管理者: `auth.` と引換券・Google・`member`・`IMembership` (上の「PR 10a」)。Microsoft (`AadIssuerValidator`・`<tid>:<oid>`) は 10b
11. 買う人を `auth.` に載せる: メール・Turnstile・30 日の控え・初めての店の確認 (上の「PR 11a」)。Google・Microsoft とアドレスでつなぐ表は 11b (上の「PR 11b」)、Apple は後
12. 招待・メンバーの画面・管理者の控えを 12 時間に・操作の記録 (上の「PR 12a」)。プラットフォームの管理者・店の登録 (招待だけ) は 12b
13. Stripe Connect の決済: 呼び出しの 2 つの型・direct charges と `feeAmount`・4 つの照らし合わせ・`livemode`
14. 連結アカウントを作る・替える (v2 と Account Links)。決済できるかは写さず、そのときに Stripe から読む (上の「PR 14」)
15. 全額の返金で手数料を返す (上の「PR 15」)。適格請求書は 15b (Stripe の Invoicing と、決まった 1 つの税率 (10%・税込み)。持ち主の決定)
16. メール: SES の SMTP・差出人と表示名・送信のサブドメイン・届かなかったアドレスは SES に (上の「PR 16」)
17. 店を止める・報告と問い合わせ (上の「PR 17a」)。特商法の表記と最終確認は 17b、上限は 17c (上の「PR 17b」「PR 17c」)
18. 独自ドメイン (Cloudflare for SaaS。上の「PR 18」)
19. `import-shop` と手順 (上の「PR 19」)
20. 全部の店の注文の一覧 (`account.`)・月額 (Stripe Billing)・R2 (要るものから)
21. 一般の OIDC (店が自分の IdP を登録する)

登録を誰にでも開けるのは 17 のあとで、それまで登録は招待だけです (PR 12b)。
e2e は 8 から店を 2 つと偽の IdP を 2 つ立て、`*.localhost` で開きます。.NET の HttpClient は `127.0.0.1` につなぎ `Host` ヘッダを付けます。

## 決めたこと

持ち主が 2026-12-05 に決めました (戻しにくい順)。4 は未定です。
**ドメインはコードに書かず、`SAAS_BASE_DOMAIN` と `MAIL_FROM_DOMAIN` の設定から読みます** (`saas` で、それを使う PR からは、無ければ起動しない。`MAIL_FROM_DOMAIN` は PR 16 から)。

| #   | 決めたこと                      | 決定                                                                                | 理由                             |
| --- | ------------------------------- | ----------------------------------------------------------------------------------- | -------------------------------- |
| 1   | 店の持ち方 (1)                  | 店ごとの SQLite + 共通の SQLite                                                     | 書き忘れで漏れない               |
| 2   | お金の流れと連結アカウント (5)  | direct charges、フルのダッシュボードで手数料と損失は店                              | お金を預からず損失も負わない     |
| 3   | 店の URL (2)                    | サブドメイン + 後で独自ドメイン、ログインは `auth.`                                 | 店の境目が origin の境目         |
| 4   | SaaS のドメイン名と送信ドメイン | **未定**。設定の値。`SAAS_BASE_DOMAIN` は専用の登録ドメイン                         | 後で替えると全部のリンクが変わる |
| 5   | 買う人のログイン (4)            | リンクとコードを 1 通に、リンクは同じブラウザだけ。アドレスでつなぐのは表のときだけ | 検査とフィッシングに強い         |
| 6   | 適格請求書と手数料の税 (5)      | 登録し、Stripe の Invoicing と決まった税率 (10%・税込み) で出す (「PR 15b」)        | 店が税額控除を受けられる         |
| 7   | 管理者の IdP (3)                | Google と Microsoft、Apple と一般の OIDC は後                                       | 多くを覆い依存が小さい           |
| 8   | 買う人に見せる範囲 (4)          | 最初は店ごと、全部の店は後                                                          | 作りが小さい                     |
| 9   | 月額を最初から持つか (7)        | 最初は手数料だけ                                                                    | 請求の画面を後に回せる           |
| 10  | 返金のときに手数料を返すか (5)  | 全額の返金なら返す                                                                  | 店に不公平に見えない             |
| 11  | メールの送信サービス (6)        | Amazon SES                                                                          | 東京の地域があり安い             |
| 12  | ファイルの置き場 (8)            | 店ごとのフォルダ、R2 は `IFileStore` の後ろで後から                                 | 依存を増やさず始められる         |
