# 決定の記録

なぜこの技術・この形を選んだかをここに置く。手順と進捗は [`../ROADMAP.md`](../ROADMAP.md)。

## 層ごとに戻し方を分ける

ノードにシェルが無いので、「k8s オブジェクト」は **git から ArgoCD で再構築**(etcd スナップショットは近道)、
「ホスト設定」は machine config(git 管理)、「PV データ」だけがバックアップツールの仕事になる
(手順は [../recovery/README.md](../recovery/README.md))。**ツール選定は PV データの部分にしか効かない。**

変えないと決めてあるもの: restic のリポジトリ形式・パスフレーズ・バケット、StorageClass の名前 `local-path`
(中身は Z440 で OpenEBS LVM に替えた。名前は各リポジトリの PVC が名指ししている)、ArgoCD + ApplicationSet + 各 repo の `deploy/argocd.yaml`、
**復元手順は公開で秘密を含まない**という性質。

## bond0 の MAC を固定する(2026-12-17 にやめた)

旧居のルーターの IPv6 ホスト公開が bond0 の MAC を指していたので、`BondConfig` の `hardwareAddr` で固定していた。
2026-12-17 に 361T(bond0)を使わなくなり、BondConfig ごと消した。

## ツール選定(比較の結論)

判断基準は、(1) in-cluster で動かせること、(2) **手元からも同じリポジトリを同じコマンドで読める**こと、
(3) 復元の依存物が「バイナリ 1 つ + 秘密 1 組」で済むこと、の 3 つ。

**結論: restic。** 手動でも `restic restore` 1 本で戻せ、手元の restic CLI で同じリポジトリを読める。
kopia は Velero 経由だと独自のレイアウトになり、Velero は git からの再構築と役割が被り、borg などは in-cluster に持っていけない。
取るのは VolSync(PVC ごとにスナップショットから。下の「ストレージを OpenEBS LVM LocalPV に、バックアップを VolSync にする」。2026-11 までは k8up)。

リモートは Cloudflare R2 のバケット `doany-restic`(APAC、Standard)。API トークンは
Object Read & Write をこのバケットだけに絞った Account API token。下り(egress)が無料なので復元で費用が跳ねない。

### 手で持つもの(根っこ)

**手で持つのは age のパスフレーズ 1 つだけ。** 他は全部、そのパスフレーズから辿れるところに置いてある。

| | 置き場 | 開け方 |
| --- | --- | --- |
| R2 の鍵 + restic のパスフレーズ | `recovery/env.age`(公開 repo) | **パスフレーズで直接**(`age -d`) |
| SOPS の age 秘密鍵 | `recovery/sops-age.key.age`(公開 repo) | **パスフレーズで直接**(`age -d`) |
| Talos の `secrets.yaml` | `bootstrap/talos-secrets.sops.yaml`(公開 repo・SOPS 済み) | 上の age 鍵で(`sops -d`) |
| `bootstrap/` の残りの `*.sops.yaml`(chart の値の秘密、fj.doany.io の資格情報) | 公開 repo・SOPS 済み | 同上 |

**`recovery/` の 2 つだけ `age -p` なのは、それが「まだ何も無い状態で最初に開けるもの」だから。**
それ以外は age 鍵さえ手に入れば開くので、`bootstrap/` と同じ SOPS に揃えてある。

**`talosconfig` は保存しない。** `secrets.yaml` から `talosctl gen config` で毎回出てくる派生物で、
TTL も付いている。使い捨てにするほうが安全(../bootstrap/talos.md)。
例外は mado に持たせる Talos のダッシュボードと電源の操作(シャットダウン・再起動)用の 1 つだけで、役割は `os:operator`、期限は 90 日、
SOPS で暗号化して git に置く(`deploy/mado/secrets.sops.yaml`。作り直しは [../deploy/mado/README.md](../deploy/mado/README.md))。`os:operator` は `os:reader` に、ノードの再起動・シャットダウン、etcd のバックアップ(スナップショット)と警報の扱いなどを足したもの。
設定の書き換え・リセット・アップグレードは `os:admin` が要るので、漏れてもクラスタの設定は変えられない。
ただし **etcd のスナップショットは取れる**。Kubernetes の Secret は Talos の secretbox で暗号化して etcd に入っていて、
その鍵はマシンの設定の秘密の部分(`os:operator` では読めない。`bootstrap/talos-secrets.sops.yaml` の `secretboxencryptionsecret`)にあるので、
スナップショットからそのままは読めないが、ConfigMap などほかのリソースは平文で読める。`os:reader` より漏れたときの影響は大きい。
それでも読むだけ(`os:reader`)にしないのは、mado からは AMT で既に強制電源オフ・強制再起動ができ、
Talos に止める準備をさせてから止める道を足すほうが、普段の操作が安全側になるから。
クラスタの中では Secret `mado`(namespace `mado`)になり、mado の Pod だけが読む(Secret を読める権限はクラスタの管理者だけ)。
90 日で切れるので、その範囲で受け入れる。
(2026-12 までは mado を J:COM 側の PC の Windows のサービスで動かし、鍵は `C:\ProgramData\mado` に DPAPI で置いていた。)

R2 の鍵を GitHub の秘密(gist・Actions)に置かないのは、GitHub のトークンがあちこちに散っているため。
GitHub 側が丸ごと漏れても、バックアップ(を消せる鍵)だけは無事な状態を残す。

### そのパスフレーズをどこに置くか

**公開 repo に暗号文が載っている以上、オフラインで無限に総当たりされる。強度がすべて**なので
diceware 6〜7 語相当を使う。**同期ストレージ(OneDrive など)を正本にしない** ──
復元のときに Microsoft アカウントと MFA デバイスが要るようになり、「`curl` 1 本とパスフレーズだけ」が崩れる。

| | 何を置くか | 理由 |
| --- | --- | --- |
| **パスワードマネージャ**(正本) | パスフレーズ + **何を開ける鍵かと復元手順の URL** | 携帯から取れる。**クラスタの Entra とは独立した認証**であること(クラスタの中のものは循環するので不可) |
| **紙、2 か所**(1 つは家の外) | 同上 + `recovery/*.age` を base64 で印刷(19 行) | 火事・盗難・端末紛失、GitHub が読めない場合に耐える |
| **記憶** | パスフレーズ | 出先で全部が閉じている状況を消す。ただし単独では信用しない |

**暗号文の副本は OneDrive の Personal Vault でよい**(公開 repo にあるものなので機密性は要らない)。
**ただしパスフレーズは同じ場所に入れない** ── Microsoft アカウント 1 つで全部になる。

