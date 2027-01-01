# mado

**ブラウザから家の PC と Z440 に入る入口**(`https://md.doany.io`)。[mado](https://github.com/danything/mado)
(OIDC でログインしてブラウザから RDP・Talos のダッシュボードを開く、自作の小さなゲートウェイ)をこのクラスタで動かす。

**`main` の上で動くので、`main` が落ちると mado も使えない。** そのとき Z440 の AMT は LAN から `http://10.0.0.3:16992`。

| | |
| --- | --- |
| 中身 | ブラウザの中の自前の RDP クライアント(TypeScript)が RDP を話し、mado は Entra の OIDC でのログインの確認と、ブラウザ ↔ つなぐ先の中継だけ。Windows のパスワードは mado に届かない |
| 動かし方 | [mado.yaml](mado.yaml)。イメージは `ghcr.io/danything/mado`(Native AOT の mado だけの distroless。版は digest で固定し Renovate が上げる) |
| 入口 | Gateway `doany` の `https`(証明書はワイルドカード)→ `mado:8080`(http。`"tls": "proxy"`)。DNS は `*.doany.io` のワイルドカード(Cloudflare を通す)。NetBird の端末は 10.0.0.4 の Gateway に直接来る |
| 中継 | OD00 はブラウザと PC のエージェントが WebRTC で直接つなぐ(mado を通らない)。つなげなければ mado の WebSocket。ほかは WebSocket だけ |
| ログイン | Entra の共用のアプリ登録(戻り先 `https://md.doany.io/callback` は [pulumi/entra.ts](../../pulumi/entra.ts))。アプリロール `admin` が無いと入れない(ほかのアプリと共通) |
| 秘密 | [secrets.sops.yaml](secrets.sops.yaml) の Secret `mado`: `client-secret`(`../auth/secrets.sops.yaml` の `oidc-client-secret` と同じ値)と `talosconfig`。`/secrets` に読み取りだけで置く |
| セッション | ログインのセッションの鍵は emptyDir。**Pod が作り直されるとログインし直しになる**(それ以外は残すものが無い) |
| つなぐ先 | `mado.json`(mado.yaml の ConfigMap)の `targets`。届く先は [network-policy.yaml](network-policy.yaml) で `targets` だけに絞ってある(足すときは両方) |
| ログ | 標準出力だけ(`tools/t kubectl -n mado logs deploy/mado`) |

## つなぐ先

| 名前 | 先 | |
| --- | --- | --- |
| OD00 | エージェント(`"type": "agent"`) | 別の場所の作業用 PC(CGNAT)。PC の Windows のサービス `mado-agent` が `/agent` に張りに来て、mado の中継を PC の RDP へ渡す(mado の [README「エージェント」](https://github.com/danything/mado#エージェント))。Windows のユーザー名とパスワードで入る。`key_sha256` は PC で `mado-agent install` したときに出る、鍵の SHA-256。鍵を作り直したら替える |
| Z440(AMT) | 中から(`machine: main`) | このノードの AMT を、[../mado-agent](../mado-agent) のエージェントが ME(/dev/mei*)を通して渡す(mado の [docs/amt-local.md](https://github.com/danything/mado/blob/main/docs/amt-local.md))。WS-Man の状態・再起動・SOL・IDE-R の有効化まで。電源を切る・入れる・SOL・IDE-R は出ない(LAN から `http://10.0.0.3:16992` か、別の機械の mado から) |
| Z440(Talos) | 10.0.0.4:50000(このノードの Talos API) | mado が Talos API を読んで並べるダッシュボード(CPU・メモリ・サービス・プロセス・カーネルと machined のログ)。バーの「シャットダウン」「再起動」は Talos に止める準備をさせてから電源を切る・再起動する(2 回押しで確定) |

詳しくは mado の [docs/talos.md](https://github.com/danything/mado/blob/main/docs/talos.md)。

- **Z440 の AMT(10.0.0.3)には LAN からは届かない。** AMT は OS と NIC を共用していて、同じ機械(このノード)の Pod からは届かない
  (2026-12-09 に Pod から確かめた)。なので上の Z440(AMT) は中から(エージェント経由)。AMT の電源の操作と SOL は LAN から `http://10.0.0.3:16992`

## talosconfig を作り直す

Talos の鍵は役割 `os:operator` の talosconfig(90 日。止める・再起動と etcd のスナップショットまでで、設定は変えられない。
漏れたときの影響と理由は [docs/decisions.md](../../docs/decisions.md)「手で持つもの」)。
**期限の 14 日前から、mado の Talos の画面のバーに「あと N 日で切れます」と出る。** 出たら作り直す:

```sh
tools/t --admin sh deploy/mado/renew-talosconfig.sh   # 新しい期限が出る
git commit -am "mado: talosconfig を作り直す" && git push   # PR を通してマージ
```

[renew-talosconfig.sh](renew-talosconfig.sh) は管理者の talosconfig(SOPS の Talos の CA からコンテナの中で作る。tools/README.md)で
`talosctl config new --roles os:operator --crt-ttl 2160h` して、`secrets.sops.yaml` に暗号化して入れる。平文は画面にもディスクにも出さない。
マージすると sops-secrets-operator が Secret を書き換え、Reloader が mado を入れ替える。

**client secret を回したときは** `secrets.sops.yaml` の `client-secret` も直す(`tools/t sops edit deploy/mado/secrets.sops.yaml`。値は base64)。

## 遅いとき

mado の画面(自前の RDP クライアント)は H.264 を使わず、昔からのビットマップの更新(RemoteFX など)をブラウザの CPU で描く。
普段使いは家の中から Windows App で直接 RDP し、mado は外からの入口と割り切る。遅いときはブラウザの窓を小さくする
(窓の大きさがそのまま RDP の解像度になる)か、「窓に合わせる(画素数 50%)」にするか、Windows 側で見た目の効果を切る。
OD00 の RDP は 60fps にしてある(レジストリの `DWMFRAMEINTERVAL` = 15。既定は 30fps。前の `mado/setup.ps1` が入れた)。
