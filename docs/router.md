# 家のルーター

ルーターには API が無いので、設定はここに書いて持つ(IaC にはできない)。**ルーターの設定を変えたら、ここも直す。**

## 機器(2026-12-17 から)

| 項目 | 値 |
| --- | --- |
| 機種 | 楽天 WiFi Pocket 5G(クレードルの有線か USB でノードにつなぐ。[move-2026-12.md](move-2026-12.md)) |
| 管理画面 | `http://10.0.0.1/` |
| 回線 | 楽天モバイル。**CGNAT で受けの口が無い**ので、外からは中継 VM で受ける(下の「受けの口が無い回線のとき」) |
| IPv6 | 使わない(ノードは lan0 で RA を受けない。bootstrap/talos.sops.yaml の sysctls) |

旧居の au ひかり(BL1500HM。DMZ と IPv6 ホスト公開をノードへ向けていた)と J:COM(HGJ310V4)は 2026-12 から使わない。

## LAN

`10.0.0.0/24`。ノードは静的(`bootstrap/talos.sops.yaml`。DHCP は使わない)。

| 住所 | 何 |
| --- | --- |
| `10.0.0.1` | ルーター |
| `10.0.0.2` | 作業用 PC(OD00。AdGuard の DHCP の予約。リースは 7 日) |
| `10.0.0.3` | Z440 の AMT(MEBx で静的に設定する。ROADMAP.md「AMT」) |
| `10.0.0.4` | Z440(ノード `main`。ブリッジ `lan0` = `nic0` + USB の `upl0`) |
| `10.0.0.20` | プリンター(AdGuard の DHCP の予約) |
| `10.0.0.100`〜`.249` | DHCP。AdGuard Home が配る(ルーターの DHCP は切る。切る前の確かめ方は move-2026-12.md) |

DNS は DHCP で AdGuard Home(`10.0.0.4`)を配る。固定の住所は AdGuard の DHCP の予約で持つ。ノードが長く止まるときは、OD00(7 日のリースで `.2` を持ち続ける)から Pocket の画面でルーターの DHCP を有効に戻す。

## 外からの転送

**今は中継 VM の DNAT で受ける**([relay.md](relay.md)。ルーターには転送の設定が無い)。固定の回線に戻したら、ルーターの DMZ(か転送)をノード `10.0.0.4` に向ける。
その場合、ノードで受けているものは全部外に出る。DMZ の向け先を変えると、下の全部と AdGuard の split-horizon が一斉に外れる(decisions.md「LoadBalancer をどう置き換えるか」)。

ノードで受けているもの(hostPort。増やすと、それも外に出る):

| ポート | 何 | 外から要るか |
| --- | --- | --- |
| 80 TCP | HTTPS への転送だけ | 要る |
| 443 TCP | Gateway `doany`(全部の Web。LAN・NetBird の端末・Cloudflare Tunnel) | 要らない。ホストの防火壁で止めている |
| 4443 TCP | Gateway `doany-direct`(直接つなぐ名前だけ) | 要る。外の 443 をここへ転送する |
| 53 UDP・TCP | AdGuard Home(平文の DNS) | 要らない。ホストの防火壁で止めている(下の「53 番は外に出さない」) |
| 853 TCP | AdGuard Home(DoT) | 要る |
| 8443 TCP・8443-8446 UDP | LiveKit(Matrix の通話。deploy/matrix/README.md) | 要る |
| 51820 UDP | NetBird の routing peer(WireGuard) | 要る |
| 3129 TCP | 3proxy の TLS 口(deploy/3proxy/) | 外から使うなら要る |
| 6443 TCP | Kubernetes の API(`ks.doany.io:6443`。recovery/README.md) | 要る(認証つき) |

**ノード自身が受けるもの(Talos の API 50000・trustd 50001・etcd・kubelet 10250・Cilium の 4240 / 4244 / 9963 / 9964 など)は、
ノードの受信の防火壁で外から止めている**(Cilium の Host Firewall。規則は `deploy/cluster/host-firewall.yaml`。
2026-10-31 に足すまでは DMZ と IPv6 ホスト公開で外から全部届いていた)。既定は捨て、外から通すのは上の表のポートだけ
(TCP 80・853・3129・4443・6443・8443、UDP 8443-8446・51820)、内側のアドレス(LAN と Pod・Service の 10/8・NetBird の 100.64/10・
fc00::/7・fe80::/10)からは全部。効くのはノード宛てだけで、hostPort(53・853・8443-8446・3129・51820)は Cilium が Pod へ転送するので
通らない(なので 53 番は下の Cilium のポリシーで止めている)。表にポートを足すときは `deploy/cluster/host-firewall.yaml` にも足す。
Talos の防火壁(`NetworkDefaultActionConfig`)は使わない(Pod からノードの IP の Gateway を捨てる。`bootstrap/talos.md`)。
家の LAN の IPv6 の GUA はプライベートに入れていないので、LAN からノードの管理の口へは IPv4 で繋ぐ。

## 家の IP の名前

