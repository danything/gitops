# mado

**ブラウザから Z440 の Talos のダッシュボードを開く入口**(`https://md.doany.io`)。[mado](https://github.com/danything/mado)
(OIDC でログインしてブラウザから RDP・Talos のダッシュボードを開く、自作の小さなゲートウェイ)をこのクラスタで動かす。
**`main` の上で動くので、`main` が落ちると使えない。** そのときは Z440 の AMT(`http://10.10.0.3:16992`)に J:COM 側の LAN から入る。

作業用の PC(OD00)は 2026-12 から厚木にあり、J:COM 側の LAN から外れた。OD00 には OD00 の上の mado(`https://amd.doany.io`)で入る(下の「OD00」)。

| | |
| --- | --- |
| 中身 | ブラウザの中の自前の RDP クライアント(TypeScript)が RDP を話し、mado は Entra の OIDC でのログインの確認と、ブラウザ ↔ つなぐ先の中継だけ。Windows のパスワードは mado に届かない |
| 動かし方 | [mado.yaml](mado.yaml)。イメージは `ghcr.io/danything/mado`(Native AOT の mado だけの distroless。版は digest で固定し Renovate が上げる。mado の自動更新は Windows のサービスのときだけで、ここでは動かない) |
| 入口 | Gateway `doany` の `https`(証明書はワイルドカード)→ `mado:8080`(http。`"tls": "proxy"`)。DNS は `*.doany.io` のワイルドカード(Cloudflare を通す)。NetBird の端末は 10.0.0.2 の Gateway に直接来る |
| WebTransport | 使わない(UDP はトンネルも Gateway も通らない)。中継は WebSocket だけ |
| ログイン | Entra の共用のアプリ登録(戻り先 `https://md.doany.io/callback` は [pulumi/entra.ts](../../pulumi/entra.ts))。アプリロール `admin` が無いと入れない(ほかのアプリと共通) |
| 秘密 | [secrets.sops.yaml](secrets.sops.yaml) の Secret `mado`: `client-secret`(`../auth/secrets.sops.yaml` の `oidc-client-secret` と同じ値)と `talosconfig`。`/secrets` に読み取りだけで置く |
| セッション | ログインのセッションの鍵は emptyDir。**Pod が作り直されるとログインし直しになる**(それ以外は残すものが無い) |
| つなぐ先 | `mado.json`(mado.yaml の ConfigMap)の `targets`。届く先は [network-policy.yaml](network-policy.yaml) で `targets` だけに絞ってある(足すときは両方) |
| ログ | 標準出力だけ(`tools/t kubectl -n mado logs deploy/mado`) |

## つなぐ先

| 名前 | 先 | |
| --- | --- | --- |
| Z440(Talos) | 10.0.0.2:50000(このノードの Talos API) | mado が Talos API を読んで並べるダッシュボード(CPU・メモリ・サービス・プロセス・カーネルと machined のログ)。バーの「シャットダウン」「再起動」は Talos に止める準備をさせてから電源を切る・再起動する(2 回押しで確定) |

詳しくは mado の [docs/talos.md](https://github.com/danything/mado/blob/main/docs/talos.md)。

- **Z440 の AMT(10.10.0.3)は入れていない。** AMT は OS と NIC を共用していて、同じ機械(このノード)の Pod からは届かない
  (2026-12-09 に Pod から確かめた)。AMT の電源の操作と SOL は J:COM 側の LAN から `http://10.10.0.3:16992`

## OD00

OD00(厚木の Windows の PC)の上で mado を Windows のサービス(MSI)として動かし、Cloudflare Tunnel で `https://amd.doany.io` に出す。
厚木の回線には受けの口が無いので、トンネルを使う。トンネルと DNS と Entra の戻り先は [pulumi/od00.ts](../../pulumi/od00.ts)・[pulumi/entra.ts](../../pulumi/entra.ts)。

- **cloudflared**: `winget install Cloudflare.cloudflared` で入れ、管理者の端末で `cloudflared service install <トークン>` を流してサービスにする。
  トークンは Cloudflare の画面(Networking → Tunnels → `od00`)で持ち主が見て、そのまま貼る(リポジトリと Pulumi の state には入れない)
- **mado**: `C:\ProgramData\mado\mado.json` を下のとおり書き、`client-secret.txt` に `../auth/secrets.sops.yaml` の `oidc-client-secret` を置いてから、
  リリースの `mado.msi` を入れる。前の Gateway の代わりに cloudflared が https を受け、mado は `127.0.0.1:8080` の http だけで待つ。
  WebTransport(UDP)はトンネルを通らないので切る。更新は mado が自分でする

```json
{
  "host": "amd.doany.io",
  "tls": "proxy",
  "listen": { "http": 8080, "hostname": "127.0.0.1" },
  "webtransport": false,
  "oidc": {
    "issuer": "https://login.microsoftonline.com/22ac977d-b140-4dc8-8150-90d645d3475b/v2.0",
    "client_id": "b0fa498f-7e6a-4fe1-a1c6-16fbbb6f397e",
    "client_secret_file": "client-secret.txt",
    "required_role": "admin"
  },
  "targets": [{ "name": "OD00", "host": "127.0.0.1" }]
}
```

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
