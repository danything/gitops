# gitops

自宅の Kubernetes クラスタ(Talos Linux の 1 ノード)上のセルフホストアプリを [Argo CD](https://argo-cd.readthedocs.io/) で管理するマニフェスト群。

## 仕組み

[`bootstrap/argocd-repos.yaml`](bootstrap/argocd-repos.yaml) の ApplicationSet が org 内のリポジトリを走査し、
各リポジトリの `deploy/argocd.yaml` を見つけて Argo CD の Application を生成する。
このリポジトリがどうデプロイされるか(同期対象パス・autoSync 等)もクラスタ側ではなく
[`deploy/argocd.yaml`](deploy/argocd.yaml) で決まる。**Argo CD が同期するのは `deploy/` 以下だけ**
(`bootstrap/` は machine config 側。Argo CD が見るのは `bootstrap/argocd-repos.yaml` の 1 本だけ)。

`argocd-repos.yaml` は Argo CD の chart が作る `apps` Application が拾うので、**まっさらなクラスタでも CI を待たずに走りはじめる**
(詳しくは [`bootstrap/README.md`](bootstrap/README.md))。

## ディレクトリ

| | |
| --- | --- |
| `deploy/` | Argo CD が再帰的に同期するアプリのマニフェスト。**`_` で始まるディレクトリは同期しない** (動かしていないものの置き場。下の「動かしていないもの」) |
| [`bootstrap/`](bootstrap/) | クラスタそのものを組む層。**ここにあるものは全部 machine config に載る**([render.ts](bootstrap/render.ts) が描く)。Talos の設定([talos.sops.yaml](bootstrap/talos.sops.yaml))、Helm で入れるもの(Cilium・Argo CD 本体・cert-manager・OpenEBS LVM)、RBAC。PR ごとに [talos-boot](.github/workflows/talos-boot.yml) が VM で起動して確かめる |
| [`pulumi/`](pulumi/) | Cloudflare(R2・DNS・ゾーンの設定・通知)・Entra(リダイレクト URI・CI の信頼の設定)・NetBird の設定を Pulumi で持つ。**PR で差分がコメントされ、main に入ると当たる** |
| [`uptimeflare/`](uptimeflare/) | **家の外からの外形監視**(UptimeFlare を Cloudflare の Workers・D1・Pages で)。置くのは設定だけで、[uptimeflare.yml](.github/workflows/uptimeflare.yml) が上流をコミットで固定して取って出す。通知はメール(info@)と Matrix の alerts |
| [`recovery/`](recovery/) | **まっさらから建て直す入口**(手順・PV を戻す道具・暗号化した鍵)。git と restic だけで戻す |
| [`ops/`](ops/) | **クラスタの中で動く運用の道具**(.NET の Native AOT の実行ファイル 1 つ。サブコマンドで呼ぶ)。`ghcr.io/danything/gitops-ops` に置き、マニフェストは digest で固定 |
| [`tools/`](tools/) + `compose.yaml` | **手元の運用のコマンド(cf・sops・kubectl・talosctl など)はコンテナで動かす**。`tools/t.ps1 <コマンド>`(Windows の WSL コンテナ。wslc-compose)。手元にコマンドは入れない |
| [`docs/`](docs/) | [決定の記録](docs/decisions.md)、[Entra ID の認可](docs/entra.md)、[家のルーター](docs/router.md)、[家の入口の中継 VM](docs/relay.md)、[ノードの移設(2026-12)](docs/move-2026-12.md)、[Cloudflare の API トークン](docs/cloudflare-tokens.md) |
| [`ROADMAP.md`](ROADMAP.md) | やることと進捗(なぜそうしたかは `docs/decisions.md`) |
| `deploy/argocd.yaml` | このリポジトリ自身の Application 定義(他のリポジトリと同じ場所) |
| [`.sops.yaml`](.sops.yaml) | `*.sops.yaml` を SOPS(age)で暗号化する規則 |

## 秘密の扱い

**秘密は全部 SOPS + age で暗号化して git に置く。** 平文は git に入らない。

- **アプリの秘密**は各アプリの `deploy/secrets.sops.yaml`(このリポジトリでは `deploy/<アプリ>/secrets.sops.yaml`)の `SopsSecret`。
  クラスタの中の [sops-secrets-operator](deploy/sops-secrets-operator/) が復号して `Secret` にし、
  `reloader.stakater.com/auto: "true"` の注釈がある workload は [Reloader](deploy/reloader/) が入れ替える。
  クラスタの鍵(`bootstrap/sops-age.sops.yaml`)と管理者の鍵の両方で暗号化する([`.sops.yaml`](.sops.yaml))。
- **クラスタを組む層の秘密**(`bootstrap/*.sops.yaml`。クラスタの CA、Argo CD が git を読む GitHub App 鍵、
  cert-manager の Cloudflare トークン、fj.doany.io の資格情報、クラスタの age の鍵)は machine config に載る(`bootstrap/render.ts` が復号して載せる)。
  書き方は [`bootstrap/README.md`](bootstrap/README.md)。

管理者の鍵は [`recovery/sops-age.key.age`](recovery/)(バックアップの `env.age` と同じパスフレーズ)。
2026-11-02 まではアプリの秘密をセルフホストの Infisical に置いていた(やめた理由は [docs/decisions.md](docs/decisions.md)「秘密は SOPS で git に置く」)。

```shell
# 鍵はリポジトリの .home/(git に入らない)に置く。コマンドは tools/t.ps1 で動かす(tools/README.md)
tools/t.ps1 sh -c 'mkdir -p ~/.config/sops/age && age -d -o ~/.config/sops/age/keys.txt recovery/sops-age.key.age'
tools/t.ps1 sops edit deploy/matrix/secrets.sops.yaml      # 直して push する(画面に出すと平文になるので -d で見るときは注意)
```

## ホスト名の付け方

`*.doany.io` のサブドメインは短く付ける。**規則は 2 つだけ。**

| アプリ名 | 規則 | 結果 |
| --- | --- | --- |
| 2 語以上 | **それぞれの頭文字** | NetBird(Net + Bird)→ `nb`、Argo CD → `ac`、AdGuard Home → `ah`、Alertmanager(Alert + Manager)→ `am` |
| 1 語 | **頭文字と最後の子音** | denpa → `dp`、hubble → `hl`、prometheus → `ps`、tamasagashi → `ts`、yosegaki → `yk`、proxy → `px` |

**1 文字で足りていたものはそのまま。** 先に取ったもの勝ちで、`a`(auth)・`d`(AdGuard)・
`h`(headlamp)・`l`(lgtm)・`y`(yuzuriha)・`m`(matrix)・`e`(element)は 1 文字で置いてある。
新しく足すときは上の規則で 2 文字にする(1 文字はもう埋まっているものが多い)。
headlamp が 1 文字なのは、規則どおりだと head + lamp でも hubble の 1 語読みでも `hl` に
なってぶつかるため。

`doany.io` そのものはブログ。`*.s.doany.io` は SSO を通して LAN のホストへ中継する口
(Gateway のリスナーが段ごとに分かれている。[deploy/gateway/](deploy/gateway/))。
`cf.doany.io`(Cloud + Flare)は Cloudflare(Email Service の送り元など)が使う名前([pulumi/dns.ts](pulumi/dns.ts))。

## アプリ

| ディレクトリ | 内容 |
| --- | --- |
| [`gateway/`](deploy/gateway/) | 公開の入口の Gateway(ワイルドカードの証明書付き)と http → https。Cilium 本体は `bootstrap/` |
| [`auth/`](deploy/auth/) | SSO(`a.doany.io`)。oauth2-proxy で、SSO を持たない UI(AdGuard Home・Hubble・Prometheus・Alertmanager)と `*.s.doany.io` の前に立つ |
| [`cert-manager/`](deploy/cert-manager/) | `ClusterIssuer`(Let's Encrypt、DNS-01)。cert-manager 本体と Cloudflare のトークンは `bootstrap/` |
| [`argocd/`](deploy/argocd/) | Argo CD の公開経路(`ac.doany.io`)と OIDC の client secret。本体は `bootstrap/` |
| [`adguardhome/`](deploy/adguardhome/) | AdGuard Home (DNS フィルタ) |
| [`cloudflared/`](deploy/cloudflared/) | Cloudflare Tunnel のコネクタ。Cloudflare を通す名前の入口(トンネルは [pulumi/tunnel.ts](pulumi/tunnel.ts)) |
| [`external-dns/`](deploy/external-dns/) | ExternalDNS。**Cloudflare を通すアプリの DNS を、アプリの HTTPRoute の注釈から作る**(gitops には書かない)。直接つなぐアプリはワイルドカードで引ける |
| [`mta-sts/`](deploy/mta-sts/) | MTA-STS の方針ファイル(`mta-sts.doany.io`)。DANE・TLS-RPT と合わせて、doany.io 宛てのメールのサーバー間の TLS を守る |
| [`matrix/`](deploy/matrix/) | Matrix のサーバー一式(`m.doany.io`。Web 版の Element は `e.doany.io`、スマホと PC は公式のアプリ)。Tuwunel + hookshot(通知の受け口)+ LiveKit(通話。`lk.doany.io`、hostPort 8443 をルーターで転送)。**使い始めは [deploy/matrix/README.md](deploy/matrix/README.md)** |
| [`mado/`](deploy/mado/) | mado(`md.doany.io`。ブラウザから OD00 の RDP(エージェント経由)・Z440 の Talos のダッシュボード・Z440 の AMT(中からの道。[`mado-agent/`](deploy/mado-agent/) の DaemonSet が ME へ中継)を開く。[danything/mado](https://github.com/danything/mado))。`main` の上で動くので、`main` が落ちたときは使えない。**talosconfig の作り直しは [deploy/mado/README.md](deploy/mado/README.md)** |
| [`mado-agent/`](deploy/mado-agent/)・[`generic-device-plugin/`](deploy/generic-device-plugin/) | mado のエージェント(Z440 の中で ME の WS-Man へ中継。`/dev/mei*` だけを渡す)と、その `/dev/mei*` を Pod に渡す device plugin |
| [`forgejo/`](deploy/forgejo/) | Forgejo(`fj.doany.io`、git + Actions)+ PostgreSQL + Runner(dind)。GitHub Actions の課金を避けて CI をここで回すため。**使い始めの手順は [deploy/forgejo/README.md](deploy/forgejo/README.md)** |
| [`netbird/`](deploy/netbird/) | NetBird (VPN。combined コンテナ + 内蔵 IdP) |
| [`3proxy/`](deploy/3proxy/) | 3proxy (国内IP経由の HTTPS フォワードプロキシ) |
| [`volsync/`](deploy/volsync/)・[`backup/`](deploy/backup/) | バックアップ(VolSync で PVC のスナップショットを restic → Cloudflare R2)と、その見張り・etcd のスナップショット |
| [`sops-secrets-operator/`](deploy/sops-secrets-operator/)・[`reloader/`](deploy/reloader/) | 秘密の配布(git の `SopsSecret` を復号して Secret に)と、Secret が変わったときの Pod の入れ替え |
| [`trivy-operator/`](deploy/trivy-operator/) | Trivy Operator(動いているイメージの脆弱性と workload の設定ミスを VulnerabilityReport・ConfigAuditReport に書く) |
| [`monitoring/`](deploy/monitoring/) | kube-prometheus-stack(Prometheus・Alertmanager。Grafana は無し、画面は `ps.doany.io`・`am.doany.io` で SSO の後ろ)。段階は ROADMAP の「メトリクスとアラート」 |
| [`cluster/`](deploy/cluster/) | metrics-server(Talos に無い。`kubectl top` と各 UI の使用量表示)、`default` の ServiceAccount に API のトークンを付けない policy、cilium の値が git とズレていないかを毎日見る CronJob |
| [`smtp-relay/`](deploy/smtp-relay/) | メールの中継。アプリの SMTP を受けて Microsoft 365 へ Graph で送る(Exchange Online の SMTP AUTH の Basic 認証の廃止に備えて)。**送る側の設定は [deploy/smtp-relay/README.md](deploy/smtp-relay/README.md)** |
| [`renovate/`](deploy/renovate/) | Renovate(GitHub の danything・5ym と Forgejo の doa の全リポジトリの依存を上げる PR)。CronJob で 15 分おき。同じ namespace で Trivy と Opengrep が毎日全リポジトリの脆弱性・設定ミス・秘密の値・コードの脆弱性を調べ、リポジトリごとの issue に書く(公開リポジトリのコードの脆弱性と秘密の値は件数だけ)。**秘密の入れ方は [deploy/renovate/README.md](deploy/renovate/README.md)** |
| [`headlamp/`](deploy/headlamp/) | Kubernetes の Web UI(`h.doany.io`)。認証は Entra、権限は `bootstrap/apiserver-rbac.yaml` |
| [`rybbit/`](deploy/rybbit/) | Rybbit(`rt.doany.io`、アクセス解析。クッキー無し)+ ClickHouse + PostgreSQL + Redis。トドロクの離脱をファネル・ジャーニー・セッションリプレイで見る。**使い始めは [deploy/rybbit/README.md](deploy/rybbit/README.md)** |
| [`twenty/`](deploy/twenty/) | Twenty(`t.doany.io`、CRM・メモ・タスク・独自の表)。PostgreSQL と Redis。ログインは Microsoft(専用のアプリ登録 twenty)、AI からは MCP で読み書きする。**誰が入れるかと最初のワークスペースは [deploy/twenty/README.md](deploy/twenty/README.md)** |
| [`rallly/`](deploy/rallly/) | Rallly(`ry.doany.io`、日程調整。候補日に相手がアカウント無しで ○△× を付ける)と PostgreSQL。入れるのは持ち主だけ(ライセンスキー無しは 1 人まで)。**ログインと Microsoft の設定は [deploy/rallly/README.md](deploy/rallly/README.md)** |

**動かしていないもの**は `deploy/_<name>/` に置く。`_` で始まるディレクトリは Argo CD が同期しない
([bootstrap/argocd-repos.yaml](bootstrap/argocd-repos.yaml) の `directory.exclude`。全リポジトリ共通の決まり)。
動かすときは `git mv deploy/_<name> deploy/<name>`。

**アプリの多くはこのリポジトリに無い**(各リポジトリの `deploy/`。上の「仕組み」)。実際の一覧は `kubectl -n argocd get applications`。