見送ったもの: **暗号文を公開 repo から外す**(`curl` 1 本で始められる軽さを失う。diceware 6〜7 語なら総当たりは成立しない)、
**YubiKey で SOPS の鍵をハードウェアに置く**(効くのは「復号のたびに秘密が手元の PC に載る」ほう。YubiKey 2 本と
復旧時の `pcscd` が増える。入れるなら SOPS の鍵だけで、`recovery/env.age` は軽いまま残す)。

## DB の整合性の取り方

**scale down せず、ダンプも取らない。** VolSync が PVC のスナップショットから取る(crash-consistent。Postgres・SQLite の WAL・RocksDB は
そこから自分で立ち直る)。取る定義は各アプリの `deploy/volsync.yaml`(アプリと一緒に消える)、VolSync 本体は [../deploy/volsync/](../deploy/volsync/)。

## Talos の起動順序をどう組むか

Talos には helm-controller が無く、inlineManifests は Helm を実行できないので、手元の `render.ts` が `helm template` して載せる。
**ArgoCD はアプリの秘密無しで起動する。** `$argocd-oidc:client-secret` のような参照は Secret が無いと警告して文字列のまま返す
(`util/settings/settings.go`)ので、SSO が効かないだけで同期は動く。順序は
**Cilium → ArgoCD → ArgoCD が sops-secrets-operator を入れる → operator が SopsSecret から Secret を作る → SSO が効く**
(operator の age の鍵は machine config が入れる。下の「秘密は SOPS で git に置く」)。
その窓の間は `admin.enabled: false` なので UI に誰も入れない(要るなら一時的に戻す。`kubectl` で見る)。

### 層の分け方

| 層 | 中身 | 資格情報 |
| --- | --- | --- |
| **machine config** | **`bootstrap/` の全部**(`argocd-repos.yaml` を除く)。inline が 8(cilium / lvm-localpv / `storage.yaml` / `apiserver-rbac.yaml` / argocd / cert-manager / SOPS の Secret 2 つ)、URL で 10 個(CRD が gateway-api / argocd ×3 / cert-manager / VolumeSnapshot ×3、snapshot-controller ×2) | 入力(`bootstrap/talos-secrets.sops.yaml` など)が SOPS 済みで、生成物は git に置かない |
| **ArgoCD** | `deploy/`。`ClusterIssuer`・Gateway・auth・`SopsSecret` など、本体が machine config に居る部品の平文(と SOPS 済み)のマニフェストもここ(2026-10 までは `bootstrap/` に混ぜて Application `bootstrap` が当てていた) | — |

- **CRD だけ URL で渡すのは大きさの都合。** 埋めると machine config が 341 KB → 4 MB を超える。
  `KubeExternalManifestConfig` は Talos がそのために用意している入口([bootstrap/render.ts](../bootstrap/render.ts))
- **平文の残りは ArgoCD。** 鶏と卵にならない ──
  ArgoCD が動くのに要るもの(本体・repo の資格情報・入口の `apps`)は全部 machine config にあり、この層に頼っていない。
  この層が要る CRD も machine config が入れる(`SopsSecret` の CRD だけ `deploy/` から来るので、最初の何回かは retry)。
- **SOPS の Secret を machine config に入れる。** 復号鍵はクラスタにも CI にも渡さないので、ArgoCD からは当てられない。
  machine config の入力(`bootstrap/talos-secrets.sops.yaml`)もクラスタ CA の秘密鍵を含む SOPS なので信頼水準は変わらず、起動時点で存在する
- **Helm を実行する場所はクラスタの外(手元の生成時)だけ。** Cilium は CNI なので inlineManifests 以外に置きようがなく、
  ArgoCD も同じ扱いにすればクラスタ内に Helm コントローラを持たなくて済む。版の追従は Renovate

## machine config と Cilium の chart をどう連動させるか

**machine config を「派生物」にする。** `helm template` の出力を `KubeInlineManifestConfig` に包んで `--config-patch` として渡す
([bootstrap/render.ts](../bootstrap/render.ts))ので、Cilium の値がリポジトリに二度書かれない。Renovate は
`bootstrap/cilium-values.yaml` の先頭の `# version:` を見ていて、machine config は毎回そこから描き直されるだけ。

**`helm upgrade` は使わない。** 更新経路は「`cilium-values.yaml` を直す → [rollout.ts](../bootstrap/rollout.ts)」。古い machine config のまま
`upgrade-k8s` を流すと走っている Cilium が巻き戻る([../bootstrap/talos.md](../bootstrap/talos.md)「当て方」)。
流し忘れは [CronJob cilium-drift](../deploy/cluster/cilium-drift.yaml) が毎日 live と突き合わせる
(2026-12 までは GitHub Actions が `ks.doany.io:6443` を読みに来ていた。中継 VM は 6443 を外に出さないので、クラスタの中で比べる)。
bootstrap のあとに `helm install` する案は、再構築のたびに「CNI が無いので何も動かない」状態での手作業が増えるので採らない。

**描いた結果はコミットしない。** 描き出しを git に置いて Renovate に描き直させる案は採らない:
- **描き出しは秘密を含む**(クラスタの CA と SOPS の Secret 2 つ)。ここだけは手元で描くしかなく、描く道具は結局残る
- 描き出しは machine config で 980 行・310 KB(1 行が長い)。版を上げるたびにその差分が積もる
- 代わりに **描くたびに変わる値を潰した**(Hubble の証明書)。
  同じ入力なら生成物はバイト単位で同じなので、`apply-config --dry-run` の差分がそのまま「何が変わるか」になる

**起動に要らないものは ArgoCD に置く**(metrics-server は `deploy/cluster/metrics-server.yaml`。版上げが `upgrade-k8s` 無しで済む)。cert-manager は移さない ── CRD を machine config から外すと Talos の prune が CRD を消しうる(消えれば
全 namespace の Certificate が道連れ)。

## ルーティングの選定

**Cilium(CNI + Gateway API)に寄せる。** `Ingress` API は凍結済みで ingress-nginx は retire。
**Talos で後から替えるのが高いのは CNI だけ**なので先に決め、Ingress・LB・証明書は Gateway API に寄せて後から差し替えられるようにした。

| | 選択 |
| --- | --- |
| CNI | Cilium |
| kube-proxy | Cilium の kubeProxyReplacement |
| LoadBalancer | 使わない(hostPort と Gateway の hostNetwork。下記) |
| Ingress | Cilium Gateway(Gateway API) |
| 証明書 | cert-manager(Cloudflare DNS-01) |
| 認証 | oauth2-proxy を前段のプロキシに(下記) |

