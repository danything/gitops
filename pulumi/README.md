# pulumi

Cloudflare・Entra ID・NetBird の設定を [Pulumi](https://www.pulumi.com/) で持つ。主なもの:

- **R2 の `doany-restic`**(restic の置き場)── [index.ts](index.ts)
- **Entra のアプリ登録(共用の 1 つ)のリダイレクト URI** ── [entra.ts](entra.ts)。
  **アプリを足す・消すときは、そのアプリのマニフェストと同じ PR で entra.ts も直す**
- **家の入口の中継 VM(Azure)** ── [azure.ts](azure.ts)。`relay: true` のときだけ作る(下の「中継 VM」)

| いつ | 何が起きるか | 鍵 |
| --- | --- | --- |
| PR | `pulumi preview`。**差分が PR にコメントされる** | 読み取り(R2 の設定) |
| main に入った | `pulumi up`。**マージした時点で当たる** | 書き込み(Environment `pulumi-apply`、main だけ) |
| 毎週月曜(と手動実行) | `preview --refresh --expect-no-changes`。Cloudflare 側を直接いじっていたら落ちる。あわせて [report.ts](report.ts) | 読み取り |

ワークフローは [../.github/workflows/pulumi.yml](../.github/workflows/pulumi.yml)。

## 何を持っているか

**壊れると restic のリポジトリが黙って壊れる、または外に漏れる設定だけ。**

| | あるべき姿 | ずれるとどうなるか |
| --- | --- | --- |
| バケット | APAC / Standard。**`protect` 付き** | `protect` を外すと、コードの間違い 1 つでバックアップが丸ごと消える |
| lifecycle | マルチパートの残骸を 7 日で消す既定ルール 1 本だけ。**消す・移すルールは置かない** | 消すルールがあると restic の pack が消え、`restic check` まで誰も気づかない |
| ロック | 無し | `prune` が消せず、restic の prune(VolSync・etcd のスナップショット)が落ちる |
| r2.dev | 無効 | 置き場の一覧が外から見える(中身は暗号化されている) |

Pulumi で表せないものは [report.ts](report.ts) が毎週見る。

- **カスタムドメインが付いていないこと。** `R2CustomDomain` は「付いているもの」しか持てない
- **容量**(アカウント全体)。ズレではないので落とさず、ジョブの Summary に記録するだけ

## 鍵と state

**書き込みの鍵は、R2 の設定を書き換えられる(= バックアップのバケットを消せる)。** 守りは 2 つ。

- **Environment `pulumi-apply` に置き、main からしか使えない。** PR のジョブには読み取りの鍵しか渡らない
- **`doany-restic` に `protect` が付いている。** Pulumi はこのリソースを消すのを拒否する

**承知していること:** preview の鍵も state バケットには書ける(state のロックに要る)。同じリポジトリから
PR を出せる人は、ワークフローを書き換えて state をいじれる。ただし R2 の設定(バックアップのバケット)は
読めるだけで変えられない。書けるのは本人だけ、という前提で受け入れている。

state は R2 の別バケット **`doany-pulumi`**(APAC)にあり、パスフレーズで暗号化している。
**state に入れている秘密**は、通知の webhook の URL(notifications.ts)と、ゲストのメールアドレス・UPN(entra-guests.ts。config に入れたら)。どれもパスフレーズで暗号化される。
中継 VM の WireGuard の秘密鍵は VM が最初の起動で作るので、state には無い(下の「鍵」)。
アカウント ID は環境変数で渡す。パスフレーズの写しは SOPS の `pulumi/passphrase.sops.yaml` にもある(下の「パスフレーズを替える」)。それも失くしたら `pulumi stack init` からやり直す(webhook の URL とゲストの config を入れ直す)。`doany-restic` は `import` で取り込み直される。
`doany-pulumi` と CI の鍵は、ここ(stack prod)ではなく手元で当てる別の Pulumi が持つ(下の「土台」。state の置き場を自分の state で持つと鶏卵になる)。
失くしたときは「土台」を流し直して作り直してから、`pulumi stack init prod` からやり直す(上の「それも失くしたら」と同じ)。

| どこ | 何 |
| --- | --- |
| Actions secrets | `PULUMI_BACKEND_URL` / `PULUMI_CONFIG_PASSPHRASE` / `CLOUDFLARE_ACCOUNT_ID` / `CLOUDFLARE_NOTIFY_WEBHOOK_URL`(notifications.ts の送り先)/ `MATRIX_SERVER_WEBHOOK_URL`(pulumi.yml の `expiry` の送り先)/ `CLOUDFLARE_ZONE_ID`(dns.ts)/ `PREVIEW_CLOUDFLARE_API_TOKEN` / `PREVIEW_AWS_ACCESS_KEY_ID` / `PREVIEW_AWS_SECRET_ACCESS_KEY`(最後の 3 つは「土台」が入れる) |
| Environment `pulumi-apply` | `CLOUDFLARE_API_TOKEN` / `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY`(「土台」が入れる) |
| 手元 | パスフレーズの写し `~/.config/doany/pulumi-passphrase`(tools のコンテナでは `.home/.config/doany/pulumi-passphrase`) |
| git | 同じパスフレーズを SOPS で [passphrase.sops.yaml](passphrase.sops.yaml)(キー `passphrase`。管理者の age 鍵だけで開ける) |

### パスフレーズを替える

[../.github/workflows/pulumi-rotate-passphrase.yml](../.github/workflows/pulumi-rotate-passphrase.yml)(手で流すだけ)。
古いパスフレーズは Actions secrets の `PULUMI_CONFIG_PASSPHRASE` にあればよく、手元に要らない。
中で打つのは `pulumi stack change-secrets-provider passphrase`。**古いものは環境変数 `PULUMI_CONFIG_PASSPHRASE`、新しいものは標準入力の 1 行**
(CI では対話にならないので 1 行だけ読み、前後の空白を落とす)。`Pulumi.prod.yaml` の `encryptionsalt` と、state の secret(と secure の config)が新しい鍵になる。

1. 新しいパスフレーズを作って写しに置く(表示しない):
   ```shell
   tools/t sh -c 'umask 077; mkdir -p ~/.config/doany; head -c 36 /dev/urandom | base64 | tr -d "\n" > ~/.config/doany/pulumi-passphrase'
   ```
2. SOPS にも入れてコミットする(平文は `/dev/shm` に置いて消す):
   ```shell
   tools/t sh -c 'printf "passphrase: \"%s\"\n" "$(cat ~/.config/doany/pulumi-passphrase)" > /dev/shm/p.yaml &&
     sops -e --filename-override pulumi/passphrase.sops.yaml /dev/shm/p.yaml > pulumi/passphrase.sops.yaml; rm -f /dev/shm/p.yaml'
   ```
3. 持ち主が新しいものを secret に入れる(リポジトリの根で、Git Bash から):
   `gh secret set NEW_PULUMI_CONFIG_PASSPHRASE --env pulumi-apply -R danything/gitops < .home/.config/doany/pulumi-passphrase`
4. workflow を流す: `gh workflow run pulumi-rotate-passphrase.yml -R danything/gitops --ref main`。
   先に古いもので `preview --expect-no-changes` が通ることを見て、替えたあと新しいもので同じ preview が通ることを見る。
   通ったら `encryptionsalt` を変えたブランチ `pulumi-rotate-passphrase-<run id>` を push して PR を作る
   (GITHUB_TOKEN で PR を作れない設定なら、Summary に出るリンクから手で開く)。
   **ここから 6 までは pulumi.yml が落ちる**(state は新しい鍵、main の `encryptionsalt` と `PULUMI_CONFIG_PASSPHRASE` は古いまま)ので続けてする。月曜 4:00 UTC の定期実行に重ねない
5. **マージする前に** `PULUMI_CONFIG_PASSPHRASE` を同じ値に替える: `gh secret set PULUMI_CONFIG_PASSPHRASE -R danything/gitops < .home/.config/doany/pulumi-passphrase`。
   (先にマージすると、そのとき走る up が古いパスフレーズで落ちる。落ちたら替えてから re-run すればよい)
6. PR をマージする(up が走り、差分なしで終わる)
7. NEW を消す: `gh secret delete NEW_PULUMI_CONFIG_PASSPHRASE --env pulumi-apply -R danything/gitops`

**落ちたら:** 替えたあと(確かめ・push)で落ちると、workflow は退避した state(`pulumi stack export`。runner の中だけで、artifact には上げない)を
古いパスフレーズで `pulumi stack import` し直し、古い `Pulumi.prod.yaml` で `preview --expect-no-changes` が通るのを見てから落ちる。
途中で手で止めた(cancel)ときも同じく戻す(ただし止めたあとの猶予は短いので、替えている間は止めない)。
直して流し直せばよい。それでも戻せなかったら(Summary に「戻せなかった」)、state の `secrets_providers.state.salt` が今の鍵の
`encryptionsalt` そのものなので、`pulumi stack export` でそれを読み、`Pulumi.prod.yaml` の `encryptionsalt` に書けば、それに合うパスフレーズで開ける。

**写しを失くしたら** SOPS から戻す(管理者の age 鍵が要る。無ければ [../recovery/README.md](../recovery/README.md) の 1 で `sops-age.key.age` から戻す):

```shell
tools/t sh -c 'umask 077; mkdir -p ~/.config/doany; sops -d --extract "[\"passphrase\"]" pulumi/passphrase.sops.yaml | tr -d "\n" > ~/.config/doany/pulumi-passphrase'
```

- **SOPS の写しは 2 でコミットした時点から 6 までは、まだ当たっていない新しいもの。** その間に写しを戻すと、今の鍵(古いもの)とは合わない
- 4〜6 の間は Renovate などの PR の preview も落ちる。終わってから re-run すればよい
- **R2 の `doany-pulumi` の履歴と退避(`.pulumi/history/`・`.pulumi/backups/`)は古い鍵のまま残る。** 漏れたから替えるときは、そこも古いパスフレーズで開けることを忘れない。
  2026-12-11 の入れ替えのあとは、一度きりの workflow(#1165)で古い鍵のもの 435 個を消した。Environment `pulumi-apply` の鍵と aws CLI(`--endpoint-url` に R2)で
  stack prod の `history/`・`backups/`・`prod.json.bak` を読み、salt が今の `encryptionsalt` と違うものと、入れ替えより前の `*.history.json` を
  dry_run で一覧を見てから消した(`prod.json` は対象外)。次に替えるときも同じ形で、消したあと新しいパスフレーズで `pulumi preview` が通るのを見る

`AWS_*` は state の置き場(R2 の S3 API)のため。**値は同じ API トークンから作る**(R2 の仕様で、
トークンの ID がアクセスキー、値の sha256 がシークレットになる)。トークン 2 つ(preview と apply)の権限は [bootstrap/index.ts](bootstrap/index.ts)。

## 土台

[bootstrap/](bootstrap/index.ts)(project `doany-bootstrap`)。**CI の鍵では作れない・直せないものを、持ち主が手元で自分のログインで当てる。**
CI は流さない(pulumi.yml が当てるのは `pulumi/` の stack prod だけ。依存は `pulumi/` と同じで、型の確認は CI が見る)。
この形にした理由と採らなかったものは [../docs/decisions.md](../docs/decisions.md)「Pulumi の土台を別の stack にする」。

- R2 の `doany-pulumi`(APAC。`protect`)
- Cloudflare のアカウントの API トークン 2 つと、それを入れる GitHub の secret(上の表の `PREVIEW_CLOUDFLARE_API_TOKEN`・`PREVIEW_AWS_*` と Environment `pulumi-apply` の 3 つ)
- UptimeFlare(../uptimeflare/)のデプロイのトークン・ステータスページのパスワード(乱数)と、それを入れる Environment `uptimeflare`(main だけ)の secret 2 つ
- Azure のサブスクリプション doa(Alias)・ロール `gitops pulumi relay`・CI への割り当て 2 つ(下の「サブスクリプションと CI の権限」)

**手で残るもの:** 上の表のほかの secret(パスフレーズ・バックエンドの URL・アカウントと zone の ID・webhook)、`*NB_PAT`、Entra のアプリ登録、
Azure のリソースプロバイダーの登録(azure-native に無い。`az provider register --namespace Microsoft.Compute --subscription doa --wait` と `Microsoft.Network`)。

ログインは tools のコンテナ(`tools/t.ps1` のシェル)で。

- Cloudflare: `cf auth login`(デバイス認可。OAuth の scope に `account_api_tokens:create`・`workers-r2.*`・`dns.write`・`zone-settings.write`・`notifications.write`・`argotunnel.write`・`email-sending.write`・`email-routing-address.write` がある)。
  cf にトークンを出すコマンドは無いので、保存先 `~/.config/cloudflare/config/default.json` の `oauth_token` を渡す(下)。短時間で切れるので、流す前に `cf whoami` で更新させる
- GitHub: コンテナに gh が無いので、手元の Git Bash で `gh auth token > .home/.config/doany/gh-token`。終わったら消す
- Azure: `az login --use-device-code`(azure-native は az のログインを使う)。終わったら `az logout`

```shell
cd pulumi/bootstrap
cf whoami >/dev/null   # cf のトークンが切れていたら更新させる
export CLOUDFLARE_ACCOUNT_ID=… CLOUDFLARE_API_TOKEN="$(node -p 'require(process.env.HOME + "/.config/cloudflare/config/default.json").oauth_token')" GITHUB_TOKEN="$(cat ~/.config/doany/gh-token)"
export PULUMI_CONFIG_PASSPHRASE_FILE=~/.config/doany/pulumi-passphrase   # main と同じパスフレーズ
LOCAL="file://$HOME/.pulumi-bootstrap"   # .home の中(git の外)
R2="s3://doany-pulumi?endpoint=https://$CLOUDFLARE_ACCOUNT_ID.r2.cloudflarestorage.com&region=auto"
key() { PULUMI_BACKEND_URL="$LOCAL" pulumi stack output "$1" --show-secrets --stack bootstrap; }

# 最初の 1 回: 手元の state で作り、R2 へ移す(stack 名は main の prod と分ける)
pulumi login "$LOCAL"
pulumi stack init bootstrap
pulumi up
export AWS_ACCESS_KEY_ID="$(key stateAccessKeyId)" AWS_SECRET_ACCESS_KEY="$(key stateSecretAccessKey)"
pulumi login "$R2"
pulumi stack migrate "$LOCAL" bootstrap --secrets-provider passphrase   # 手元の state は残る。書き直された Pulumi.bootstrap.yaml(encryptionsalt)をコミットする

# 2 回目から: R2 の鍵は手元に残った state の出力から読む
export AWS_ACCESS_KEY_ID="$(key stateAccessKeyId)" AWS_SECRET_ACCESS_KEY="$(key stateSecretAccessKey)"
pulumi login "$R2" && pulumi up --stack bootstrap

rm ~/.config/doany/gh-token   # 終わったら
```

- **最初の `up` は Cloudflare のトークンの入れ替えになる。** 今のトークンは値を読めず import できないので、新しく 2 つ作って secret を差し替える。
  終わったら古い 2 つをダッシュボードで消す(名前が同じなので作った日で見分ける)。バケット・Azure のものは `import` で取り込むだけ
- R2 には apply のトークンの鍵で入る。権限を変えるだけならトークンの値は変わらない。**トークンを作り直す(replace)ときは `$LOCAL` で流す**
  (途中で古い鍵が消え、R2 に state を書けなくなる)。そのあと上の migrate をし直す
- **`doany-pulumi` を失くしたら:** `$LOCAL` で `pulumi config set adopt false`(import をやめる)にして `pulumi up --refresh` で作り直し、migrate し直す。
  **手元の state も R2 の state も無ければ** `stack init` から流し直す(最初と同じ。トークンはまた入れ替えになる)
- main のパスフレーズを替えたら(下)、ここでも `pulumi stack change-secrets-provider passphrase` で替える

## DNS とゾーンの設定

[dns.ts](dns.ts)。doany.io の DNS のうち **ExternalDNS が作らないもの**(apex・ワイルドカード・メール・CAA・ドメインの確認)と、
ゾーンの設定(SSL・常に HTTPS・最低の TLS の版・HSTS)・ルール(Transform Rules・Cache Rules)。

- **ルールはここだけに書く。** Ruleset は phase ごとに 1 つを丸ごと持つので、画面で足したルールは次の `up` で消える。
  sonae の公開用のヘッダーの値は config の秘密 `sonaeFrontSecret`(無ければそのルールを作らない)
- アプリごとの名前は ExternalDNS(アプリの HTTPRoute から)。家の IP(`home.doany.io` の A / AAAA)は cloudflare-ddns(家の IP が変わる)。
  **どちらもここには書かない**(二重に持つと取り合いになる)
- Cloudflare Tunnel(Cloudflare を通す名前の入口)は [tunnel.ts](tunnel.ts)。トンネルの秘密もトークンも state に入れない(Cloudflare に作らせ、読まない)
- **Cloudflare から送るメール**(Email Service)の送り元 `cf.doany.io` と、確認済みの宛先 info@。DNS の記録は Cloudflare が足して持つ(`cf-bounce.cf.doany.io` など。doany.io の MX・SPF には触らない)
- **ワイルドカードは `_` で始まる名前も拾う。** DKIM(`selector1._domainkey`)などを足すときは、明示のレコードで上書きする

## Cloudflare の通知

[notifications.ts](notifications.ts)。証明書・DDoS・オリジン不達・不正利用の報告・Security Insights を、Matrix の
部屋 `server`(スペース「通知」。hookshot の受け口 `cloudflare`)に流す。送り先の URL は hookshot の ID を含むので Actions secrets の
`CLOUDFLARE_NOTIFY_WEBHOOK_URL`(`deploy/matrix/secrets.sops.yaml` の `hook-cloudflare` から作る)。

## Entra

**鍵を置いていない。** GitHub Actions の OIDC トークンを、Entra のワークロード ID のフェデレーションで受ける。
CI 用のアプリ登録を 2 つに分けてある(R2 の preview / apply と同じ考え方)。

| アプリ登録 | 権限 | 入れる GitHub の実行 | ID の置き場 |
| --- | --- | --- | --- |
| `gitops pulumi preview (Entra read)` | Microsoft Graph の `Application.Read.All`・`User.Read.All`(読むだけ) | PR、main(週次・手動実行) | リポジトリの Variables `PREVIEW_AZURE_CLIENT_ID` |
| `gitops pulumi apply (Entra write)` | `Application.ReadWrite.OwnedBy` + **共用のアプリ登録の所有者**、`User.Invite.All`・`User.ReadUpdate.All`(ゲスト) | Environment `pulumi-apply` だけ | Environment の Variables `AZURE_CLIENT_ID` |

`User.*` の 3 つ(下の「ゲスト」)は **Pulumi の外で付けて、管理者の同意も済ませてある**(entra-ci.ts は信頼の設定しか持たない)。
user を消す権限(`User.ReadWrite.All` など)は付けていない。

**フェデレーションの subject は番号入りの形**(`repo:danything@143234231/gitops@1311609465:pull_request` など)。
このリポジトリは「変わらない subject」(`use_immutable_subject`)を使っていて、組織やリポジトリの名前が変わっても
信頼が崩れない。`repo:danything/gitops:…` で登録すると `AADSTS700213` で入れない。
今の形は `gh api repos/danything/gitops/actions/oidc/customization/sub` の `sub_claim_prefix`。

apply 用は「自分が所有者のアプリ登録」しか書けない。所有者になっているのは、共用のアプリ登録(`b0fa498f-…`)と CI 用の 2 つ。
テナント ID はリポジトリの Variables `AZURE_TENANT_ID`。

持っているのは**リダイレクト URI の一覧**と**アプリロール Admins の定義**(entra.ts)と、**CI 用のアプリ登録 2 つの信頼の設定**(entra-ci.ts。
消せないよう protect)。クライアントシークレット・
ロールの割り当ては Pulumi の外(`docs/entra.md`)。手元で流すときは `az login` のログインがそのまま使われる。

### ゲスト

[entra-guests.ts](entra-guests.ts)。B2B のゲスト(Gmail などの外の人)の **UPN** と、まだ居ない人の**招待**。

- **UPN は `guest.<IdP>.<名前>@doany.io`**(`<名前>` はメールの @ より前、`<IdP>` は省けばメールのドメインの最初の段。gmail.com なら `gmail`)。
  Twenty は UPN をメールアドレスとして使い、許可したドメイン `doany.io` の人を入れる(../deploy/twenty/README.md「誰が入れるか」)ので、
  招いたままの `…#EXT#@….onmicrosoft.com` では入れない。azuread には既存の user の UPN を変えるリソースが無いので、
  Terraform の [microsoft/msgraph](https://github.com/microsoft/terraform-provider-msgraph) の `update_resource` で
  `PATCH /users/{id}` する(NetBird と同じく `Pulumi.yaml` の `packages` で包む。SDK は `pulumi install` が作る)
- **`objectId` が無い人だけ招く**(`azuread.Invitation`。招待のメールの戻り先は `https://myapps.microsoft.com`)。画面で招いた人は `objectId` を書く
- **消さない。** 一覧から外しても user は残る(招待は `retainOnDelete`、`update_resource` は消しても何もしない)。消す権限も無い。消すときは画面で
- **UPN は先に画面で config と同じ形に変えておく。** apply の `User.ReadUpdate.All` では UPN を変えられず 403 になる(2026-12-14。Graph の sensitive な項目)。
  画面で招いて UPN を変え、`objectId` を書いて足す。Twenty に入れるだけなら UPN は変えなくてよい(../deploy/twenty/README.md「誰が入れるか」)

**一覧は stack の secret の config `guests` に持つ**(メールアドレスを公開のリポジトリに書かない)。未設定なら空で、何も作らない。
1 人は `key`(リソースの名前。`g1` など。変えると作り直しになる)・`email`・`objectId`(もう居る人だけ)・`idp`(省ける)。
入れるのは持ち主が手元で(パスフレーズが要る)。

```shell
pulumi config set --secret --path 'guests[0].key' g1
pulumi config set --secret --path 'guests[0].email' someone@gmail.com
pulumi config set --secret --path 'guests[0].objectId' 00000000-0000-0000-0000-000000000000  # もう居る人だけ
pulumi preview   # 居る人は UPN の update_resource だけ、新しい人は Invitation も増える
```

**どの値にも `--secret` を付ける。** `--path` では値ごとに暗号化されるので、付け忘れた値は Pulumi.prod.yaml に平文で残り、公開される。
Pulumi.prod.yaml の差分をコミットして PR を出すと、preview が PR に出て、マージで up される。

## NetBird

[netbird.ts](netbird.ts)。NetBird (https://nb.doany.io) の **DNS (ネームサーバー・ゾーン・レコード)、自宅の LAN への経路
(ネットワーク・ルーター・リソース)、exit ノードのルート、アクセスのポリシー**。
**画面で変えると、次の週次の preview (--refresh) がずれとして落ちる。**

- **持っていないもの:** グループの中身 (ピアはセットアップキーやログインで入る。ID で指すだけ)、ピア、ユーザー、
  セットアップキー、アカウントの設定
- provider は Terraform の [netbirdio/netbird](https://github.com/netbirdio/terraform-provider-netbird) を Pulumi で包んだもの
  (`pulumi package add terraform-provider netbirdio/netbird <版>`)。版は [Pulumi.yaml](Pulumi.yaml) の `packages` に書き、
  SDK (`sdks/`) は **`pulumi install` が作る** (CI も毎回作る)。`bun install` だけでは SDK が無いので、
  clone したら最初に `pulumi install`。版は Renovate が上げる (自動マージしない)
- **Renovate は `bun.lock` を自分では作らない。** `package.json` は SDK を `file:sdks/netbird` で指していて、SDK を作れない
  Renovate の `bun install` は落ちる。renovate.json で pulumi/ の lock の更新を
  止め(`skipArtifactsUpdate: true`)、代わりに Renovate の `postUpgradeTasks` が [renovate-post-upgrade.sh](renovate-post-upgrade.sh)
  を流す。Pulumi の CLI(`.pulumi-version`、公式のチェックサムと照らす)と bun(`.bun-version`)を入れて `pulumi install --no-plugins`
  し、作り直した bun.lock を同じ枝にコミットさせる。手元・CI と同じ `pulumi install` で作るので、CI の lock の確認とずれない。
  実行の許可は [deploy/renovate/operator.yaml](../deploy/renovate/operator.yaml) の `RENOVATE_ALLOWED_COMMANDS`
- `*.doany.io` を家の 10.0.0.4 に向けているのは、exit ノード越しに家の外向きの IPv4 を引くと折り返しで届かないため。
  家の Gateway に無い名前は例外にしている。`nb.doany.io` はアドレスを書かず、2 段の名前 `nb.origin.doany.io` (ゾーンのワイルドカードに当たらず Cloudflare で引かれる。dns.ts で `home.doany.io` への CNAME) に CNAME で向ける。公開用の sonae の `sn.doany.io` も同じ形で `sn.origin.doany.io` に向ける。`autodiscover` は外向きと同じ先を書く

| 鍵 | どこ | NetBird のサービスユーザー |
| --- | --- | --- |
| `PREVIEW_NB_PAT` | Actions secrets | `gitops-pulumi-preview`(Auditor = 読み取りだけ) |
| `NB_PAT` | Environment `pulumi-apply` | `gitops-pulumi-apply`(Admin) |

トークンの期限は 365 日 (2026-10-07 に作った)。切れる前に作り直して差し替える。provider は環境変数 `NB_PAT` を読むので、
**トークンは state に入らない。**

## 中継 VM

[azure.ts](azure.ts)。家の回線が CGNAT(楽天モバイル)の間、直接つなぐ名前(`home.doany.io` への CNAME)を受ける Azure の VM
(Japan East・`Standard_B2pts_v2`・Azure Linux 4 arm64。サブスクリプションは汎用の doa)。公開 IP(Standard・静的の v4 と v6)で受けて、nftables で DNAT と SNAT をし、
家(ノード main)が張りに来る素の WireGuard で渡す。**NetBird は使わない**(nb がこの入口の向こうにいる)。
切り替えの手順・確かめ方・戻し方は [../docs/relay.md](../docs/relay.md)。

| config(`doany-cloudflare:`) | 中身 |
| --- | --- |
| `relaySubscription` | `true` で CI への RBAC(ロールと割り当て)を import して持つ(下の「サブスクリプションと CI の権限」) |
| `azureSubscriptionId` | Azure のサブスクリプション doa の ID(中継以外にも使う)(「土台」が持つ) |
| `relayApplyPrincipalId` / `relayPreviewPrincipalId` | CI のアプリ登録(entra-ci.ts の 2 つ)の service principal のオブジェクト ID |
| `relay` | `true` で VM 一式を作る(`relaySubscription` も要る)。既定 `false`(azure-native も呼ばない。preview が通る) |
| `home` | `home.doany.io` の A / AAAA を持つもの。`ddns`(既定。cloudflare-ddns)か `relay`(VM の公開 IP を dns.ts が書く) |
| `relayHomePublicKey` | 家の側の WireGuard の公開鍵(秘密鍵は下の「鍵」) |
| `relaySshPublicKey` | VM の `doany` の SSH 公開鍵。22 は NSG でも VM の nftables でも外に開けていない(wg の中からだけ) |

- 受けるのは WireGuard(UDP 51820)と、DNAT する TCP 443・853・8443、UDP 443・853・8443-8446 だけ。3129 と 6443 は出さない
- wg のアドレスは `198.18.0.1`(VM)/ `198.18.0.2`(家)と `2001:2::1` / `2001:2::2`。**内側と見なすアドレス(10/8・100.64/10・fc00::/7)の外から取る**
  (SNAT で外の通信が全部このアドレスから来るので、内側にすると外の誰もが家の LAN 扱いになる)
- VM の管理は `az vm run-command invoke`(Run Command)と serial console(起動の診断を有効にしてある)
- **cloud-init(`customData`)を変えると VM は作り直し。** 公開 IP は別のリソースで `protect` 付きなので残る
- 版: `@pulumi/azure-native` は `@pulumi/azure-native/{compute,network,resources,subscription,authorization}` をモジュールごとに読む(ルートから読むと全サービスを読む)

### 鍵

- **VM の WireGuard の秘密鍵は VM が最初の起動で作る**(cloud-init の runcmd で `/etc/wireguard/private.key`)。Pulumi にも customData にも入れない。
  VM を作り直すと鍵が変わるので、家の peer(`bootstrap/talos.sops.yaml` の `WireguardConfig` の `peers[].publicKey`)も直す。公開鍵の読み方:
  `az vm run-command invoke -g doany-relay -n relay --command-id RunShellScript --scripts "wg show wg0 public-key"`
- 家の側の鍵は手元のコンテナで作った(2026-12-10)。秘密鍵は `.home/.config/doany/wg-home.key`(git の外。表示しない)。
  Talos に入れるときに `tools/t.ps1 sops edit bootstrap/talos.sops.yaml` で `WireguardConfig` の `privateKey` に写し、ファイルは消す。公開鍵が `relayHomePublicKey`
- SSH の鍵は `.home/.ssh/relay_ed25519`(git の外)。公開鍵が `relaySshPublicKey`。22 は wg の中からだけ

### サブスクリプションと CI の権限(「土台」が持つ)

Azure のサブスクリプション **doa**(汎用。Alias の名前は `doa-relay`)(`da9443de-6e7b-4e18-861c-404f083451f6`)は、Doa の MCA の請求アカウント(`17a9c70f-…_2019-05-31`)の
billing profile と invoice section「Doa」の下に、持ち主(info@doany.io)が Alias で作った(2026-12-10。従量課金)。
**サブスクリプションと CI の権限は「土台」(bootstrap/。持ち主の az のログイン)が持つ。** ここは `azureSubscriptionId` を受け取るだけ
(CI は Microsoft.Authorization を読むだけなので、書き換えられない)。azure.ts のロールと割り当ては持ち主を土台へ移す途中(`retainOnDelete` を state に残してから次の PR で消す)。

| 誰に | 何を |
| --- | --- |
| 持ち主(info@doany.io) | 請求アカウントの所有者。Alias を作ったのでサブスクリプションの Owner |
| apply 用のアプリ | サブスクリプションの VM まわりだけのロール `gitops pulumi relay`(リソースグループ・VNet・NSG・公開 IP・NIC・VM・ディスクと、読むだけの `Microsoft.Authorization/*/read`) |
| preview 用のアプリ | サブスクリプションの Reader |

CI に請求のロール(Azure subscription creator)は付けない。サブスクリプションを増やせるのは持ち主だけ。

`az login --use-device-code` の確認の画面(「Microsoft Azure CLI にサインインしようとしていますか?」)は「続行」(いいえだと AADSTS700171)。

- **Alias を消してもサブスクリプションは消えない**(解約はポータルから)

## 手元で流す

```shell
cd pulumi && pulumi install    # NetBird の SDK を作って bun install まで (tools/t.ps1 なら tools/t.ps1 sh -c 'cd pulumi && pulumi install')
bun check
export CLOUDFLARE_ACCOUNT_ID=… CLOUDFLARE_API_TOKEN=… AWS_ACCESS_KEY_ID=… AWS_SECRET_ACCESS_KEY=…
export PULUMI_CONFIG_PASSPHRASE_FILE=~/.config/doany/pulumi-passphrase
pulumi login "s3://doany-pulumi?endpoint=https://<アカウント ID>.r2.cloudflarestorage.com&region=auto"
pulumi preview --stack prod --diff
```

**`up` は手元から打たない。** main に入れれば CI が当てる。手元から当てると git と state がずれる。

**TypeScript だがビルドは無い。** Pulumi のランタイムも bun(`Pulumi.yaml` の `runtime: bun`)。
bun は型を見ないので `bun check` で別に見る(CI も流す)。

`report.ts` は `cf` を bun の上で起動する(`cf` の bin は `#!/usr/bin/env node` なので、そのまま起動すると
node を探しに行く)。**`cf` の出力は API の封筒を外した `result` だけ**(beta.12)だが、両方の形を読める。

## 版

| | どこで固定 | 追うもの |
| --- | --- | --- |
| Pulumi の CLI | [.pulumi-version](.pulumi-version) | Renovate(pulumi のまとめで SDK の `@pulumi/pulumi` と同じ PR。CLI を上げると `pulumi install` で bun.lock も変わる) |
| SDK・provider・`cf` | [bun.lock](bun.lock) | Renovate |
| NetBird の provider と包むプラグイン | [Pulumi.yaml](Pulumi.yaml) の `packages` | Renovate (自動マージしない) |
| bun | [.bun-version](.bun-version) | Renovate |