**家の IP を持つのは `home.doany.io`(proxied ではない。cloudflare-ddns が書く)。** 直接つなぐ名前(ExternalDNS の CNAME・`ks`・`px`・`*.s`)は
ここへ CNAME で向ける。apex と `*.doany.io` は Cloudflare を通す CNAME(pulumi/dns.ts)。apex から分けたのは、apex を
別の入口に向け替えても直接つなぐ名前が家の IP を引けるようにするため(2026-12 に Cloudflare Tunnel を一時使った)。`h` は headlamp が使っているので `home`。

apex の A / AAAA(cloudflare-ddns)から移す順番(2026-12)。cloudflare-ddns は外した名前のレコードを消さず、
Cloudflare は A / AAAA のある名前に CNAME を置けないので、途中で 1 回だけ手で消す。

1. cloudflare-ddns が `home.doany.io` も書く。確かめる: `nslookup -type=AAAA home.doany.io 1.1.1.1` がノードのアドレス
2. 向け先を `home.doany.io` に替え(dns.ts のワイルドカード・`ks`・`px`・`*.s` と Gateway の注釈)、cloudflare-ddns から apex を外す。
   確かめる: Argo CD の同期のあと `nslookup -type=CNAME fj.doany.io 1.1.1.1` が `home.doany.io`(ExternalDNS が書き換える)
3. **手で** Cloudflare の DNS の画面で apex(`doany.io`)の A / AAAA を消す。ここから 4 の `pulumi up` が終わるまで apex(コーポレートサイト・Matrix の `.well-known`)が引けない
4. すぐに apex の CNAME(dns.ts)の PR をマージする

## 受けの口が無い回線のとき(中継 VM)

受けの口が無い回線(2026-12-17 からの楽天モバイルの CGNAT など)では、`home.doany.io` を Azure の中継 VM の公開 IP に向け、
VM から WireGuard で家へ渡す([relay.md](relay.md))。apex と `*.doany.io` は Cloudflare を通したまま `home.doany.io` を指すので、
Web も直接つなぐ名前も同じ VM の口から来る。固定の回線が来たら `home.doany.io` を家の IP(cloudflare-ddns)に戻すだけ。

- 2026-12 には一時 Cloudflare Tunnel(cloudflared)で Web だけを受けていたが、直接つなぐ名前が受けられず、中継 VM に寄せてやめた
  (relay.md「Web も VM で受ける」)
- 無料プランの上限は Cloudflare を通す名前に効く(本文 100MB・応答 100 秒)
- CGNAT の回線では cloudflare-ddns が IPv4 を書くと、CGNAT の共有のアドレス(か内側のアドレス)になり家に届かない。`ip4Provider: none` のままにする

## 新しい場所の DHCP(AdGuard Home)

2026-12-17 からの場所(楽天 WiFi Pocket 5G)では、**LAN の DHCP は AdGuard Home が配り、ルーターの DHCP は切る**
(ルーターの DHCP は DNS を選べず、AdGuard の書き換えが効かないため)。設定は deploy/adguardhome/deployment.yaml の `dhcp`。

| 項目 | 値 |
| --- | --- |
| LAN | `10.0.0.0/24`、ルーター `10.0.0.1`、ノード `10.0.0.4`(ブリッジ lan0、静的) |
| 配る範囲 | `10.0.0.100`〜`10.0.0.249`、リース 7 日 |
| 固定のアドレス | **端末では設定せず、AdGuard の DHCP の予約で持つ**(`.2`〜`.99`)。作業用 PC `10.0.0.2`、プリンター `10.0.0.20`。MAC は公開しないので deploy/adguardhome/static-leases.sops.yaml(`tools/t sops edit` で直す。書き方はファイルの頭) |
| 例外(機器の側で静的) | ノード `10.0.0.4`(DHCP を配る本人。Talos)、AMT `10.0.0.3`(MEBx。ノードの OS と同じ NIC・同じ MAC なので、予約するとノードと取り合う) |
| 配る DNS | `10.0.0.4` だけ(公開の DNS を並べると、書き換えが効かず Cloudflare に回る端末が出る) |
| 書き換え | LAN と NetBird の端末からの問い合わせだけ、`doany.io` と `*.doany.io` の A を `10.0.0.4`(ノードの Gateway)、AAAA と HTTPS(ECH)は空(中継 VM から来る外の DoT・DoH の客は書き換えない)。例外は `home`・`nb`・`nb.origin`・`autodiscover`・`sn`・`sn.origin`(deployment.yaml の `user_rules`) |