- **Cilium 1.20 は Gateway API v1.6.1 の CRD を要求する。** 古いと GatewayClass が `Waiting for controller` のまま止まる
- **`terminationGracePeriodSeconds` が長い Pod**(denpa と tuner-agent、6 時間)は Recreate と組むと入れ替わらない。`--grace-period=0 --force` で消す

### LoadBalancer をどう置き換えるか

**hostPort を選んだ。** ルータの DMZ 転送先と AdGuard の split-horizon が**ノード自身の IP**(`10.0.0.4`。旧居では IPv6 も)に固定されていて、
LB-IPAM の仮想 IP だとクラスタ外の変更が要り、IPv6 のプレフィックスは RA 由来で変わりうる。
hostPort ならノードの全アドレスで受けられ、送信元 IP も保たれる。ノードが増えて VIP が要るなら、そのとき LB-IPAM に移る。

| 対象 | hostPort |
| --- | --- |
| Gateway(`cilium-gateway-doany`) | 80 / 443。Envoy が hostNetwork で bind し、外からの通信はそこに直接届く。Service の nodePort はランダムなままでよい(`bootstrap/cilium-values.yaml` の `nodePort`) |
| adguardhome | 53 UDP・53 TCP・853 TCP。2026-12-17 から hostNetwork(LAN の DHCP をするため。deploy/adguardhome/deployment.yaml) |
| matrix の LiveKit | 8443-8446 UDP・8443 TCP |
| 3proxy(tls-terminator サイドカー) | 3129 TCP |

- **Cilium の hostPort は既定で無効**(`hostPort.enabled`)。有効にしたら対象の Pod を作り直す(サンドボックス作成時に設定される)。
  `ss` には出ないので確認は `cilium-dbg service list | grep HostPort`
- **hostPort と RollingUpdate は両立しない**(新しい Pod が Pending で止まる)。AdGuard と 3proxy は `strategy: Recreate`
- **Gateway はアドレスが付くまで `Programmed=False`。** `gatewayAPI.hostNetwork` でノードの IP が `status.addresses` に入る
- **`nodePort.range` を広げない(既定の 30000-32767)。** Cilium は nodePort の範囲に入る hostPort を張らない(`80-32767` にしたら 853・8443・3129 が一斉に落ちた)。
  前段を入れ替えるときは、自分で配っている chart の入口(denpa の `httpRoute`)も数えること

### 3proxy と AdGuard の DoH はサイドカーで TLS を終端する

- **3proxy**(TLS 終端 + 素の TCP): Cilium は `mode: Terminate` のリスナーに TLSRoute しか許さず、同じ 443 に Terminate と Passthrough を
  同居させると ProtocolConflict で 443 ごと落ちる。nginx(stream)のサイドカーが **hostPort 3129** で終端して `127.0.0.1:3128` に渡す
- **AdGuard の DoH**: AdGuard は `/dns-query` を HTTPS の口(443)でしか出さない(平文の 80 は 404)。
  `BackendTLSPolicy` は Cilium 1.20.1 が Accepted にするだけで実装していない。nginx のサイドカーが `/dns-query` だけを
  `https://127.0.0.1:443` へ回す。Cilium が `BackendTLSPolicy` を実装したら両方まとめて消せる

### クライアント IP(`Cluster` のままでよい)

Gateway の Service は `externalTrafficPolicy: Cluster`。**単一ノードでは backend が必ず同じノードに居るので SNAT されない**
(denpa は公開側から 401・LAN から 200、AdGuard の DoH のログに端末の IPv6 が残る)。
**ノードを足すときは `Local` に変える**(Cilium の Helm 値 `gatewayAPI.externalTrafficPolicy`)。そうしないと AdGuard のクライアント別統計と
denpa の住所判定が壊れる。`Local` は Envoy の居るノードだけが応答するので、外側の振り分けもそれに合わせる。

### 認証は Cilium の Gateway では賄えない

