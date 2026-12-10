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
**state に入れている秘密は中継 VM の WireGuard の秘密鍵だけ**(secret の config。パスフレーズで暗号化される。下の「中継 VM」)。
アカウント ID は環境変数で渡す。パスフレーズを失くしても `pulumi stack init` からやり直せる(中継 VM の鍵は作り直して家の側にも入れ直す)。`doany-restic` は `import` で取り込み直される。
`doany-pulumi` 自体は Pulumi で持っていない(state の置き場を state で持つと鶏卵になる)。

| どこ | 何 |
| --- | --- |
| Actions secrets | `PULUMI_BACKEND_URL` / `PULUMI_CONFIG_PASSPHRASE` / `CLOUDFLARE_ACCOUNT_ID` / `CLOUDFLARE_NOTIFY_WEBHOOK_URL`(notifications.ts の送り先)/ `MATRIX_SERVER_WEBHOOK_URL`(pulumi.yml の `expiry` の送り先)/ `CLOUDFLARE_ZONE_ID`(dns.ts)/ `PREVIEW_CLOUDFLARE_API_TOKEN` / `PREVIEW_AWS_ACCESS_KEY_ID` / `PREVIEW_AWS_SECRET_ACCESS_KEY` |
| Environment `pulumi-apply` | `CLOUDFLARE_API_TOKEN` / `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY` |
| 手元 | パスフレーズの写し `~/.config/doany/pulumi-passphrase` |

`AWS_*` は state の置き場(R2 の S3 API)のため。**値は同じ API トークンから作る**(R2 の仕様で、
トークンの ID がアクセスキー、値の sha256 がシークレットになる)。

| トークン(Cloudflare での名前) | 権限 |
| --- | --- |
| `gitops pulumi preview (R2 read + state)` | Workers R2 Storage Metadata Read(アカウント)+ Bucket Item Write(`doany-pulumi` だけ。state のロックに要る)+ Notifications Read + **Cloudflare Tunnel Read**(アカウント。[tunnel.ts](tunnel.ts)。2026-12 に足す)+ doany.io の Zone / DNS / Zone Settings の Read |
| `gitops pulumi apply (R2 write + state)` | Workers R2 Storage Write(アカウント)+ Bucket Item Write(`doany-pulumi` だけ)+ Notifications Write + **Cloudflare Tunnel Edit**(アカウント。tunnel.ts。2026-12 に足す)+ doany.io の Zone Read / DNS Write / Zone Settings Write |

## DNS とゾーンの設定

[dns.ts](dns.ts)。doany.io の DNS のうち **ExternalDNS が作らないもの**(apex・ワイルドカード・メール・CAA・ドメインの確認)と、
ゾーンの設定(SSL・常に HTTPS・最低の TLS の版・HSTS)。

- アプリごとの名前は ExternalDNS(アプリの HTTPRoute から)。家の IP(`home.doany.io` の A / AAAA)は cloudflare-ddns(家の IP が変わる)。
  **どちらもここには書かない**(二重に持つと取り合いになる)
- Cloudflare Tunnel(apex と `*.doany.io` を受ける別の入口)は [tunnel.ts](tunnel.ts)。トンネルの秘密もトークンも state に入れない(Cloudflare に作らせ、読まない)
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
| `gitops pulumi preview (Entra read)` | Microsoft Graph の `Application.Read.All`(読むだけ) | PR、main(週次・手動実行) | リポジトリの Variables `PREVIEW_AZURE_CLIENT_ID` |
| `gitops pulumi apply (Entra write)` | `Application.ReadWrite.OwnedBy` + **共用のアプリ登録の所有者** | Environment `pulumi-apply` だけ | Environment の Variables `AZURE_CLIENT_ID` |

**フェデレーションの subject は番号入りの形**(`repo:danything@143234231/gitops@1311609465:pull_request` など)。
このリポジトリは「変わらない subject」(`use_immutable_subject`)を使っていて、組織やリポジトリの名前が変わっても
信頼が崩れない。`repo:danything/gitops:…` で登録すると `AADSTS700213` で入れない。
今の形は `gh api repos/danything/gitops/actions/oidc/customization/sub` の `sub_claim_prefix`。

