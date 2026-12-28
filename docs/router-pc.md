# ルーター PC の設計

まだ作っていない。固定の回線にしたあと、ONU の直下に置く PC 1 台に、ルーターとその周りのアプリをまとめる案。今のルーターは [router.md](router.md)。

## 構成

図は [network.md](network.md) の「ルーター PC を置いたあと」。

| 場所 | 動かすもの |
| --- | --- |
| Talos | VM を動かす。IP を持つのは LAN の側だけ(ONU の側は IP なし、IPv6 も切る) |
| Talos の VM | OpenWrt。経路・NAT・ファイアウォール・DHCP・最低限の DNS の転送だけ |
| k8s | [koukan](https://github.com/danything/koukan)、AdGuard Home、監視。PC は今のクラスタのワーカーにする |

分け方の決まり: **止まると k8s を直せなくなるものは、k8s の外に置く。** DHCP は今 AdGuard Home (k8s) が配っているので、OpenWrt へ移す。

VM の NIC は、ONU の側が macvtap(既定)、LAN の側が `attachment: bridge`(ホストと VM が互いに届く)。OpenWrt のイメージは、公式の Image Builder で設定(`files/` と uci-defaults)を入れて組む。管理画面(LuCI)は入れない。秘密も平文で入るので、sops はビルドのときに解き、**できたイメージは公開しない**。設定だけの変更は Ansible(`community.openwrt`)で差分を見てから当てる。版を上げるときは sysupgrade を使わず、VM のディスクごと替える(戻すときは前のディスクにする)。

IPv4 は固定 IP で、IPv6 の上の IPIP トンネル(OpenWrt の `ipip6`。MTU は既定が 1280 なので 1460 にする)で受ける。外からのポートは OpenWrt で転送する。

### 配線

- ONU → Cat6A → 10GBASE-T の SFP+ モジュール → NIC1
- LAN 側の NIC → DAC → Z440(SFP+ の NIC を足す)
- 別の LAN の口 → アクセスポイント

## なぜこの形か

| 選ばなかった形 | 理由 |
| --- | --- |
| ルーターの OS を PC に直接入れる | ほかのアプリもその中で動かすことになる。ルーター専用の PC にするなら、このほうが単純 |
| ルーターを KubeVirt で動かす | 起動に k8s の API・Cilium・ストレージが要る。Z440 が落ちている間に再起動すると、ネットが戻らない。NIC を丸ごと渡せるのは利点 |
| ルーターを Pod で動かす | ホストの NIC・経路・nftables を直に書き換え、Talos と Cilium にぶつかる |
| koukan をルーターの VM の中で動かす | ルーターを更新すると電話も止まる。ONU の側の NIC の IP と経路を取り合う。chart と sops と cert-manager が使えない |
| koukan を Talos Containers で動かす | 証明書を渡す仕組みを自分で作る。ヘルスチェックに落ちても再起動しない |
| PC に Wi-Fi カードを差して親機にする | Talos 1.15 はカードを VM に渡せない。市販のカードの多く(MT7925 など)は子機用で、親機にすると同時に 1 つの帯域しか使えない |

### OpenWrt と VyOS

| | OpenWrt | VyOS |
| --- | --- | --- |
| 無料の安定版 | ある | 安定の保証なしの rolling と、不定期の Stream だけ(LTS のイメージは契約者など) |
| 無人で作り直す | 公式の Image Builder | rolling に cloud-init が入っていない。イメージを自分で組む |
| 固定 IP(IPIP)と 10Gbps の回線 | 設定つきの記事がある | そのまま使える例が見つからない |
| メモリ | 128 MB 以上が目安 | 最低 4 GB |
| 設定の管理 | Ansible で差分。時間内に確定しないと戻る | 1 つのファイルで差分が見やすい。時間内に確定しないと戻る |
| 更新の失敗から戻す | 仕組みが無い(ディスクごと替える) | 前の版が残る |
| サポート | 新しい系列が出ると前の系列は終わる(年 1 回ほどの大きな更新が要る) | rolling を追い続ける |

無料の安定版があり、イメージを git から組めるので OpenWrt にする。下の「決まっていないこと」で切断が直らなければ VyOS に替える。

## 止まるもの

下の「順番」が全部済んだときの表。AdGuard Home を移すまでは、Z440 が落ちると名前も引けなくなる。

| 起きること | ネット | 電話 |
| --- | --- | --- |
| PC の Talos の更新・再起動 | 止まる | 止まる |
| OpenWrt の更新 | 止まる | 家の中のスマホの通話は続く(ひかり電話とは ONU の側の NIC で直接話す)。外にいるスマホとの通話は OpenWrt を通るので切れる |
| Z440 が落ちる | 止まらない | 動いているものは続く。その間に PC を再起動すると、Z440 が戻るまで起動しない |

## 決まっていないこと

- **固定 IP のつなぎ方:** トンネルの相手の IPv6 アドレスと、こちらの IPv6 アドレスが変わったときに知らせる仕組み(アップデートサーバー)が要るか。開通の書類で確かめる
- **切断:** 10Gbps の回線で、トンネル用に `ip6ifaceid` を付けると約 8 時間ごとに 10 秒ほど切れる報告がある([openwrt#13454](https://github.com/openwrt/openwrt/issues/13454)。open)。24 時間以上つないで確かめる
- **トンネルへの外からの転送:** 動かした記事が見つからない。確かめる
- **速さ:** Talos 1.15 は NIC を VM に丸ごと渡せない(1.16 の予定)。仮想 NIC と IPIP トンネルで 10Gbps の回線に足りるか測る(測った例は見つからない)
- **MAC が 2 つ:** ONU には OpenWrt と koukan が別の MAC でつながる。自分の回線で確かめる。同じ NIC のホストと macvtap は互いに届かないので、koukan と OpenWrt は LAN の側で話す
- **Wi-Fi:** 今はルーター(Pocket)が兼ねている。外すので、アクセスポイントを LAN につなぐ。機種は決めていない
- **機種:** 回線が 10Gbps なので、10Gbps の NIC が 2 つ以上。OS が固まったときのために、画面と電源を外から操作する手段も決める

## 順番

1. PC を HGW の LAN の側に置き、OpenWrt の VM を git だけで作り直せるか、上の切断・転送・速さを試す
2. クラスタのワーカーにし、AdGuard Home などを移す。DHCP を OpenWrt へ移すときは、範囲と予約(`deploy/adguardhome/static-leases.sops.yaml`。MAC は公開しないので sops のまま渡す)、配る DNS(IPv6 の分も。[router.md](router.md))も写す
3. koukan をひかり電話に直接つなげるようになったら([koukan の設計](https://github.com/danything/koukan/blob/main/docs/architecture.md)の段階 5)、HGW を外して ONU の直下に移す

## 元にした文書(2026-12-29)

- [Talos Hypervisor の正式版](https://www.siderolabs.com/blog/talos-hypervisor-is-generally-available)、[VirtualMachineConfig](https://docs.siderolabs.com/talos/v1.15/reference/configuration/hypervisor/virtualmachineconfig)、[1.15 のリリースノート](https://github.com/siderolabs/talos/releases/tag/v1.15.0)
- OpenWrt の[ipip6](https://github.com/openwrt/openwrt/blob/v25.12.7/package/network/ipv6/ds-lite/files/dslite.sh)、[サポートの決まり](https://lists.openwrt.org/pipermail/openwrt-announce/2026-December.txt)、[10Gbps と固定 IP の設定の例](https://y2tech.net/blog/inet/building-a-10g-speed-router-with-bananapi-r4-and-openwrt-part-2-2-11122/)
- VyOS の[配布](https://vyos.net/get/)、[トンネル](https://docs.vyos.io/en/rolling/configuration/interfaces/tunnel.html)、[インストール](https://docs.vyos.io/en/rolling/installation/install.html)、[cloud-init (1.5)](https://docs.vyos.io/en/1.5/automation/cloud-init.html)
