# ルーター PC の設計

**必要になったときだけ作る。** 固定の回線にしたら、まずレンタルのホームゲートウェイ(HGW、XG-100NE)だけで使い、Z440 は HGW の LAN4 に直接つなぐ(今の NIC は 1Gbps。10Gbps にするなら NIC を足す)。HGW で足りなければ、中古の PC を買って HGW の LAN に置き、ルーターとその周りのアプリをまとめる。ここから下はそのときの設計。HGW は外さない。今のルーターは [router.md](router.md)。

## 構成

図は [network.md](network.md) の「ルーター PC を置いたあと」。

| 場所 | 動かすもの |
| --- | --- |
| HGW | ひかり電話、Wi-Fi、IPv6。OpenWrt を置いたら、IPv4 と DHCP は止める |
| ルーター PC の Talos | VM を動かす |
| Talos の VM | OpenWrt。IPv4 の経路・NAT・ファイアウォール・DHCP・最低限の DNS の転送だけ |
| k8s | [koukan](https://github.com/danything/koukan)(HGW の内線になる)、AdGuard Home、監視。PC は今のクラスタのワーカーにする |

分け方の決まり: **止まると k8s を直せなくなるものは、k8s の外に置く。** DHCP は今 AdGuard Home (k8s) が配っているので、OpenWrt へ移す。

ネットワークは 1 つにする。HGW・OpenWrt・ほかの機械を同じ LAN に置き、DHCP でデフォルトゲートウェイを OpenWrt にする。こうすると HGW の Wi-Fi につないだ端末も OpenWrt を通り、アクセスポイントを足さなくてよい。IPv6 は HGW から直接出るので、IPv6 のファイアウォールは HGW が受け持つ。

IPv4 は固定 IP で、IPv6 の上の IPIP トンネル(OpenWrt の `ipip6`。MTU は既定が 1280 なので 1460 にする)で受ける。HGW の `http://<HGW>:8888/t` で「IPv4 の一時停止」をして、トンネルを OpenWrt に任せる。DHCP は別の設定(「DHCPv4サーバ設定」)で切る。外からのポートは OpenWrt で転送する。

VM の NIC は 1 つで、`attachment: bridge`(ホストと VM が互いに届く)。OpenWrt のイメージは、公式の Image Builder で設定(`files/` と uci-defaults)を入れて組む。管理画面(LuCI)は入れない。秘密も平文で入るので、sops はビルドのときに解き、**できたイメージは公開しない**。設定だけの変更は Ansible(`community.openwrt`)で差分を見てから当てる。版を上げるときは sysupgrade を使わず、VM のディスクごと替える(戻すときは前のディスクにする)。

### 配線

- ONU → HGW
- HGW の LAN4(10Gbps はこの 1 口だけ)→ Cat6A → 10GBASE-T の SFP+ モジュール → ルーター PC
- ルーター PC → DAC → Z440(SFP+ の NIC を足す)

## なぜこの形か

| 選ばなかった形 | 理由 |
| --- | --- |
| HGW を外して ONU の直下に置く | ひかり電話を HGW なしで受ける仕組みと、別のアクセスポイントが要る。レンタル代より手間が大きい |
| OpenWrt の下に LAN を分ける | 動いた記事がある形。HGW の Wi-Fi が OpenWrt の外になるので、アクセスポイントが要る。1 つのネットワークで動かなければこれにする |
| ルーターの OS を PC に直接入れる | ほかのアプリもその中で動かすことになる。ルーター専用の PC にするなら、このほうが単純 |
| ルーターを KubeVirt で動かす | 起動に k8s の API・Cilium・ストレージが要る。Z440 が落ちている間に再起動すると、ネットが戻らない。NIC を丸ごと渡せるのは利点 |
| ルーターを Pod で動かす | ホストの NIC・経路・nftables を直に書き換え、Talos と Cilium にぶつかる |
| koukan をルーターの VM の中で動かす | ルーターを更新すると電話も止まる。chart と sops と cert-manager が使えない |
| koukan を Talos Containers で動かす | 証明書を渡す仕組みを自分で作る。ヘルスチェックに落ちても再起動しない |
| PC に Wi-Fi カードを差して親機にする | Talos 1.15 はカードを VM に渡せない。市販のカードの多く(MT7925 など)は子機用で、親機にすると同時に 1 つの帯域しか使えない |

### OpenWrt と VyOS

| | OpenWrt | VyOS |
| --- | --- | --- |
| 無料の安定版 | ある | 安定の保証なしの rolling と、不定期の Stream だけ(LTS のイメージは契約者など) |
| 無人で作り直す | 公式の Image Builder | rolling に cloud-init が入っていない。イメージを自分で組む |
| 固定 IP(IPIP)と 10Gbps の回線 | XG-100NE の下で動かした記事がある | そのまま使える例が見つからない |
| メモリ | 128 MB 以上が目安 | 最低 4 GB |
| 設定の管理 | Ansible で差分。時間内に確定しないと戻る | 1 つのファイルで差分が見やすい。時間内に確定しないと戻る |
| 更新の失敗から戻す | 仕組みが無い(ディスクごと替える) | 前の版が残る |
| サポート | 新しい系列が出ると前の系列は終わる(年 1 回ほどの大きな更新が要る) | rolling を追い続ける |

無料の安定版があり、イメージを git から組めるので OpenWrt にする。

## 止まるもの

下の「順番」が全部済んだときの表。

| 起きること | ネット | 電話 |
| --- | --- | --- |
| HGW の更新・再起動 | 止まる | 止まる |
| PC の Talos の更新・再起動 | 止まる(IPv4・DHCP・AdGuard Home。Z440 も LAN から切れる) | koukan は止まる。HGW に直接つないだ電話機は使える |
| OpenWrt の更新 | IPv4 が止まる | 家の中のスマホの通話は続く(koukan と HGW は LAN で直接話す)。外にいるスマホとの通話は切れる |
| Z440 が落ちる | 止まらない | 動いているものは続く。その間に PC を再起動すると、Z440 が戻るまで起動しない |

PC が壊れたら、HGW の IPv4 と DHCP を入れ直せばネットは戻る。Z440 は LAN ケーブルで HGW につなぎ直す。

## 決まっていないこと

- **固定 IP のつなぎ方:** トンネルの相手の IPv6 アドレスなどは開通の書類で確かめる。IPv6 アドレスが変わったときに知らせる仕組み(アップデートサーバー)が要るかも見る
- **HGW の設定:** 「IPv4 の一時停止」が HGW の再起動のあとも残るか確かめる
- **1 つのネットワークで動くか:** 記事はどれも OpenWrt などの下に LAN を分けている。NIC 1 つでトンネルと LAN を兼ねる形は、自分で確かめる
- **外からの転送:** トンネルの通信(IPv6 の上の IPIP、プロトコル 4)が HGW の IPv6 のファイアウォールに止められないか、外から始まる通信も届くか確かめる
- **IPv6 の DNS:** HGW が自分を DNS として配ると、AdGuard Home を通らない。配る DNS を変えられるか確かめる
- **切断:** 10Gbps の回線で約 8 時間ごとに 10 秒ほど切れる報告がある([openwrt#13454](https://github.com/openwrt/openwrt/issues/13454)。open)。DHCPv6 でアドレスの範囲をもらう形の話で、HGW の下では当たらない見込み。24 時間以上つないで確かめる
- **速さ:** Talos 1.15 は NIC を VM に丸ごと渡せない(1.16 の予定)。仮想 NIC と IPIP トンネルでどこまで出るか測る
- **Wi-Fi:** HGW は Wi-Fi 6 で、6GHz は無い見込み。足りなければアクセスポイントを LAN に足す
- **機種:** 10Gbps の NIC が 2 つ以上。OS が固まったときのために、画面と電源を外から操作する手段も決める

## 順番

1. HGW だけで始める。Wi-Fi は HGW にあり、固定 IP も HGW で受けられる見込み。固定 IP のままポートの転送が使えるかも確かめる。DHCP は AdGuard Home のままにし、HGW の DHCP は切る。**これで足りるなら、2 から先はやらない**
2. 中古の PC を買って LAN に置き、OpenWrt の VM を git だけで作り直せるか、上のことを試す。トンネルを試す間は HGW の IPv4 を止める
3. クラスタのワーカーにし、koukan・AdGuard Home などを移す。DHCP を OpenWrt へ移すときは、範囲と予約(`deploy/adguardhome/static-leases.sops.yaml`。MAC は公開しないので sops のまま渡す)、配る DNS(IPv6 の分も。[router.md](router.md))も写す

## 元にした文書(2026-12-29)

- [Talos Hypervisor の正式版](https://www.siderolabs.com/blog/talos-hypervisor-is-generally-available)、[VirtualMachineConfig](https://docs.siderolabs.com/talos/v1.15/reference/configuration/hypervisor/virtualmachineconfig)、[1.15 のリリースノート](https://github.com/siderolabs/talos/releases/tag/v1.15.0)
- XG-100NE の[仕様](https://flets.com/flets-hikari/cross/router.html)、[機能の一覧](https://web116.jp/shop/hikari_r/guide/xg_100ne/1-r/m01_m8.html)、下に[OpenWrt を置いた例](https://qiita.com/katori_m/items/92fd87ea8206d4ec6bb7)と[ヤマハのルーターを置いた例](https://www.rocomotion.net/xg100ne-and-rtx1300/)
- OpenWrt の[ipip6](https://github.com/openwrt/openwrt/blob/v25.12.7/package/network/ipv6/ds-lite/files/dslite.sh)、[サポートの決まり](https://lists.openwrt.org/pipermail/openwrt-announce/2026-December.txt)、[10Gbps と固定 IP の設定の例](https://y2tech.net/blog/inet/building-a-10g-speed-router-with-bananapi-r4-and-openwrt-part-2-2-11122/)
- VyOS の[配布](https://vyos.net/get/)、[トンネル](https://docs.vyos.io/en/rolling/configuration/interfaces/tunnel.html)、[インストール](https://docs.vyos.io/en/rolling/installation/install.html)、[cloud-init (1.5)](https://docs.vyos.io/en/1.5/automation/cloud-init.html)