apply 用は「自分が所有者のアプリ登録」しか書けない。所有者になっているのは、共用のアプリ登録(`b0fa498f-…`)と CI 用の 2 つ。
テナント ID はリポジトリの Variables `AZURE_TENANT_ID`。

持っているのは**リダイレクト URI の一覧**と**アプリロール Admins の定義**(entra.ts)と、**CI 用のアプリ登録 2 つの信頼の設定**(entra-ci.ts。
消せないよう protect)。クライアントシークレット・
ロールの割り当ては Pulumi の外(`docs/entra.md`)。手元で流すときは `az login` のログインがそのまま使われる。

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
  実行の許可は [deploy/renovate/renovate.yaml](../deploy/renovate/renovate.yaml) の `RENOVATE_ALLOWED_COMMANDS`
- `*.doany.io` を家の 10.0.0.2 に向けているのは、exit ノード越しに家の外向きの IPv4 を引くと折り返しで届かないため。
  家の Gateway に無い名前は例外にしている。`nb.doany.io` はアドレスを書かず、2 段の名前 `nb.origin.doany.io` (ゾーンのワイルドカードに当たらず Cloudflare で引かれる。dns.ts で `home.doany.io` への CNAME) に CNAME で向ける。`autodiscover` は外向きと同じ先を書く

| 鍵 | どこ | NetBird のサービスユーザー |
| --- | --- | --- |
| `PREVIEW_NB_PAT` | Actions secrets | `gitops-pulumi-preview`(Auditor = 読み取りだけ) |
| `NB_PAT` | Environment `pulumi-apply` | `gitops-pulumi-apply`(Admin) |

トークンの期限は 365 日 (2026-10-07 に作った)。切れる前に作り直して差し替える。provider は環境変数 `NB_PAT` を読むので、
**トークンは state に入らない。**

## 中継 VM

[azure.ts](azure.ts)。家の回線が CGNAT(楽天モバイル)の間、直接つなぐ名前(`home.doany.io` への CNAME)を受ける Azure の VM
(Japan East・`Standard_B2pts_v2`・Debian 13 arm64。サブスクリプションも Alias で作る)。公開 IP(Standard・静的の v4 と v6)で受けて、nftables で DNAT と SNAT をし、
家(ノード main)が張りに来る素の WireGuard で渡す。**NetBird は使わない**(nb がこの入口の向こうにいる)。
切り替えの手順・確かめ方・戻し方は [../docs/relay.md](../docs/relay.md)。

| config(`doany-cloudflare:`) | 中身 |
| --- | --- |
| `relaySubscription` | `true` でサブスクリプション(Alias `doa-relay`)と CI への RBAC を作る。既定 `false`。**最初は bootstrap-azure.sh が手元で当てる**(下の「サブスクリプションと CI の権限」) |
| `relayBillingProfile` / `relayInvoiceSection` | Doa の MCA の billing profile と invoice section(表示名はどちらも「Doa」)の ID。今はプレースホルダー。bootstrap-azure.sh が引いて入れる |
| `relayApplyPrincipalId` / `relayPreviewPrincipalId` | CI のアプリ登録(entra-ci.ts の 2 つ)の service principal のオブジェクト ID。bootstrap-azure.sh が入れる |
| `relay` | `true` で VM 一式を作る(`relaySubscription` も要る)。既定 `false`(azure-native も呼ばない。preview が通る) |
| `home` | `home.doany.io` の A / AAAA を持つもの。`ddns`(既定。cloudflare-ddns)か `relay`(VM の公開 IP を dns.ts が書く) |
| `relayWireguardPrivateKey` | **secret。** VM の WireGuard の秘密鍵 |
| `relayHomePublicKey` | 家の側の WireGuard の公開鍵(秘密鍵は `bootstrap/talos.sops.yaml` の `WireguardConfig`) |
| `relaySshPublicKey` | VM の `doany` の SSH 公開鍵。22 は NSG でも VM の nftables でも外に開けていない(wg の中からだけ) |

