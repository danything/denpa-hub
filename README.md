# denpa-hub

各家庭の [denpa](https://github.com/danything/denpa) から使う、Doa が動かす共通のサーバです。
いまの機能は、ニコニコ OAuth の中継と番組ランキングと実況のコメントの中継、それに運営者のための管理画面です。

denpa は家ごとに置く録画サーバなので、家ごとにアドレスが違い、サービスから受け取った秘密 (OAuth のクライアントのシークレットなど) も配れません。
そうした「1 か所で持つ必要があるもの」をここに集めます。利用者に見せる画面は持たず、エラーのときだけ短い文を返します。

| 機能                       | 説明                                                                                                  | 文書                                 |
| -------------------------- | ----------------------------------------------------------------------------------------------------- | ------------------------------------ |
| ニコニコ OAuth の中継      | denpa の利用者が自分のニコニコのアカウントでニコニコ実況に書き込めるよう、認可・トークンの更新・実況の視聴の接続先を中継する | [docs/niconico.md](docs/niconico.md) |
| 番組ランキング             | 参加した denpa の予約とライブの視聴を放送ごとに家の数で数え、人気の番組の順位を返す。録画・ライブ・タイムシフトの家の数を、外部に示す集計として残す。地上波の同時ネットは地域をまたいで 1 つの番組にまとめる。運営の方針はファイルで渡す | [docs/ranking.md](docs/ranking.md)   |
| 実況のコメントの中継     | NX-Jikkyo に書かれたコメントを局ごとに 1 本で受けて各家庭の denpa に配り、過去ログをまとめて取得して持つ。hub の独自コメントを受けて保存・配り、NX-Jikkyo にも書く。運営の方針はファイルで渡す | [docs/jikkyo.md](docs/jikkyo.md)・[docs/rules.md](docs/rules.md) (投稿の決まり) |
| 管理画面                   | 独自コメントを消す、書き込みを止める、ランキングから番組を外す、使われ方の数を見る。OIDC でログインした運営者だけが使う | [docs/admin.md](docs/admin.md)       |

機能は `src/DenpaHub/Features/<名前>/` にまとめ、`Hub.cs` で足します。機能をまたぐもの (ログの出力レベル・応答のヘッダ・エラーの JSON・プロキシ・
レート制限の断り方・`/healthz`) だけが `Hub.cs` にあります。

## 置く人が用意するもの

- ドメインと TLS。例: `https://hub.example.jp`。TLS は手前のリバースプロキシ (Ingress など) で終端し、このサーバは 8080 番で http を受けます。
  HSTS もプロキシで付けます。
- 置き場。コンテナ 1 つ。イメージは `ghcr.io/danything/denpa-hub:<タグ>`。ニコニコの中継は状態を持たないので、何台並べても同じ設定で動きます。
  番組ランキングと実況のコメントの中継を入れるときは、書けるボリュームを付けて 1 台だけで動かします ([docs/ranking.md](docs/ranking.md#データの持ち方)・[docs/jikkyo.md](docs/jikkyo.md#データの持ち方))。
- 管理画面を入れるときは、OIDC の IdP (Entra ID など) とクライアントの登録 ([docs/admin.md](docs/admin.md#設定))。
- シークレットの渡し方。環境変数か、`<名前>_FILE` でファイルの場所を渡します (Kubernetes の Secret をファイルで載せるなど)。
  シークレットの値はリポジトリ・ログ・Issue のどこにも書きません。
- 機能ごとに要るもの (ニコニコはリダイレクト URI の登録など) は、各機能の文書の「置く人が用意するもの」にあります。

## 設定

機能をまたぐ設定です。機能ごとの設定は各機能の文書にあります。どれも `<名前>_FILE` でファイルから読めます。

| 環境変数          | 要るか | 説明                                                                                                               |
| ----------------- | ------ | ------------------------------------------------------------------------------------------------------------------ |
| `PUBLIC_ORIGIN`   | 要る   | 外から見えるこのサーバの origin。`https://hub.example.jp` のようにパスを付けない。リダイレクト URI はここから決まる |
| `TRUSTED_PROXIES` | 任意   | `X-Forwarded-For` を信じる手前のプロキシ (CIDR のカンマ区切り)。手前が何段もあるときは全段の範囲を書く (Cloudflare を通すなら Cloudflare の範囲も)。右から順に範囲内のアドレスを外し、最初の範囲外を利用者のアドレスとする。空なら接続元のアドレスをそのまま使う (レート制限の単位) |

設定に誤りがあると、名前だけを書いて (値は書かずに) 終了コード 1 で止まります。

## 動かし方

```sh
docker run --rm -p 8080:8080 \
  -e PUBLIC_ORIGIN=https://hub.example.jp \
  -e NICONICO_CLIENT_SECRET_FILE=/run/secrets/niconico-client-secret \
  ... \
  ghcr.io/danything/denpa-hub:v0.7.0
```

イメージは Native AOT の実行ファイルと管理画面の静的ファイルを chiseled (`mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled`、組む段の `sdk:11.0-resolute-aot` と同じ Ubuntu) に置いたもので、シェルもパッケージ管理も無く、root でも動きません (uid 65532)。
`GET /healthz` が `ok` を返します (生存確認用)。

### Doa のクラスタ (`https://dh.doany.io`)

`deploy/` が Doa のクラスタに置くマニフェストです。danything/gitops の bootstrap の ApplicationSet が `deploy/argocd.yaml` を見つけて、
main の `deploy/*.yaml` をそのまま同期します (Helm は使わない)。

| ファイル              | 中身                                                                                              |
| --------------------- | ------------------------------------------------------------------------------------------------- |
| `argocd.yaml`         | ApplicationSet が読む、この置き場の設定 (namespace `denpa-hub`)                                   |
| `namespace.yaml`      | PSA を restricted にするラベル                                                                    |
| `deployment.yaml`     | Deployment・Service・ランキングと実況と管理画面のデータの PVC。`PUBLIC_ORIGIN`・`TRUSTED_PROXIES`・`RANKING_DATA`・`RANKING_POLICY`・`JIKKYO_DATA`・`JIKKYO_POLICY`・`ADMIN_DATA`・`OIDC_ISSUER`・`OIDC_CLIENT_ID` とイメージ (タグと digest) はここ |
| `secrets.sops.yaml`   | SopsSecret。SOPS で暗号化した値から、sops-secrets-operator が Secret `denpa-hub` を作る |
| `live.sops.yaml`      | SopsSecret。実況の番組と視聴の接続先を引く設定の Secret `denpa-hub-live`                    |
| `jikkyo.sops.yaml`    | SopsSecret。実況のコメントの中継の鍵 `JIKKYO_KEY` の Secret `denpa-hub-jikkyo`               |
| `admin.sops.yaml`     | SopsSecret。管理画面のログインのシークレット `OIDC_CLIENT_SECRET` の Secret `denpa-hub-admin` |
| `jikkyo-policy.yaml`  | 実況のコメントの中継の運営の方針 (`JIKKYO_POLICY` の JSON) の ConfigMap                       |
| `ranking-policy.yaml` | 番組ランキングで運営者が決めること (`RANKING_POLICY` の JSON) を入れた ConfigMap              |
| `httproute.yaml`      | Gateway `kube-system/doany` の `https` のリスナーに `dh.doany.io` を載せる (Cloudflare を通す)。`/jikkyo/` だけは応答の時間の上限を外す |
| `network-policy.yaml` | 届く相手を Gateway とノードに絞る CiliumNetworkPolicy                                             |

`secrets.sops.yaml` には、[docs/niconico.md](docs/niconico.md#設定) の `NICONICO_*` を同じ名前で入れます
(シークレットに加えて、平文で書かないニコニコ固有のエンドポイント・スコープ)。実況の番組と視聴の接続先を引く URL・応答の形は `live.sops.yaml` に、
秘密ではない局の対応表 (`NICONICO_LIVE_CHANNELS`) は `deployment.yaml` にあります。値は暗号化してあり、直すときは danything/gitops の
`tools/t sops edit deploy/<ファイル>` で開きます (鍵は `.sops.yaml`)。
番組ランキングの印の鍵 `RANKING_MARK_KEY` ([docs/ranking.md](docs/ranking.md#データの持ち方)) も `secrets.sops.yaml` にあります。
`deployment.yaml` は `RANKING_DATA` を渡すので、鍵を消すとランキングの入ったイメージは起動しません。
ランキングの運営の方針 (一覧の下限) は `ranking-policy.yaml` の ConfigMap です。v0.7.0 より後のイメージは、`RANKING_POLICY` のファイルが無いと起動しません。
ghcr.io のパッケージは公開なので、引くための資格情報は要りません。

`/config` には、`jikkyo-policy.yaml` と `ranking-policy.yaml` の 2 つの ConfigMap を projected のボリュームでまとめてディレクトリで載せます (`subPath` だと書き換えが届かない)。
書き換えて main に入れると、kubelet がファイルを載せ替えたあと (1 分ほど)、hub が 30 秒以内に読み直します (Pod は入れ替えない)。

削除の依頼に応じる、書き込みを止める、使われ方の数を読む、は管理画面でします ([docs/admin.md](docs/admin.md))。

実況のコメントの中継 ([docs/jikkyo.md](docs/jikkyo.md)) は v0.7.0 から入っています。

- 鍵 `JIKKYO_KEY` は `jikkyo.sops.yaml` にあります。`deployment.yaml` は `JIKKYO_DATA` (ランキングと同じ PVC の `/data/jikkyo.db`) を渡すので、鍵を消すと起動しません
- 運営の方針は `jikkyo-policy.yaml` の ConfigMap です (載せ方と読み直しは上のとおり)
- メモリの上限は 384Mi、`DOTNET_GCHeapHardLimit` はその 8 割です (過去ログのキャッシュと局ごとの控えのぶん)
- `httproute.yaml` は `/jikkyo/` だけ Gateway の既定の 15 秒の上限を外します。SSE (`/jikkyo/channels/*/live`) は 15 秒ごとに ping を送るので、Cloudflare の 100 秒の無通信の切断にも掛かりません
- denpa より先に出します。hub が `/jikkyo/*` を持たない間、新しい denpa はコメントを流せません

#### 新しいバージョンを出すとき

1. `v*` のタグを push する。CI の `image` のジョブがイメージを ghcr.io に push する
2. そのジョブの「Build (and push on tags)」が出力した digest (`docker buildx imagetools inspect ghcr.io/danything/denpa-hub:<タグ>` でも分かる) を、
   タグと一緒に `deployment.yaml` の `image` に書き、PR にして main に入れる。ArgoCD が main を同期する
3. 入れ替えは `Recreate` なので、古い Pod が止まってから新しい Pod が同じ PVC を開く。その間は応答しない
4. ランキングの表の形を変えたバージョン (`RankingStore` の `SchemaVersion`) は、起動したときに中身を捨てて作り直す。denpa がトークンを取り直して送り直せば戻るので、移す手順は要らない。外部に示す集計 (`tallies`) も捨てるので、出す前に `denpa-hub tallies` で読み出しておく ([docs/ranking.md](docs/ranking.md#読み出し方))

## 開発

.NET 11 の SDK で組みます。手元に SDK を入れない場合は、コンテナで動かします。

```sh
docker run --rm -v "$PWD:/src" -w /src mcr.microsoft.com/dotnet/sdk:11.0 \
  sh -c "dotnet build denpa-hub.slnx -warnaserror && dotnet test --project tests/DenpaHub.Tests"
docker build -t denpa-hub:local .
```

テストは偽のニコニコ (OAuth 2.0 の認可サーバと、パスも応答の形も偽物の実況の API) を同じプロセスに立て、連携の全体 (認可 → 同意 → コールバック → トークンの交換 → 暗号化して返す) と、
更新・実況の接続先の中継・戻り先の検査・ログに秘密が出ないことを確かめます。
ランキングは一時の場所に SQLite のファイルを作り、トークンの発行から票・順位・取り消し・消す処理・集計の表に移す処理と読み出し・方針の読み直し・使われ方の数までを確かめます。
実況は偽の NX-Jikkyo (視聴とコメントの WebSocket。投稿者の ID は本物と同じく Cookie の SHA-1) と偽の過去ログ API を同じプロセスに立て、購読・書き込みと中継・二重にしないこと・過去ログのキャッシュ・方針の読み直しを確かめます。
管理画面は偽の IdP (loopback) にログインし、ロールと署名の確認・ほかのサイトからの操作を断ること・消す・止める・外すまでを確かめます。

CI (`.github/workflows/ci.yml`) は PR と main で build・テスト・イメージの組み立てを回し、`v*` のタグを push したときだけイメージを ghcr.io に push します。
PR には Claude が自動でレビューを付けます (`.github/workflows/claude-code-review.yml`。draft・bot・fork の PR と、main を取り込んだだけの push は見ない)。

## ライセンス

[AGPL-3.0-or-later](LICENSE) (denpa と同じ)。
