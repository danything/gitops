# 家のルーター

ルーターには API が無いので、設定はここに書いて持つ(IaC にはできない)。**ルーターの設定を変えたら、ここも直す。**

値は 2026-10-07 に管理画面(クイック設定Web)とノードで読んだもの。

## 機器

| 項目 | 値 |
| --- | --- |
| 機種 | au ひかりのホームゲートウェイ **BL1500HM**(KDDI) |
| 管理画面 | `http://10.0.0.1/`(クイック設定Web。ログインが要る) |
| 回線 | au ひかり(接続はホームゲートウェイが持つ。IPv6 はネイティブで RA が来る) |
| 外向きの IPv4 | 固定ではない。cloudflare-ddns が追従させる(deploy/cloudflare-ddns/。下の「家の IP の名前」) |
| IPv6 | プレフィックス `240f:6d:842b:1::/64`(RA で配られる。**変わりうる**ので、どこにも固定で書かない) |
| IPv6 の受信 | 「IPv6ホスト公開」の既定は**「遮断」**で、**ノードだけをエントリで公開**(MAC `e6:2c:1b:1a:a0:39`、IPv6 すべて、ポート any。下の「IPv6 はノードだけを公開する」)。IPv6 パケットフィルターは有効で、WAN 側の規則は 0 件 |

## LAN

| 項目 | 値 |
| --- | --- |
| LAN | `10.0.0.0/24`、ルーターは `10.0.0.1` |
| ノード `main` | `10.0.0.2`(bond0)、`240f:6d:842b:1::2`。**ノード側の静的設定**(`bootstrap/talos.sops.yaml`。DHCP は使わない。既定経路は `10.0.0.1`、IPv6 は RA を受ける) |
| 別の LAN | `10.10.0.0/24`(ゲートウェイ `10.10.0.1`)。ノードの eno4 が `10.10.0.4`(静的。既定経路には使わない) |
| DHCP | ルーターが配る。`10.0.0.10` から 128 個、リース 24 時間。固定割り当て・除外は 0 件。DHCPv6 のアドレス割り当ては自動 |
| DNS | **ルーターの DHCP には DNS の欄が無い**(配るのはルーター自身の `10.0.0.1`)。AdGuard Home を使うのは、端末側で指定したものと、NetBird の端末(NetBird の DNS 設定で AdGuard を引く。pulumi/netbird.ts) |

## 外からの転送

**DMZ(すべての受信)をノード `10.0.0.2` に向けている**(「DMZホスト設定」。ポートマッピングは 0 件)。個別のポート転送ではないので、ノードで受けているものは全部外に出る。
DMZ の向け先を変えると、下の全部と AdGuard の split-horizon が一斉に外れる(decisions.md「LoadBalancer をどう置き換えるか」)。

ノードで受けているもの(hostPort。増やすと、それも外に出る):

| ポート | 何 | 外から要るか |
| --- | --- | --- |
| 80 / 443 TCP | Gateway(全部の Web) | 要る |
| 53 UDP・TCP | AdGuard Home(平文の DNS) | 要らない。Pod の手前で止めている(下の「53 番は外に出さない」) |
| 853 TCP | AdGuard Home(DoT) | 要る |
| 8443 TCP・8443-8446 UDP | LiveKit(Matrix の通話。deploy/matrix/README.md) | 要る |
| 51820 UDP | NetBird の routing peer(WireGuard) | 要る |
| 3129 TCP | 3proxy の TLS 口(deploy/3proxy/) | 外から使うなら要る |
| 6443 TCP | Kubernetes の API(`ks.doany.io:6443`。recovery/README.md) | 要る(認証つき) |

**ノード自身が受けるもの(Talos の API 50000・trustd 50001・etcd・kubelet 10250・Cilium の 4240 / 4244 / 9963 / 9964 など)は、
ノードの受信の防火壁で外から止めている**(Cilium の Host Firewall。規則は `deploy/cluster/host-firewall.yaml`。
2026-10-31 に足すまでは DMZ と IPv6 ホスト公開で外から全部届いていた)。既定は捨て、外から通すのは上の表のポートだけ
(TCP 80・443・853・3129・6443・8443、UDP 8443-8446・51820)、内側のアドレス(LAN と Pod・Service の 10/8・NetBird の 100.64/10・
fc00::/7・fe80::/10)からは全部。効くのはノード宛てだけで、hostPort(53・853・8443-8446・3129・51820)は Cilium が Pod へ転送するので
通らない(なので 53 番は下の Cilium のポリシーで止めている)。表にポートを足すときは `deploy/cluster/host-firewall.yaml` にも足す。
Talos の防火壁(`NetworkDefaultActionConfig`)は使わない(Pod からノードの IP の Gateway を捨てる。`bootstrap/talos.md`)。
家の LAN の IPv6 の GUA はプライベートに入れていないので、LAN からノードの管理の口へは IPv4 で繋ぐ。