- 受けるのは WireGuard(UDP 51820)と、DNAT する TCP 443・853・8443、UDP 443・853・8443-8446 だけ。3129 と 6443 は出さない
- wg のアドレスは `198.18.0.1`(VM)/ `198.18.0.2`(家)と `2001:2::1` / `2001:2::2`。**内側と見なすアドレス(10/8・100.64/10・fc00::/7)の外から取る**
  (SNAT で外の通信が全部このアドレスから来るので、内側にすると外の誰もが家の LAN 扱いになる)
- VM の管理は `az vm run-command invoke`(Run Command)と serial console(起動の診断を有効にしてある)
- **cloud-init(`customData`)を変えると VM は作り直し。** 公開 IP は別のリソースで `protect` 付きなので残る
- 版: `@pulumi/azure-native` は `@pulumi/azure-native/{compute,network,resources,subscription,authorization}` をモジュールごとに読む(ルートから読むと全サービスを読む)

### 鍵と config を入れる(持ち主の作業)

鍵は手元のコンテナ(`tools/t.ps1 bash`)の `/dev/shm` で作り、**表示もコミットもしない**。WireGuard の鍵は X25519 の生の 32 バイトの base64 なので openssl で作れる:

```shell
cd /dev/shm && umask 077
for n in vm home; do
  openssl genpkey -algorithm X25519 -outform DER -out $n.der
  tail -c 32 $n.der | base64 > $n.key                                             # 秘密鍵
  openssl pkey -inform DER -in $n.der -pubout -outform DER | tail -c 32 | base64 > $n.pub   # 公開鍵
done
cd /repo/pulumi   # pulumi login と PULUMI_CONFIG_PASSPHRASE_FILE は上の「手元で流す」
pulumi config set --stack prod --secret relayWireguardPrivateKey < /dev/shm/vm.key
pulumi config set --stack prod relayHomePublicKey "$(cat /dev/shm/home.pub)"
pulumi config set --stack prod relaySshPublicKey "$(cat ~/.ssh/id_ed25519.pub)"   # 無ければ ssh-keygen -t ed25519
cat /dev/shm/vm.pub    # 公開鍵は見てよい。bootstrap/talos.sops.yaml の WireguardConfig の peers[].publicKey に
```

家の側の秘密鍵(`/dev/shm/home.key`)は `tools/t.ps1 sops edit bootstrap/talos.sops.yaml` で `WireguardConfig` の `privateKey` に入れる。
終わったら `rm /dev/shm/vm.* /dev/shm/home.*`(コンテナを抜ければ消える)。

### サブスクリプションと CI の権限(最初の 1 回は持ち主)

サブスクリプションは Doa の MCA の請求アカウント(`17a9c70f-…_2019-05-31`)の、billing profile と invoice section「Doa」の下に
**Alias(`azure-native:subscription:Alias`)で作る**(従量課金。12 か月の無料枠は無料アカウントのもので、ここには無い)。
VM などはその `subscriptionId` を持つ provider で作る。

| 誰に | 何を | どこで付けるか |
| --- | --- | --- |
| 持ち主(info@doany.io) | 請求アカウントの所有者(今あるもの)。Alias を作った人は新しいサブスクリプションの Owner になる(**要検証**) | — |
| apply 用のアプリ | invoice section の **Azure subscription creator**(Alias を作り直すときに要る。CI が Doa の請求でサブスクリプションを増やせるようになる) | **Pulumi では付けられない。** MCA の invoice section の請求のロールは `POST …/invoiceSections/{id}/createBillingRoleAssignment` だけで、azure-native の billing の role assignment のリソース(`BillingRoleAssignmentByBillingAccount` など)は EA 用。bootstrap-azure.sh が `az rest` で付ける(ポータルなら「コストの管理と請求」→ invoice section →「アクセス制御 (IAM)」。アプリを選べるかは**要検証**) |
| apply 用のアプリ | サブスクリプションの VM まわりだけのロール `gitops pulumi relay`(リソースグループ・VNet・NSG・公開 IP・NIC・VM・ディスクと、読むだけの `Microsoft.Authorization/*/read`) | azure.ts(`RoleDefinition` / `RoleAssignment`)。最初は持ち主が Owner として当てる。CI は自分のロールを書き換えられない |
| preview 用のアプリ | サブスクリプションの Reader | azure.ts |