Cilium には Gateway API の OIDC も ext auth も無い(cilium/cilium#24848・#30587、`ExternalAuth` は #45704)。
forward-auth が要るルートは **oauth2-proxy を前段のプロキシとして置く**(HTTPRoute → oauth2-proxy → アプリ)。
Entra のトークンは大きく(セッション実測 4293 バイト)、Cookie に載せる方式(Envoy Gateway の内蔵 OIDC など)は 4096 バイトの壁に当たる。
アプリ側(ArgoCD、denpa、NetBird など)はそれぞれ自前で OIDC を持つ([entra.md](entra.md))。

### sticky cookie は Cilium 1.21 待ち

Gateway に sticky cookie が無い(要るのは tamasagashi 1 本。更新中に HTML と CSS/JS が別の Pod から返る 404 を防ぐため)。
Gateway API の session persistence は experimental チャネル限定、Cilium は 1.21 から(cilium/cilium#48029)、
`sessionAffinity: ClientIP` は Gateway 経路に効かない。いまは replicas 1 で穴を受け入れている。
**1.21 に上げるときに Gateway API CRD を experimental に替え(`bootstrap/render.ts` の URL)、tamasagashi の HTTPRoute に `sessionPersistence` を足す。**
それまでにアプリを複数 replica にするなら、セッション固定が無いことを先に確かめる。

## chart を配るときと、chart で入れるとき

**Helm chart を配る(OCI で push する)**のは denpa(yosegaki も配っていたが、2026-12-20 に danything/site へ統合してアーカイブした)。入れ方は利用者に選ばせる(`helm install` でも `Application` でも同じものが入るのが正しい)。このクラスタは ArgoCD の `Application` に統一した。

配る chart でやらないこと(踏んだもの。自分の chart はどれも該当しない):

- リソース名に時刻や乱数を入れない(GitOps は同期のたびに別物として作り直す)
- CRD は `templates/` ではなく `crds/` に置く(`templates/` だとアンインストールで CR が全部巻き添えになる)
- 全ワークロードに `podAnnotations` と `resources` を出す(注釈は Reloader・ArgoCD が振る舞いを足す口)
- patch で中身を入れ替えない(chart の patch 更新で Dragonfly が Valkey に替わり、values のチューニングが黙って無効になった)
- 入口(`Ingress` / `httpRoute`)を既定で作らない

**別のリリース名で入れ直すと別物として作り直しになる**(名前を切り詰める chart がある)。入れ方を替えるときは `helm template` と live を先に突き合わせる。

## 秘密は SOPS で git に置く(2026-11-02 に Infisical から替えた)

**アプリの秘密は各 `deploy/<アプリ>/secrets.sops.yaml`(`SopsSecret`)に暗号化して置き、クラスタの中の
[sops-secrets-operator](../deploy/sops-secrets-operator/) が復号して `Secret` にする。** Pod の入れ替えは [Reloader](../deploy/reloader/)。
暗号化はクラスタの鍵と管理者の鍵の 2 つ([../.sops.yaml](../.sops.yaml))。クラスタの鍵は `bootstrap/sops-age.sops.yaml` で machine config が入れる。

それまではセルフホストの Infisical(chart は machine config、operator は `deploy/infisical/`)が持っていた。やめた理由:
秘密の置き場がクラスタの中にあるので、建て直しでは Infisical の DB と `ENCRYPTION_KEY`・Kubernetes auth の CA を先に手で戻す必要があり、
戻るまで他の全部の Secret(VolSync のものも)が来なかった。SOPS なら秘密は git にあり、復元で秘密のために何もしなくてよい。

## PT3 チューナー

denpa の tuner-agent は Earthsoft PT3(`earth_pt3`)の `/dev/dvb` と B-CAS リーダーに依存している。
**公式 extension `siderolabs/dvb-pt3` を使う**([siderolabs/pkgs#1682](https://github.com/siderolabs/pkgs/pull/1682))。
v1.15.0-alpha.1 からしか無いので、**正式版を待つより PT3 を先に取り、本番を alpha に乗せている**。
extension は `earth_pt3` を blacklist して配るので、`bootstrap/talos.sops.yaml` の `machine.kernel.modules` で読ませる。
復調とチューナーのモジュールは、v1.15.0-alpha.2 から Talos がカーネルの要求(`request_module`)で読む([siderolabs/talos#14724](https://github.com/siderolabs/talos/pull/14724))。

**駄目だったときの保険: KubeVirt の VM にパススルー。** PT3(05:00.0)は IOMMU グループ 36 に単独、B-CAS は USB(GemPC Twin 08e6:3437)。
`intel_iommu=on` は schematic に残してあるが、vfio は `bootstrap/talos.sops.yaml` から外した(PT3 をホストのドライバと取り合う)ので、戻るなら足し直す。
**自前 extension を `imager` で焼く案は採らない**(アップグレードのたびに自前ビルドになる)。

## 依存の更新をどこまで自動で入れるか

共有プリセット `5ym/repo-config` で、**パッチとマイナーは 1 つの PR にまとめて自動マージ、メジャーと Helm chart は人が見る**
(chart はパッチ更新でも中身が入れ替わることがある)。
PostgreSQL は 17 の線に固定(メジャーでデータディレクトリの互換が切れ、dump / restore が要る)、argo-cd の chart は自動マージしない。
理由はそれぞれ [../renovate.json](../renovate.json) の `description`。Renovate 自体は [deploy/renovate/](../deploy/renovate/) の CronJob で動く。

## PVC を守る仕掛けをやめた

**「git で消したものは消える」を優先する**、という判断(本人)。PVC の `Prune=false,Delete=false` は git から消しても PVC が残り、
`reclaimPolicy: Retain` は追われない Released の PV を作っていた。

**代わりの後ろ盾はバックアップ。** 誤って消したときの最大損失は 24 時間ぶん。

**承知しておくこと**: `Delete=false` も外したので、**Argo CD の Application を消すと PVC も消える**。
マニフェストを消すのは git のレビューを通るが、Application の削除は UI のボタン 1 つで済む。

**`storageClassName` はバインド済み PVC では変更も削除もできない。** 変えるときは PVC を止め、PV を `Retain` にして古い PVC を消し、
PV の `claimRef` を外して書き換え、新しい PVC を `volumeName` で同じ PV に結ぶ。

## バックアップに何を含めるか

**有料でも取る。** R2 の無料枠(10 GB-month)に収めることを目的にすると録画を捨てることになる。
容量が問題になるのは桁が変わったとき(数百 GB)。課金は期間中の日次ピークの平均で、操作の回数は桁違いに余っている。

- 保持は VolSync の ReplicationSource で日次 7・週次 4・月次 6(遡れるのは約半年。[../deploy/volsync/](../deploy/volsync/))。etcd は日次で日次 7・週次 4
  ([../deploy/backup/etcd-snapshot.yaml](../deploy/backup/etcd-snapshot.yaml))
- 戻せるかは毎月 1 日に [../deploy/backup/restore-check.yaml](../deploy/backup/restore-check.yaml) が最新を取り出して確かめる

| 対象 | 判断 |
| --- | --- |
| 録画 | **エンコード済み(`denpa-encoded`)だけ、1 世代**(ReplicationSource の `retain: {last: "1"}`。danything/denpa の `deploy/volsync.yaml`)。放送は取り直せないので容量より価値を優先する(本人)。中身が入れ替わるので世代を持つと消えたファイルを抱え続ける |
| 生 TS の作業領域(`denpa-raw`) | **取らない。** エンコードが終われば消え、数時間で入れ替わる。14 GB まで育つ |
| AdGuard のクエリログ | **保持を 7 日に。** 純粋な計測データで、復元時に無くても困らない |

## ストレージを OpenEBS LVM LocalPV に、バックアップを VolSync にする(2026-10-20 に決め、10-31〜11-01 に移した)

**弱点は戻す側だった。** local-path はスナップショットを取れないので、DB は論理ダンプを取り、戻し方が経路ごとに 7 通りに分かれていた。
スナップショットを取れるストレージにすると、次の 2 つが一度に手に入る:

- **ダンプが原則いらない。** スナップショットは crash-consistent で、Postgres・SQLite(WAL)・Tuwunel(RocksDB)はそこから自分で立ち直る。
  VolSync にフックが無いこと(作者が入れないと明言)が問題でなくなる
- **戻すのが自動になる。** VolSync の volume populator は、`dataSourceRef` で ReplicationDestination を指した PVC を
  作るだけで中身を埋める。ただし **populator は copyMethod: Snapshot が必須**(ドキュメントに明記)なので、local-path では使えない

選んだもの:

| | 判定 |
| --- | --- |
| **OpenEBS LVM LocalPV**(thin プール) | ◎ ローカル型で軽い。thin のボリュームでスナップショットが取れる。**OpenEBS の hostpath はスナップショットが無い**ので選ばない |
| TopoLVM | ○ 同等。対応表が Kubernetes 1.36 まで(1.37 は表の外)。スナップショットは thin のみ・同じ台でのみ戻せる |
| Longhorn | △ 複製型。1 台では重さの割に得るものが無い。**台数を増やすときに足す**(下) |
| Rook/Ceph | × 3 台以上・台ごとの専用ディスク・運用の知識が前提。数台の規模には過剰 |
| **VolSync**(Snapshot + populator) | ◎ データだけを PVC 単位で宣言的に取る。リソースは git と ArgoCD が戻すので役割が分かれる |
| Velero | ○ 取る前後のフックがあり、利用者も多い。ただしリソースのバックアップが git と重複し、戻すのは命令型で、リソースまで戻すと ArgoCD とぶつかる |

Talos は `RawVolumeConfig` と `LVMVolumeGroupConfig` でボリュームグループを machine config だけで作れる(シェルも特権 Pod も要らない)。
ボリュームは未割り当ての領域にしか作れないので、入れ直す Z440 への移設に合わせて移った。

**台数を増やすとき**は Longhorn を足し、止まって困るアプリから順に移す。VolSync の populator があれば、
StorageClass を変えた PVC を作り直すだけで中身が埋まるので、ストレージの乗り換えも同じ手で済む。
入口(Gateway・AdGuard・LiveKit)と API の宛先は 1 台の IP に固定されているので、そのときは VIP(Cilium の L2 Announcements、Talos の共有 VIP)も要る。

### 組んだ形

- **VG は Talos、thin プールは DaemonSet。** `RawVolumeConfig` `lvm`(EPHEMERAL の残り全部)を `LVMVolumeGroupConfig` で VG `data` にする。
  Talos の `LVMLogicalVolumeConfig` は linear と raid だけで thin を作れない。OpenEBS は thin プールが無いと**最初の PVC と同じ大きさ**で作り、
  あとから広げない(Talos に dmeventd が無く、自動の拡張も効かない)。なので [bootstrap/storage.yaml](../bootstrap/storage.yaml) の
  `lvm-thinpool` が VG の 90% で作り、出来たらノードにラベルを付け、OpenEBS のノードの Pod はそのラベルで初めて動く。
  LVM のメタデータを書くのを OpenEBS と取り合わないため(コンテナごとにロックが別)、`lvm-thinpool` が書くのはプールが無いか小さいときだけ
- **Talos の側で要ったもの**: `dm_thin_pool` のモジュール(Talos のカーネルではモジュールで、コンテナからは読めない)。
  `dm-snapshot` は組み込み。起動時の VG の有効化は Talos がする(`thin_check` が無いのは lvm2 が飛ばす)。Talos は知らない LV を消さない
- **StorageClass の名前は `local-path` のまま**(既定)。各リポジトリの PVC は書き換えない。`thinProvision: "yes"`(スナップショットから戻せるのは thin だけ)、
  xfs(ext4 は `lost+found` を作り、PGDATA がボリュームの直下の Postgres の initdb が落ちる)
- **`storageCapacity: false`。** thin なので PVC の大きさの合計がプールを超えても作れる(ただし合計はプールに収める。下の項目)。true だと kube-scheduler が
  プールの空きより大きい PVC を Pending にする
- **PVC の合計はプールに収める。** 超えて実際に埋まると、PVC の中の残量の見張り(denpa の `disk.ts` など)が鳴る前にプールが埋まり、
  全部の PVC の書き込みが止まる。使用量に比べて大きすぎた PVC(Forgejo・Matrix・Rybbit・AdGuard)を縮め、残りを録画(denpa の encoded)に回した。
  VolSync の `<pvc>-dst` の作業用の PVC(`volsync-<pvc>-dst-dest`。populator の元のスナップショットを持つので残す)は、この大きさの合計には数えない。
  書くのは戻すときだけで、使うのは戻した中身(そのときのバックアップ)の大きさ分。実際の使用は `lvs` の Data%(bootstrap/README.md)で見る(バックアップする PVC の中身は、アプリの PVC と dst で最大 2 つ分になる)
- **snapshot-controller と VolumeSnapshot の CRD は chart の同梱を使わず**、external-snapshotter のタグの URL で入れる(版は `talos.sops.yaml` の先頭)。
  クラスタに 1 つのもので、VolSync も使う
- **talos-boot が確かめていること**: VG と thin プール(VG の 9 割)、PVC が xfs で bind、VolumeSnapshot が readyToUse、
  スナップショットから作った PVC に中身が戻る、再起動のあとも PV が戻る

local-path から変わったこと: **PVC の requests が本当の上限になった**(local-path はディスクの残り全部が使えた。
中身が PVC より大きいと populator は埋められない)、**新しい PVC の直下が root の 0755**(local-path は 0777。root 以外で書くアプリは `fsGroup` が要る)。

確かめていないこと: **thin プールが溢れたときの挙動と見張り**(データとメタデータのどちらが溢れても書き込みが止まる。
いまは `lvm-thinpool` が 90% で NotReady になるだけで、通知は無い。VolSync は毎日スナップショットを取るので、余裕と通知が要る)。

## VPN を wg-easy から NetBird にした

要るのは **プライバシー(全部を自宅経由にする)・DNS(AdGuard)・家の LAN(10.0)の機器に入る**の 3 つ(Z440 の AMT へは通らない。routing peer が同じ機械の上で、AMT は OS と NIC を共用するので届かない)。
**NetBird は routing peer が独立した概念で、1 台構成でも問題が起きない**(Headscale は管理サーバーとサブネットルータの同居を避けよと書いている)。

**公式 Helm chart は使わない**(更新が止まっている。[netbirdio/helms#39](https://github.com/netbirdio/helms/issues/39))。
v0.65.0 から management/signal/relay が 1 つの combined コンテナなので、素の Deployment で足りる(`deploy/netbird/`)。

- **gRPC と HTTP が同じホスト名・同じポートに混在する。** gRPC のサービスを GRPCRoute に、`/api` `/oauth2` `/relay` `/ws-proxy` を
  HTTPRoute に、残りをダッシュボードに振った。GRPCRoute なら Cilium が backend を h2c 扱いするので Gateway の設定を触らない
- **STUN は外のもの(Cloudflare)を使う。** 内蔵だとクラスタの中の routing peer から WAN 側に届かず、IPv4 の P2P に落ちる
- **`livenessProbe` は付けない。** healthcheck は `localhost:9000` にしか bind されない
- **外部 IdP(Entra)は設定ファイルに書けない**(0.62 以降はストアに入るデータ)。ダッシュボードか `POST /api/identity-providers` で足す。
  リダイレクト URI は `https://nb.doany.io/oauth2/callback` 固定

## 公開経路(HTTPRoute)をどこに置くか

**それぞれが公開しているものと同じ場所**に置く
(このリポジトリの `deploy/<name>/httproute.yaml`、各アプリのリポジトリの `deploy/httproute.yaml`。argocd・auth・gateway の経路も `deploy/` の下)。

これらは全部 ArgoCD が当てる。ArgoCD が壊れても当たっている経路は消えず、
直すのは Headlamp か `tools/t.ps1 --admin` の kubectl で足りる。
外部露出の一覧は `kubectl get httproute,grpcroute -A` が正確で、git を読むより早い(一覧の一枚は作らない)。

**落とさずに動かす**: ArgoCD は「git から消えた + 自分が追跡している」ものを prune する。別リポジトリへは移送先を**先に**マージして
tracking-id が書き換わってから元を消す。同じリポジトリの中で Application をまたぐときは、元の Application の自動同期を先に止めてから移す(2026-10 に `bootstrap` から `deploy/` へ移したときのやり方)。

## DNS:直接つなぐアプリと Cloudflare を通すアプリを分ける

**Cloudflare を通すのが基本。遅延・通信量・Cloudflare が通さないものだけ直接つなぐ**(2026-10-22、本人)。
やり方と直接つなぐものの一覧は [deploy/external-dns/README.md](../deploy/external-dns/README.md)。

それまでは逆(社内用は直接、SaaS のように外へ出すものだけ Cloudflare)で、通すものに個別に注釈を付けていた。
直接つなぐ理由のあるもの(UDP・853 / 6443・100MB を超える上り・2 段の名前・遅延)を洗い出すと、それ以外は社内用でも
Cloudflare で困らなかったので、**例外の側に印を付ける**形に裏返した(`*.doany.io` を proxied にし、外すものに `cloudflare-proxied: "false"`)。
止めずに切り替えるため、外すものの明示のレコードを先に作り、家の IP で引けるのを確かめてからワイルドカードを proxied にした(#500 → #501)。
NetBird は管理画面だけ Cloudflare に分ける案もあったが、IdP・API・relay が同じ名前に同居していて得が無いので、丸ごと直接にした。

**Cloudflare を通す名前は Cloudflare Tunnel、直接つなぐ名前は専用の Gateway だけで受ける**(2026-12-25、本人)。Cloudflare の迂回は入口で防ぎ、アプリに防ぐコードは書かない。理由は [relay.md](relay.md)。

**DNS もアプリのリポジトリで持つ(疎結合)。** 中央の IaC(Pulumi・DNSControl・OctoDNS)に一覧を置くと、アプリを足すたびに 2 か所を直す。
ExternalDNS は HTTPRoute の注釈だけで決まり、自分が作ったレコード(所有の印の TXT 付き)にしか触れないので、メールや DDNS の家の IP と同居できる。
疎結合にできる候補(ExternalDNS・cloudflare-operator・Crossplane)のうち、DNS が主役で利用者が多いのが ExternalDNS。

**Entra のリダイレクト URI は中央(`pulumi/entra.ts`)のまま。** 共用のアプリ登録 1 つに全アプリの URI が入るので、そもそも中央に集まる。

## メールは Exchange Online の SMTP AUTH をやめ、クラスタの中の中継から Graph の sendMail で送る(2026-10-24)

SMTP AUTH の Basic 認証は 2026-12 末に既定で無効になる。移る先の候補は OAuth(XOAUTH2)・Graph の `sendMail`・IP で許すコネクタ。

- **XOAUTH2 は使えない。** `info@doany.io` は Exchange Online Kiosk で、Kiosk は SMTP の OAuth に対応していないとされる。
  Infisical(2026-11-02 にやめた)はそもそも SMTP のユーザー名とパスワードしか話せなかった
- **コネクタ(IP で許す)は家の IP が固定でないので筋が悪い**
- したがって **Graph の `sendMail`**。アプリごとに Graph を話させず、普通の SMTP を受けて Graph に渡す中継
  ([smtp-oauth-relay](https://github.com/JustinIven/smtp-oauth-relay)、`deploy/smtp-relay/`)を 1 つ置き、3 つのアプリは向け先だけ替えた
- **Graph の `Mail.Send` をテナント全体には付けない。** 誰としてでも送れてしまうので、Exchange の RBAC for Applications で
  送れるメールボックスを `info@doany.io` だけに絞った。初回は組織が dehydrated で `Enable-OrganizationCustomization`(取り消せない)が要り、
  実体化まで数時間かかった
- 中継は秘密を持たない(アプリが SMTP AUTH でクライアントシークレットを渡す)。クラスタの中だけで TLS なし、届く namespace は NetworkPolicy で絞る

## Argo CD に Secret も管理させる(resource.exclusions を外した。2026-11-03)

**Secret を `resource.exclusions` で丸ごと外すのをやめた。** 外したのは 2026-09-06 の復元リハーサルのときで、
当時の Infisical operator が `InfisicalSecret` の注釈を Secret にコピーし、`argocd.argoproj.io/tracking-id` まで付いていたため、
Argo CD がその Secret を自分の資源と見なし、git に無いので prune していた。

いまは Infisical を使っておらず、Secret を作るのは sops-secrets-operator だけ。こちらは `secretTemplates` に書いたラベルと注釈しか
Secret に付けない(`sopssecret_controller.go`)ので、tracking-id は付かず、外す理由が無くなった。
一方で外したままだと、chart が作る Secret が黙って作られない。2026-11-03 に denpa の chart の Secret(エージェントと組む合言葉)が
これで作られず、denpa が起動できなかった(Forgejo を chart で入れなかったのも同じ理由)。

外したときに Argo CD に引っかかっていた Secret はその 1 つだけだった(各 Application の「excluded in the settings」の条件)。
bootstrap の Secret は machine config で入れていて、Argo CD の対象外(`exclude: bootstrap/**`)なので変わらない。

## メモリを 32GB に合わせる(2026-11-20)

**ノードのメモリが 48GB から 32GB に減った**(8GB の RDIMM × 4)のに、limits の合計は 80GiB のままで、値の多くは 46GiB を前提にしていた。
2026-11-20 16:05 (JST) に Talos の OOM コントローラ(メモリの PSI を見て、ノードが詰まると cgroup ごと SIGKILL する)が、
limits の無い BestEffort の Pod(argocd-application-controller・argocd-repo-server・cilium-envoy)を殺した。
きっかけはメモリの量そのものより I/O で、遅い SATA の SSD の trim(Talos の `FilesystemTrimConfig`。既定で 168 時間おき、今回は 69GB)と
Renovate(3 本で約 3GiB)が重なって I/O が詰まり、PSI が上がった。etcd のヘルスチェックも 2 回落ちた。
そのときの実使用は 10.5GiB ほど(`kubectl top node`)で、足りなかったのは量ではなく、詰まったときに誰から殺されるかの順だった。

**決めたこと**: 大食いの上限を 32GB に収まるように下げ、基盤の BestEffort には requests と limits を付け、同時に走るものをずらす。
Talos の OOM コントローラは limits のある Pod を 0 点にして標的から外すので、limits を付けるとまず BestEffort のアプリが選ばれる。
そのぶん limits は実測の 2 倍以上にして、cgroup の OOM で自分から落ちないようにした。

| 何 | 前 | 後 | 理由 |
| --- | --- | --- | --- |
| Forgejo の dind(`deploy/forgejo/runner.yaml`) | 28Gi・capacity 8 | **10Gi・capacity 3** | 1 本あたり 3Gi 強で、前(28Gi / 8)と同じ。CI 以外の実使用 10GiB と denpa の 8Gi を足しても 28GiB |
| denpa(danything/denpa の `deploy/application.yaml`) | 24Gi | **8Gi** | 平常は 100Mi ほど。ffmpeg(エンコード 2 本・その場の変換 4 本まで)を積んでも収まる量。chart の既定も 8Gi にした |
| tuner-agent(同上) | 無し | **128Mi / 512Mi** | 実測 94〜97Mi(チューナー 9 台)。.NET の GC は limits に合わせて動く |
| Renovate(`deploy/renovate/renovate.yaml`) | parallelism 3 | **2** | 1 本で最大 4Gi。3 本目は先に終わった番号のあと(どれも 1.5〜8 分) |
| VolSync の 24 本 | 全部 19:00 UTC | **18:00〜19:55 UTC に 5 分おき** | 一覧は [../deploy/volsync/application.yaml](../deploy/volsync/application.yaml)。mover は requests 128Mi・limits 1Gi |
| Argo CD・cert-manager・Cilium の Envoy と operator と Hubble・OpenEBS LVM(`bootstrap/*-values*.yaml`) | 無し(BestEffort) | 実測の近くを requests、2〜8 倍を limits | 値は各ファイルのコメント。repo-server は helm を描くたびに膨らむので 1Gi |
| kubelet(`bootstrap/talos.sops.yaml` の `KubeletConfig` と `WorkloadResourceConfig`) | 既定 | ホストに 2GiB を予約、evictionHard 500Mi、evictionSoft 1.5Gi(1 分) | OOM コントローラより先に kubelet が順番を決めて追い出す |

- **bootstrap/ の分(Argo CD・cert-manager・Cilium・OpenEBS LVM・kubelet)は Argo CD では当たらない。** machine config なので
  `bootstrap/rollout.ts` で当てる([../bootstrap/talos.md](../bootstrap/talos.md)「当て方」)
- **evictionHard は書いたものだけになる**(書かなかった nodefs などの既定は 0 になる)ので、既定の値も書き写した。
  追い出しの猶予は `evictionMaxPodGracePeriod: 60`(denpa は 6 時間待つので、そのままでは空かない)
- **まだ BestEffort のもの**: adguardhome・auth の oauth2-proxy・netbird・trivy-operator・
  snapshot-controller(URL で入れていて値を渡せない)。実測は小さいが、詰まったら先に殺される。順に足す
- **trim**: 64MiB ごとに 5 秒休む(`FilesystemTrimConfig`、2027-01-01)。書かなければ一度に流れる。
  前は 1GiB ごとに 1 秒(2026-12-24)で、69GB に 13 分 49 秒かかり(1GiB に約 11 秒)、その間ディスクが 95% 埋まって etcd が遅れ、
  controller-manager・scheduler などが落ちては起きた。64MiB なら 1 回 1 秒弱、全体で 2 時間弱の見込み(計算。次の trim で確かめる)
- **最初の数日に見ること**: dind の OOMKilled(10Gi を 3 本で分ける。CI の山は測っていない)、VolSync の mover の OOMKilled
  (restic はリポジトリの索引の大きさでメモリが増える。落ちると notify が鳴る)、denpa のエンコード中の使用量(山は測っていない)。
  当てる前に `kubectl describe node main` の requests の合計(2026-11-20 は 8.4GiB)が新しい allocatable(約 28.2GiB)に収まるかも見る
- **戻す側(ReplicationDestination)の mover には limits を付けていない。** PVC を作るときに 1 回だけ走り、
  大きい PVC を戻すのが OOM で止まるほうが困るため

**メモリを足すなら**: 空きが 4 スロットある。今の Samsung M393A1G43DB1-CRC(DDR4-2400 8GB の ECC RDIMM)と同じものを足す
(挿す順は [../ROADMAP.md](../ROADMAP.md)「ノード main(HP Z440)」)。足しても上の limits と予約はそのままでよい(余りが増えるだけ)。

## Renovate を速くする(2026-12-04)

前は 15 分おきの CronJob だけで、1 回 6〜7 分(danything の 18 リポジトリが毎回 clone から)。push から Renovate が動くまで最大 20 分ほど。
**キャッシュを PVC に残し、5 分おき・3 本同時にし、webhook でそのリポジトリだけをすぐ回す**ことにした(中身は [../deploy/renovate/README.md](../deploy/renovate/README.md))。

- 3 本同時は「メモリを 32GB に合わせる」で 2 本に下げたものを戻した。ノードの capacity は 2026-12-04 に 64GB(`kubectl describe node main`)で、
  使っているのは 7GiB ほど。上の節の limits はそのまま
- webhook の受け口は、次の候補から自分で書くものを選んだ(GitHub のスター数などは 2026-12-04)

| 候補 | スター | 最後のリリース | ライセンス | 足すもの | 持ち主の手 | 選ばなかった理由 |
| --- | --- | --- | --- | --- | --- | --- |
| **自分で書く**(hook.yaml。2026-12-20 に Bun の ConfigMap から運用の道具 ops の `hook` へ。[../ops/](../ops/)) | — | — | — | Deployment 1 つ(ops のイメージ。.NET の Native AOT、ASP.NET Core の Minimal API)。依存 0 | 無し | (選んだ)署名・拾うイベント・まとめ方・同時の数を Renovate に合わせて書ける。Job は CronJob の jobTemplate を写すので、イメージや資源は 1 か所 |
| Mend Renovate Community Edition(mend/renovate-ce-ee) | 330 | 15.13.0(2026-11-30) | 独自(無料だが Mend の利用規約) | Renovate を内に持つサーバー。今の CronJob と置き換え | **Mend にアカウントを作りライセンスキーを取る** | 持ち主の手が要る。中身が閉じていて、run.sh の受け持ち・postUpgradeTasks・Forgejo の扱いを移し直す |
| Argo Events(argoproj/argo-events) | 2,720 | v1.9.12(2026-12-01) | Apache-2.0 | controller・EventSource・Sensor と EventBus(NATS / JetStream の 3 Pod) | 無し | webhook 1 つに部品が多すぎる。重複をまとめる・owner ごとに 1 本にするのは Sensor で書きにくい |
| adnanh/webhook(+ kubectl) | 12,247 | 2.8.3(2026-02-12)、Docker Hub `almir/webhook` 214 万 pull | MIT | Go の 1 バイナリ。Job を作るのに kubectl とシェルが要る | 無し | distroless にできない(シェルで kubectl を呼ぶ)。まとめる・待つは自分で書くことになり、結局スクリプトが要る |
| Tekton Triggers(tektoncd/triggers) | 594 | v0.38.0(2026-11-09) | Apache-2.0 | controller・webhook・interceptors・EventListener | 無し | Tekton の CRD 一式。重複をまとめる仕組みが無い |
| Knative Eventing(knative/eventing) | 1,565 | v1.24.1(2026-12-01) | Apache-2.0 | Knative の CRD と broker 一式 | 無し | 同上でさらに大きい |

## Pulumi の土台を別の stack にする(2026-12-18)

state のバケット・CI の Cloudflare のトークンと GitHub の secret・Azure のサブスクリプションと CI の RBAC は、
**別の stack [pulumi/bootstrap/](../pulumi/bootstrap/index.ts)(TS)を持ち主が CLI のログイン(cf / az / gh)で手元から流す。**
初回は手元の state で作り、`pulumi stack migrate` で R2 へ移す(手順は [../pulumi/README.md](../pulumi/README.md)「土台」)。

採らなかったもの:

- シェル(bootstrap-state.sh など): 命令的で、差分が見えない
- Ansible: state が無く消したものが残る。Python と collection の依存。数年に 1 回なので腐る。道具が本体と 2 つになる(R2 と API トークンの collection の有無は未確認)
- バケットを本体の stack に import: 失くしたときは本体の state も無いので、手間が減らない
- `pulumi do`(`--input-file` / `--stateless`): 1 リソースずつの命令的な呼び出しで、揃える・消す・import が無い。research preview
- Pulumi Cloud: バケットとパスフレーズは要らなくなるが、state を外に預ける。無料は 1 人(リソースは無制限)。ESC の OIDC に Cloudflare は無く、最初のトークンは残る。セルフホストは Enterprise だけ

調べたこと: cf の OAuth の scope に `account_api_tokens:create`・`workers-r2.*`・`dns.write`・`zone-settings.write`・`notifications.write`・`argotunnel.write` がある
(workers-sdk の `packages/workers-auth/src/cf/scopes.ts`)。wrangler のログインには無い。Pulumi の docs は DIY のバケットの作り方を書いていない。

## Renovate を renovate-operator に替える(2026-12-20)

「Renovate を速くする」の CronJob + run.sh + 自作の webhook の受け口(ops の `hook`)を、**mogenius/renovate-operator** に替える
(中身は [../deploy/renovate/README.md](../deploy/renovate/README.md))。自前のコード(run.sh・github-app-token.mjs・Hook.cs)を持たずに済む。

| 候補 | スター | 最後のリリース | ライセンス | 選ばなかった理由 |
| --- | --- | --- | --- | --- |
| **mogenius/renovate-operator** | 666 | 7.2.0(2026-12-10) | MIT | (選んだ)GitHub App のトークン・webhook の受け口(HMAC)・Forgejo・リポジトリごとの Job と同時の数を持つ。chart は helm.mogenius.com |
| 自前のまま(CronJob + ops の hook) | — | — | — | 動いているが、トークン・受け口・まとめ方を自分で保守する |
| renovatebot/helm-charts の renovate | 147 | 47.39.5(2026-12-20) | AGPL-3.0 | CronJob を作るだけ。webhook も App のトークンも無い |
| Mend Renovate Community Edition | 330 | 16.0.0(2026-12-16) | 独自 | Mend のライセンスキーが要る(上の節) |
| secustor/renovate-operator | 2 | 無し(2024-08 で止まっている) | AGPL-3.0 | 保守されていない |

入れる前に確かめたこと(7.2.0 のソース):

- **webhook の署名**: GitHub は `X-Hub-Signature-256` を HMAC-SHA256 で確かめる(`IsWebhookSignatureValid`、`hmac.Equal`)。Forgejo も同じ
  `X-Hub-Signature-256: sha256=…` を送る(forgejo の `services/webhook/shared/payloader.go`)ので同じ道で確かめられる。
  `Authorization: Bearer` が来たときは secret との一致を定数時間で比べる。秘密の無い・合わない要求は通らない(wslc で Go のテストを書いて確かめた)。
  `X-Forgejo-Signature`(`sha256=` の無い 16 進)だけの要求は常に落ちるが、Forgejo はいつも `X-Hub-Signature-256` も付けるので困らない
- **GitHub App**: GitHubAppInstallationSet がインストールごとに RenovateJob を作り、トークンを作り直す。Forgejo は RenovateJob を別に 1 つ
- **同時の数とキャッシュ**: RenovateJob ごとに `parallelism: 1`(今と同じ owner ごとに 1 本)。キャッシュは同じ PVC に RenovateJob ごとのディレクトリ

## 外形監視を UptimeFlare で家の外に置く(2026-12-20)

クラスタの中の監視(Prometheus・Alertmanager)は家と一緒に落ちるので、外から公開のホストを見るものを別に置く。
**UptimeFlare**(lyc8503/UptimeFlare、Apache-2.0)を Cloudflare の無料の枠(Workers の cron・D1・Pages)で動かす。中身は [../uptimeflare/README.md](../uptimeflare/README.md)。

- **別のリポジトリ(上流の template から作る形)にしない。** gitops には設定とワークフローだけを置き、上流はコミットで固定して取る。
  上流の更新は Renovate の PR になり、上流の手順の写しを持たない(上流の `deploy/init_d1.py`・`deploy.tf` をそのまま使う)
- **通知の URL・トピック・パスワードは公開のリポジトリに書かない。** 設定には目印だけを書き、Actions の secret で埋める
- Cloudflare の鍵は Pulumi の土台(pulumi/bootstrap/)で作る。Workers Scripts の権限はスクリプトに絞れないので、main だけが読める Environment に置く
- 上流の KV から D1 への移行(`migrate_kv.py`)は流さない(KV を使ったことが無く、流すと鍵に KV の権限が要る)