## 家の IP の名前

**家の IP を持つのは `home.doany.io`(proxied ではない。cloudflare-ddns が書く)。** 直接つなぐ名前(ExternalDNS の CNAME・`ks`・`px`・`*.s`)は
ここへ CNAME で向ける。apex と `*.doany.io` は Cloudflare を通す CNAME(pulumi/dns.ts)。apex から分けたのは、apex を
Cloudflare Tunnel に向け替えても直接つなぐ名前が家の IP を引けるようにするため。`h` は headlamp が使っているので `home`。

apex の A / AAAA(cloudflare-ddns)から移す順番(2026-12)。cloudflare-ddns は外した名前のレコードを消さず、
Cloudflare は A / AAAA のある名前に CNAME を置けないので、途中で 1 回だけ手で消す。

1. cloudflare-ddns が `home.doany.io` も書く。確かめる: `nslookup -type=AAAA home.doany.io 1.1.1.1` がノードのアドレス
2. 向け先を `home.doany.io` に替え(dns.ts のワイルドカード・`ks`・`px`・`*.s` と Gateway の注釈)、cloudflare-ddns から apex を外す。
   確かめる: Argo CD の同期のあと `nslookup -type=CNAME fj.doany.io 1.1.1.1` が `home.doany.io`(ExternalDNS が書き換える)
3. **手で** Cloudflare の DNS の画面で apex(`doany.io`)の A / AAAA を消す。ここから 4 の `pulumi up` が終わるまで apex(コーポレートサイト・Matrix の `.well-known`)が引けない
4. すぐに apex の CNAME(dns.ts)の PR をマージする

## 入口を切り替える(Cloudflare Tunnel)

受けの口が無い回線(楽天モバイルの CGNAT など)では、apex と `*.doany.io` を Cloudflare Tunnel で受ける。
トンネルは pulumi/tunnel.ts、コネクタは deploy/cloudflared/(Gateway の Service へ SNI を Host に合わせて渡す)。

使い始め(1 回だけ):

1. Pulumi の API トークンに Cloudflare Tunnel の権限を足す(pulumi/README.md「鍵と state」)。tunnel.ts をマージするとトンネルができる
2. Cloudflare の画面(Networking → Tunnels → `doany`)でトークンを見て、`tools/t.ps1 sops edit deploy/cloudflared/secrets.sops.yaml` で入れる。
   画面でコネクタが 2 つ Healthy になるのを確かめる(2026-12-09 に済み)

**切り替えは [pulumi/Pulumi.prod.yaml](../pulumi/Pulumi.prod.yaml) の `doany-cloudflare:ingress` の 1 行**(`tunnel` / `direct`、無ければ `direct`)。
PR の preview で apex と `*.doany.io` の CNAME の行き先だけが変わるのを見て、マージする。戻すとき(固定の回線が来たら)は `direct` にする。
cloudflared は `direct` の間も動かしておいてよい(DNS が向いていなければ何も来ない)。

- **トンネルを通るのは apex と 1 段の `*.doany.io` のうち Cloudflare を通すものだけ。** 直接つなぐ名前(`nb`・`ah`・`fj`・`lk`・`dp`・`ks`・`px`・`*.s`)は
  `tunnel` でも `home.doany.io` に直接来るので、**回線が IPv6 で受けられる間しか使えない**。受けの口が無い間は Azure の中継 VM で受ける([relay.md](relay.md))
- 無料プランの上限はトンネルでも同じ(本文 100MB・応答 100 秒)
- CGNAT の回線では cloudflare-ddns が IPv4 を書くと、CGNAT の共有のアドレス(か内側のアドレス)になり家に届かない。`ip4Provider: none` のままにする

## 53 番は外に出さない

DMZ では 53 番も外に届くが、AdGuard Home の Pod の手前で、プライベートのアドレス(家の LAN・NetBird)以外からの 53 番を
Cilium のポリシーで捨てている(deploy/adguardhome/network-policy.yaml)。外から使う DoT(853)と DoH は絞らない。
以前は開けていたが、2026-10-31 に、送信元を偽装した増幅攻撃の踏み台として 1 日 90 万件使われていたので閉じた。
AdGuard の `allowed_clients` で絞らないのは、DoT・DoH にも効いて外の端末が使えなくなるため。

## IPv6 はノードだけを公開する

「IPv6ホスト公開設定」の既定を「遮断」にし、ノード `main` だけをエントリで公開している(既定の「公開」だと LAN の全端末に外から IPv6 で直接届く)。