**最初の 1 回**は [bootstrap-azure.sh](bootstrap-azure.sh) を tools/ のコンテナの中で流す(az は tools/Dockerfile に入っている。ホストには何も入れない)。
中身: `az login --use-device-code`(コードは持ち主がブラウザで入れる)→ billing profile と invoice section の ID を表示名「Doa」で引く →
CI のアプリの service principal のオブジェクト ID を引く → Azure subscription creator を付ける → `pulumi config set` →
`pulumi up --target`(Alias・provider・ロール・割り当ての 5 つだけ。Cloudflare・Entra・NetBird・R2 は対象にしない)→ `az provider register`(Compute・Network)。
要るもの(state の backend・パスフレーズ・環境変数)はスクリプトの先頭に書いてある。**終わったら `az logout`。**
`Pulumi.prod.yaml` の変更は PR にしてマージし、preview で差分が無いのを見る。**2 回目からは CI(OIDC)が当てる。**

billing profile と invoice section の ID を手で見るなら(`az login` のあと):

```shell
BA=17a9c70f-396d-5e6c-623a-bab6e90a47cf:ceb4ed9b-8ed3-4169-803a-75df8c52fcee_2019-05-31
az rest --method get --url "https://management.azure.com/providers/Microsoft.Billing/billingAccounts/$BA/billingProfiles?api-version=2024-04-01" \
  --query "value[].{name:name, displayName:properties.displayName}" -o table
az rest --method get --url "https://management.azure.com/providers/Microsoft.Billing/billingAccounts/$BA/billingProfiles/<billing profile>/invoiceSections?api-version=2024-04-01" \
  --query "value[].{name:name, displayName:properties.displayName}" -o table
```

- **Alias を消してもサブスクリプションは消えない**(解約はポータルから)。作り直すと別のサブスクリプションになるので `protect`
- 要検証: サブスクリプションの無いログインで azure-native の既定の provider が Alias を作れるか、CI の preview(Reader)が週次の refresh で Alias を読めるか

## 手元で流す

```shell
cd pulumi && pulumi install    # NetBird の SDK を作って bun install まで (tools/t.ps1 なら tools/t.ps1 sh -c 'cd pulumi && pulumi install')
bun run typecheck
export CLOUDFLARE_ACCOUNT_ID=… CLOUDFLARE_API_TOKEN=… AWS_ACCESS_KEY_ID=… AWS_SECRET_ACCESS_KEY=…
export PULUMI_CONFIG_PASSPHRASE_FILE=~/.config/doany/pulumi-passphrase
pulumi login "s3://doany-pulumi?endpoint=https://<アカウント ID>.r2.cloudflarestorage.com&region=auto"
pulumi preview --stack prod --diff
```

**`up` は手元から打たない。** main に入れれば CI が当てる。手元から当てると git と state がずれる。

**TypeScript だがビルドは無い。** Pulumi のランタイムも bun(`Pulumi.yaml` の `runtime: bun`)。
bun は型を見ないので `bun run typecheck` で別に見る(CI も流す)。

`report.ts` は `cf` を bun の上で起動する(`cf` の bin は `#!/usr/bin/env node` なので、そのまま起動すると
node を探しに行く)。**`cf` の出力は API の封筒を外した `result` だけ**(beta.12)だが、両方の形を読める。

## 版

| | どこで固定 | 追うもの |
| --- | --- | --- |
| Pulumi の CLI | [.pulumi-version](.pulumi-version) | Renovate(pulumi のまとめで SDK の `@pulumi/pulumi` と同じ PR。CLI を上げると `pulumi install` で bun.lock も変わる) |
| SDK・provider・`cf` | [bun.lock](bun.lock) | Renovate |
| NetBird の provider と包むプラグイン | [Pulumi.yaml](Pulumi.yaml) の `packages` | Renovate (自動マージしない) |
| bun | [.bun-version](.bun-version) | Renovate |