- 当てる順: ルーターの LAN を `10.0.0.1/24` にする → ノードが新しい場所で動く → AdGuard の PR をマージ → 管理画面の DHCP に予約(`10.0.0.2`)が出ているのを見る(無ければ Secret ができる前に起動したので `tools/t --admin kubectl -n adguardhome rollout restart deploy/adguardhome`)→ 端末が AdGuard からリースをもらえたのを見る → ルーターの DHCP を切る
- 配る口はブリッジ `lan0`(USB の `upl0` と内蔵の口 `nic0`)。Pocket を USB でつないでいるとき、`nic0` に挿した PC もこの LAN に入る
- ルーターと AdGuard が同じ範囲を配る間(切り替えと下の戻し方)は、払い出しが重なりうる。AdGuard は配る前に ping で使われていないか見る(`icmp_timeout_msec`)が、短く済ませる
- **IPv6 の DNS はルーター(`fd3c:81be:3dcb::1`)のまま。** Pocket は RA と DHCPv6 で自分を DNS に載せ、端末(Windows は IPv6 を先に使う)はそちらに聞く。
  そこでルーターの dnsmasq の問い合わせ先を AdGuard にしてある(2026-12-17。画面に項目が無いので、下をログイン中の画面の開発者ツールで流す)。
  ノードが止まると `1.1.1.1` に落ち、IPv6 で引く端末だけ `doany.io` が外の住所になる(止まっている間だけの劣化で、意図したもの)。
  AdGuard には送り元 `10.0.0.1` でまとめて届くので、書き換えは効くが、クエリログでは端末を見分けられない。レート制限は `ratelimit_whitelist` で外してある。
  Pocket の初期化やファームの更新で消えたら入れ直す
  <details><summary>入れ直し(list は配列で渡す。<code>rebind_domain</code> が無いと dnsmasq が <code>10.0.0.4</code> の答えを捨てる)</summary>

  ```js
  const call = (o, m, p) => fetch('/cgi-bin/luci/admin/ubus', { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'call', params: ['00000000000000000000000000000000', o, m, p] }) }).then(r => r.json());
  const sec = Object.keys((await call('uci', 'get', { config: 'dhcp', type: 'dnsmasq' })).result[1].values)[0];
  await call('uci', 'set', { config: 'dhcp', section: sec, values: { server: ['10.0.0.4', '1.1.1.1'], strictorder: '1', noresolv: '1', rebind_domain: ['doany.io'] } });
  await call('uci', 'apply', { rollback: true, timeout: 60 });
  // IPv6 の DNS(fd3c:81be:3dcb::1)で doany.io が 10.0.0.4 になるのを見てから 60 秒以内に
  await call('uci', 'confirm', {});
  ```
  </details>

**ノードが長く止まるとき。** 配る DNS が `10.0.0.4` だけなので、ノードが止まると IPv4 の名前解決が止まり(IPv6 はルーターから `1.1.1.1` に落ちる)、新しくつないだ端末は IP ももらえない。
作業用 PC はリース(7 日)が残るので `10.0.0.2` のままルーターの画面に届く:

1. 作業用 PC からルーターの画面 `https://10.0.0.1/` →「LAN設定」→「DHCPサーバー」で DHCP を有効にし、範囲を `10.0.0.100`〜`10.0.0.249` にする
2. ほかの端末は Wi-Fi をつなぎ直す(AdGuard のリースのままだと DNS が `10.0.0.4` のまま)
3. AdGuard が戻ったら、ルーターの DHCP をまた切り、端末をつなぎ直す(両方が配ると、どちらの DNS になるかが端末ごとにばらつく)

PC のリースまで切れていたら、PC の Wi-Fi を一時的に静的(`10.0.0.2/24`、ゲートウェイ `10.0.0.1`)にしてから 1 をする。
PC の Wi-Fi は「ランダムなハードウェア アドレス」を切っておく(MAC が変わると予約に当たらない)。

## 53 番は外に出さない

DMZ(固定の回線のとき)や中継 VM では 53 番も届きうるが、プライベートのアドレス(家の LAN・NetBird)以外からの 53 番を
ホストの防火壁で捨てている(deploy/cluster/host-firewall.yaml。2026-12-17 から AdGuard はノードの網で待つ)。外から使う DoT(853)と DoH は絞らない。
以前は開けていたが、2026-10-31 に、送信元を偽装した増幅攻撃の踏み台として 1 日 90 万件使われていたので閉じた。
AdGuard の `allowed_clients` で絞らないのは、DoT・DoH にも効いて外の端末が使えなくなるため。

## 作り直す・機種を替えるとき

1. LAN を `10.0.0.0/24`、ルーターを `10.0.0.1` にする(上の「LAN」の割り当てに被らないこと)
2. ルーターの DHCP は、AdGuard Home の DHCP が配れるのを確かめてから切る
3. 受けの口がある回線なら DMZ(か転送)を `10.0.0.4` に向け、ヘアピン NAT を有効にする(下)
4. 外から確かめる: `https://doany.io`、Element の通話、NetBird の接続

## ヘアピン NAT(NAT ループバック。受けの口がある回線のとき)

**有効にしておくこと。** 家の中の端末も、LiveKit や NetBird が STUN で調べた外の IP に向けて送る。
無効だと家の中からだけ通話がつながらない(deploy/matrix/README.md「ルーターの転送」)。
Web も、AdGuard を使う端末(端末側で指定したもの・NetBird の端末)は split-horizon でノードの住所を引くのでヘアピンに頼らないが、ルーターの DNS のままの端末は外の IP を引くので、**Web もヘアピン頼み**。

