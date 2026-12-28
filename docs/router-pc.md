# ルーター PC の設計

まだ作っていない。固定の回線にしたあと、ONU の直下に置く PC 1 台に、ルーターとその周りのアプリをまとめる案。今のルーターは [router.md](router.md)。

## 構成

図は [network.md](network.md) の「ルーター PC を置いたあと」。

| 場所 | 動かすもの |
| --- | --- |
| Talos | VM を動かす。IP を持つのは LAN の側だけ(ONU の側は IP なし、IPv6 も切る) |
| Talos の VM | VyOS。経路・NAT・ファイアウォール・DHCP・最低限の DNS の転送だけ |
| k8s | [koukan](https://github.com/danything/koukan)、AdGuard Home、監視。PC は今のクラスタのワーカーにする |

分け方の決まり: **止まると k8s を直せなくなるものは、k8s の外に置く。** DHCP は今 AdGuard Home (k8s) が配っているので、VyOS へ移す。

VM の NIC は、ONU の側が macvtap(既定)、LAN の側が `attachment: bridge`(ホストと VM が互いに届く)。VyOS の初期設定は `VirtualMachineConfig` の cloud-init で渡す。

IPv4 は固定 IP で、IPv6 の上の IPIP トンネル(VyOS の `ipip6`)で受ける。外からのポートは VyOS で転送する。

## なぜこの形か

| 選ばなかった形 | 理由 |
| --- | --- |
| VyOS を PC に直接入れる | ほかのアプリも VyOS の中で動かすことになる。インストールは対話で、YAML だけで作り直せない。ルーター専用の PC にするなら、このほうが単純 |
| VyOS を KubeVirt で動かす | 起動に k8s の API・Cilium・ストレージが要る。Z440 が落ちている間に再起動すると、ネットが戻らない。NIC を丸ごと渡せるのは利点 |
| VyOS を Pod で動かす | ホストの NIC・経路・nftables を直に書き換え、Talos と Cilium にぶつかる |
| koukan を VyOS のコンテナで動かす | VyOS を更新すると電話も止まる。ONU の側の NIC の IP と経路を取り合う。chart と sops と cert-manager が使えない |
| koukan を Talos Containers で動かす | 証明書を渡す仕組みを自分で作る。ヘルスチェックに落ちても再起動しない |
| VyOS の代わりに OpenWrt | 良いのは MAP-E に標準で対応することと、設定の画面があること。固定 IP は IPIP なので MAP-E は要らず、設定は git に置くので画面も要らない |

## 止まるもの

下の「順番」が全部済んだときの表。AdGuard Home を移すまでは、Z440 が落ちると名前も引けなくなる。

| 起きること | ネット | 電話 |
| --- | --- | --- |
| PC の Talos の更新・再起動 | 止まる | 止まる |
| VyOS の更新 | 止まる | 家の中のスマホの通話は続く(ひかり電話とは ONU の側の NIC で直接話す)。外にいるスマホとの通話は VyOS を通るので切れる |
| Z440 が落ちる | 止まらない | 動いているものは続く。その間に PC を再起動すると、Z440 が戻るまで起動しない |

## 決まっていないこと

- **固定 IP のつなぎ方:** トンネルの相手の IPv6 アドレスと、こちらの IPv6 アドレスが変わったときに知らせる仕組み(アップデートサーバー)が要るか。開通の書類で確かめる
- **VyOS のイメージ:** rolling に cloud-init が入っているか。無ければ自分で組む
- **速さ:** Talos 1.15 は NIC を VM に丸ごと渡せない(1.16 の予定)。仮想 NIC で 10Gbps の回線に足りるか測る
- **MAC が 2 つ:** ONU には VyOS と koukan が別の MAC でつながる。自分の回線で確かめる。同じ NIC のホストと macvtap は互いに届かないので、koukan と VyOS は LAN の側で話す
- **Wi-Fi:** 今はルーター(Pocket)が兼ねている。外すなら、代わりのアクセスポイントが要る
- **機種:** 回線が 10Gbps なので、10Gbps の NIC が 2 つ以上。OS が固まったときのために、画面と電源を外から操作する手段も決める

## 順番

1. PC を HGW の LAN の側に置き、VyOS の VM を YAML だけで作り直せるか、速さが足りるかを試す
2. クラスタのワーカーにし、AdGuard Home などを移す。DHCP を VyOS へ移すときは、範囲と予約(`deploy/adguardhome/static-leases.sops.yaml`。MAC は公開しないので sops のまま渡す)、配る DNS(IPv6 の分も。[router.md](router.md))も写す
3. koukan をひかり電話に直接つなげるようになったら([koukan の設計](https://github.com/danything/koukan/blob/main/docs/architecture.md)の段階 5)、HGW を外して ONU の直下に移す

## 元にした文書(2026-12-29)

- [Talos Hypervisor の正式版](https://www.siderolabs.com/blog/talos-hypervisor-is-generally-available)、[VirtualMachineConfig](https://docs.siderolabs.com/talos/v1.15/reference/configuration/hypervisor/virtualmachineconfig)、[1.15 のリリースノート](https://github.com/siderolabs/talos/releases/tag/v1.15.0)
- VyOS の[トンネル](https://docs.vyos.io/en/rolling/configuration/interfaces/tunnel.html)、[インストール](https://docs.vyos.io/en/rolling/installation/install.html)、[cloud-init (1.5)](https://docs.vyos.io/en/1.5/automation/cloud-init.html)