- **エントリは MAC アドレスで指す**(bond0 の `e6:2c:1b:1a:a0:39`。`talosctl -n 10.0.0.2 get links bond0` で見る。ルーターの「接続端末 情報画面」にも同じ値が出る)。IPv6 アドレスで指すと、RA のプレフィックスが変わったときに外れる
- **この MAC はノードの設定で固定している**(`bootstrap/talos.sops.yaml` の `BondConfig` の `hardwareAddr`)。固定しないと bond は先頭のメンバーの MAC を引き継ぎ、
  再起動で変わってエントリが外れる。NIC を替えても Z440 に移しても、この値は変わらない
- **公開する AAAA は静的な `::2`。** cloudflare-ddns の `local.iface.stable:bond0` は一時アドレス以外から選ぶので、SLAAC のアドレスがあると
  そちらを書いてしまう。`bond0` は `autoconf=0`(bootstrap/talos.sops.yaml)で SLAAC を付けない
- 公開の中身は DMZ と同じ(IPv6 すべて・ポート any)。ノードで受けているものは IPv6 でも外に出る(ノードの管理の口は IPv4 と同じくノードの防火壁が止める。上の「外からの転送」)
- `fj` / `nb` / `m` / `ks` / `lk` などの AAAA はノード(`240f:6d:842b:1::2`)を指すので、**このエントリを消すと IPv6 の利用者から直接つなぐアプリが見えなくなる**
- 確かめ方: 別の回線の IPv6 から名前で開く(アドレス直打ちは SNI が無く Gateway が切る)。J:COM 側の PC から
  `curl -6 -so /dev/null -w "%{http_code} %{remote_ip}\n" https://fj.doany.io/` で `200 240f:6d:842b:1::2`
- ノードの設定で bond0 の MAC を変えたら、エントリも直す

## ヘアピン NAT(NAT ループバック)

**有効にしておくこと。** 家の中の端末も、LiveKit や NetBird が STUN で調べた外の IP に向けて送る。
無効だと家の中からだけ通話がつながらない(deploy/matrix/README.md「ルーターの転送」)。
Web も、AdGuard を使う端末(端末側で指定したもの・NetBird の端末)は split-horizon で `10.0.0.2` を引くのでヘアピンに頼らないが、ルーターの DNS のままの端末は外の IP を引くので、**Web もヘアピン頼み**。

## 作り直す・機種を替えるとき

1. LAN を `10.0.0.0/24`、ルーターを `10.0.0.1` にする。DHCP の範囲は `10.0.0.10` から(ノードの `.2` に被らないこと)
2. ノードを `10.0.0.2` にする
3. DMZ を `10.0.0.2` に向ける
4. ヘアピン NAT を有効にする
5. IPv6 ホスト公開の既定を「遮断」にし、ノードの MAC だけをエントリで公開する(上の「IPv6 はノードだけを公開する」)
6. 外から確かめる: `https://doany.io`、Element の通話、NetBird の接続

## 10.10 側(JCOM)のルーター

`10.10.0.0/24` は別の回線(J:COM)。分かっていること(2026-10-11):

| | |
| --- | --- |
| 機種 | HUMAX **HGJ310V4**(ケーブルモデム一体。Plume / OpenSync で管理される機種) |
| 設定 | Web の画面(`http://10.10.0.1`)は見るだけ。IP の予約やポート転送は **J:COM のアプリ**から(「設定 → ネットワーク → IP 予約」で端末を選び、その中で転送を足す)。静的ルートの設定は無い |
| IP | **固定 IP の契約**(IPv4 `61.21.173.41`、IPv6 プレフィックス `2405:1201:5201:3a00::/64`)。ルーターの画面の「WAN タイプ: 動的 IP」は契約に関係なくこう出る |
| IPv6 | **外からの接続を何も止めない。** au 側の `main` から、この LAN の PC の IPv6 に TCP でつながった。守っているのは各機器のファイアウォールだけ |
| Guard | アプリの「Remote Access Protection」は無効にしておく(有効だと、転送したポートも許可するまで止まる) |

**アプリで 10.10.0.2(OD00)を予約し、TCP 80 / 443 をそこへ転送している。** 2026-12 まで OD00 で動かしていた
mado(`md.doany.io`)のため。mado はクラスタに移した([../deploy/mado/README.md](../deploy/mado/README.md))ので、
今はどの名前もここに向いていない(OD00 の Windows のサービスを片付けるときに転送も外す)。
**2026-12-09 の時点で予約が効いておらず、OD00 は DHCP の 10.10.0.196 になっている**(10.10.0.2 には誰もいない)。
予約を今の NIC に付け直すまで、mado の OD00 の先は 10.10.0.196 にしてある([../deploy/mado/README.md](../deploy/mado/README.md)「つなぐ先」)。
`*.s.doany.io` の中継先(`deploy/auth/sub-backend.yaml` の 10.10.0.2)も同じく届かない。
