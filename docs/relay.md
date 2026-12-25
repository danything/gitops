# 家の入口の中継 VM(Azure)

2026-12-17 から家の回線が楽天モバイル(CGNAT)になり、外から家へは IPv4 も IPv6 も届かなくなる。
Web(apex と 1 段の proxied な名前)は一時 Cloudflare Tunnel で受けたが、
**直接つなぐ名前(`nb`・`ah`・`fj`・`lk`・`dp`・`*.s` など、`home.doany.io` への CNAME)は届かない。**
NetBird の管理サーバー(nb)もクラスタの中なので VPN も止まる。これを Azure の小さな VM で受けて家へ渡す。
Web も Cloudflare を通したまま同じ VM で受け、Cloudflare Tunnel はやめる(下の「Web も VM で受ける」)。
ノードを新しい場所へ移す手順(クレードルの有線か USB か)は [move-2026-12.md](move-2026-12.md)。

```
客 ── VM の公開 IP(v4 / v6、静的)── nftables: DNAT + SNAT ── WireGuard(家から張る。keepalive 25 秒)── ノード main の wg0
```

| | どこ |
| --- | --- |
| VM・NSG・公開 IP・cloud-init | [pulumi/azure.ts](../pulumi/azure.ts)(`doany-cloudflare:relay`) |
| `home.doany.io` の A / AAAA | [pulumi/dns.ts](../pulumi/dns.ts)(`doany-cloudflare:home`。既定は cloudflare-ddns のまま) |
| 家の側の WireGuard | [bootstrap/talos.sops.yaml](../bootstrap/talos.sops.yaml) の `WireguardConfig` |
| LiveKit の候補の IP | [deploy/matrix/livekit.yaml](../deploy/matrix/livekit.yaml) の `node_ip` |
| OS(Azure Linux 4 にした理由・自動更新) | [relay-os.md](relay-os.md) |

- **NetBird はこのトンネルに使わない。** NetBird がこの入口に頼るので、互いに頼り合う形になる
- 外に出すのは TCP 443(Gateway)・853(DoT)・8443(LiveKit)と UDP 443・853・8443-8446(LiveKit)。**3129(3proxy)と 6443(`ks`)は出さない**
  ので、`px` と `ks` は外からは使えない(NetBird の中から使う)。NetBird の routing peer の 51820 も出さない(P2P にならず relay に落ちる)
- **送り元は VM で SNAT する。** 家からは全部 `198.18.0.1` / `2001:2::1` から来たように見える(AdGuard のクライアント別の集計・
  LiveKit のログの客の IP も)。送り元を保つのは後回し
- wg のアドレス(`198.18.0.0/30`・`2001:2::/64`。ベンチマーク用でインターネットに経路が無い)は、host-firewall が内側と見なす
  10/8・100.64/10・fc00::/7 と、AdGuard が 53 番を通す 172.16/12・192.168/16 の外。SNAT 中に外の通信が内側扱いにならないため

## Web も VM で受ける

持ち主の判断(2026-12-10)で **Cloudflare Tunnel はやめる**。apex と 1 段の proxied な名前も VM の 443 で受け、cloudflared を外す。
DNS は今の `ingress: direct`(apex と `*.doany.io` を proxied の CNAME で `home.doany.io` へ)に戻すだけで、
`home.doany.io` が VM を指していれば Cloudflare は VM へ取りに来る。**新しい仕組みは要らない。**

| | A. proxied のまま(採る) | B. DNS だけ(grey cloud) |
| --- | --- | --- |
| DDoS・CDN のキャッシュ・ボット対策 | 残る | 無くなる |
| VM から外への転送量 | キャッシュに当たった分は減る | 全部 VM から出る(100 GB を超えた分 $0.12/GB) |
| ゾーンの設定(HSTS・always_use_https・min TLS) | 効く(dns.ts) | 効かない。80 番の転送(redirect-https)と HSTS を Gateway で持ち、VM で 80 も開ける |
| 上限 | 本文 100MB・応答 100 秒(無料プラン。トンネルと同じ) | 無い |
| GitHub の webhook(IPv4 だけ。rv・m.doany.io/webhook) | 今と同じ(チャレンジは webhook に効かなかった。deploy/renovate/hook.yaml) | 届く(VM に v4 がある) |
| 客の IP | アプリには `198.18.0.1` に見える(VM の SNAT。トンネルの前の direct と同じく本当の IP は `CF-Connecting-IP` だけ) | 同じく `198.18.0.1` |
| 証明書 | 今のまま(`doany-wildcard` = `doany.io` と `*.doany.io` の DNS-01。Cloudflare の `ssl: strict` がこれを確かめる) | 今のまま |

**VM の 443 を Cloudflare の IP の範囲だけに絞ることはしない。** 直接つなぐ名前(`nb`・`fj` など)も同じ 443 で受けるので、
絞ると直接つなぐ名前が死ぬ。別の口(2 つ目の公開 IP か v6 のアドレス)を Cloudflare の範囲だけに開けても、Gateway のリスナーは
同じ `*.doany.io` なので、1 つ目の口に proxied の名前の SNI で来ればやはり届く(Cloudflare を素通りできる)。
これはトンネルの前の `direct`(apex を proxied で家の IP へ)と同じ状態。止めたいなら Gateway のリスナーを分けて
Authenticated Origin Pulls(Cloudflare からの mTLS)を要求する形になるが、今は入れない。
固定回線に切り替えるときに、ポートを分けて止める(下の 9)。

外から呼ばれるもので気にするもの: GitHub App doa-renovate の webhook(`rv.doany.io`)、hookshot(`m.doany.io/webhook/…`)、
Forgejo の webhook(`rv.doany.io/forgejo`。Forgejo はクラスタの中から出る)。どれも proxied のままなので、Cloudflare から見て今と変わらない。
Cloudflare Access など、トンネルにしか無い機能は使っていない(pulumi/ に Access のリソースは無い。トンネルの振り分けは Gateway の Service への素通しだけ)。

**PR の順番:** PR 1(VM)→ PR 2(Talos・LiveKit)→ 手順 6(`home: relay`)→ 手順 7(`ingress: direct`)→ 数日見て PR 3(cloudflared・tunnel.ts を外す)。
PR 3 までは `ingress: tunnel` に戻せば元どおり(cloudflared は動かしたまま)。

## 費用

Doa の MCA の請求アカウントの下の**従量課金**(2026-12-10 に調べた。Japan East、730 時間、$1 ≒ ¥159)。12 か月の無料枠は無料アカウントのもので、ここには無い。
値段は [Retail Prices API](https://prices.azure.com/api/retail/prices)(`armRegionName eq 'japaneast'`、Linux の `Consumption` と `Reservation`)。

| | 月 | |
| --- | --- | --- |
| VM `Standard_B2pts_v2`(Arm・2 vCPU・1 GiB) | $7.88 ≒ ¥1,254 | 1 年の予約なら $4.67(下の「予約」) |
| OS ディスク Standard SSD E2(8 GiB) | $0.60 ≒ ¥95(+ I/O 1 万回 $0.002) | Azure Linux 4 のイメージが 5 GB なので E1(4 GiB)には入らない([relay-os.md](relay-os.md)) |
| 公開 IPv4(Standard・静的) | $3.65 ≒ ¥581 | |
| 公開 IPv6 | ¥0 | [IPv6 の概要](https://learn.microsoft.com/en-us/azure/virtual-network/ip-services/ipv6-overview) |
| 送信 | 毎月 100 GB まで無料、超えた分 $0.12/GB | [帯域幅](https://azure.microsoft.com/en-us/pricing/details/bandwidth/) |

**≒ $12.1 ≒ ¥1,929/月**(送信が 100 GB に収まれば)。1 年の予約を買えば ≒ $8.9 ≒ ¥1,418/月(買わない。下の「予約」)。
OS(Azure Linux 4)にライセンス料は無い。Debian 13(30 GB のイメージで E4)のときより月 $1.80 安い。

### もっと安くできるか(調べた結果)

| 案 | 月 | 採らない理由 |
| --- | --- | --- |
| 今の構成 | $12.13 | |
| + 1 年の予約(月払い) | $8.92 | 採らない(すぐやめる見込み。下の「予約」) |
| + 3 年の予約 | $7.25 | 解約の手数料が始まると損が大きい(下) |
| + Savings Plan 1 年 / 3 年 | $10.01 / $8.27 | 解約も交換もできない([Savings Plan の解約](https://learn.microsoft.com/en-us/azure/cost-management-billing/savings-plan/cancel-savings-plan)) |
| ディスクを Standard HDD S4 に | +$0.94 | 一番小さい S4(32 GiB、$1.54)でも E2 より高い。HDD の OS ディスクは 2028-09-08 に廃止で、新しく作らないよう案内されている([HDD の OS ディスクの廃止](https://learn.microsoft.com/en-us/azure/virtual-machines/disks-hdd-os-retirement)) |
| ディスクを E1(4 GiB)に | −$0.30 | Azure Linux 4 のイメージが 5 GB で入らない。小さい VHD を自分で作ってアップロードし、イメージとして持つ手間が要る |
| Ephemeral OS disk(無料) | −$0.60 | B2pts v2 はローカルディスクが無く使えない([Bpsv2](https://learn.microsoft.com/en-us/azure/virtual-machines/sizes/general-purpose/bpsv2-series)) |
| B1ls(x64・1 vCPU・0.5 GiB) | −$2.92 | B シリーズ v1 は**新しいサブスクリプションでは作れない**([廃止と容量の制限](https://learn.microsoft.com/en-us/azure/virtual-machines/sizes/lifecycle/retirements-and-capacity-restrictions))。B1s も同じ |
| B2ats v2(x64) | +$1.10 | 高い |
| Japan West | − | B2pts v2 が無い。B2ats v2 は同じ値段、B1ls は高い |
| Spot | +$2.89 以上 | B シリーズは Spot にできない([Spot](https://learn.microsoft.com/en-us/azure/virtual-machines/spot-vms))。Spot で一番安い `D2pls_v6` が $10.77 で、B2pts v2 の従量課金より高い。30 秒前の通知で止まり、入口が止まる |
| IPv4 を持たない | −$3.65 | IPv4 だけの端末から直接つなぐ名前(nb・fj・lk など)と LiveKit の UDP が届かない。この VM を置く理由がなくなる |
| Public IP Prefix | +$0.73/個 | 1 個あたり $0.006/時で、単体の IP より高い。NAT Gateway は送信だけで受けられない |
| Basic の公開 IP | − | 2025-09-30 に廃止([Basic の廃止](https://learn.microsoft.com/en-us/azure/virtual-network/ip-services/public-ip-basic-upgrade-guidance)) |
| Container Instances / Container Apps | − | ACI は IP が変わりうる(固定には NAT Gateway などが要る)。Container Apps は UDP を受けられない(HTTP と TCP だけ) |
| Routing preference: Internet | 100 GB を超えた分が $0.11/GB(−$0.01) | IPv4 だけで IPv6 には使えず、作った後に変えられない([Routing preference](https://learn.microsoft.com/en-us/azure/virtual-network/ip-services/routing-preference-overview))。100 GB に収まる見込みなので効かない |
| 割引の制度 | − | Microsoft for Startups の $1,000〜$5,000 は Azure を初めて使う客だけ(Doa は使用済み)、$100,000 は提携の投資家の紹介が要る([変更点](https://learn.microsoft.com/en-us/startups/changes-microsoft-for-startups))。Visual Studio の特典の月 $50〜$150 は個人の開発・試験用で、本番に使えない([特典](https://azure.microsoft.com/en-us/pricing/member-offers/credit-for-visual-studio-subscribers/)) |

### 予約

**買わない(2026-12-10、持ち主)。** en ひかりが開通したら VM をやめる(下の「9」)ので、従量課金のままにする。
長く使うことになったら、ポータルで `Standard_B2pts_v2`・Japan East・1 年・月払いの予約を 1 つ買う(VM の分だけ。ディスクと IP は対象外)。
Pulumi(azure-native)には予約や Savings Plan を買うリソースが無いので、ここには入れない。

- 1 年 $56(月 $4.67)・3 年 $108(月 $3.00)。従量課金 $7.88 と比べ、1 年は 7.1 か月で元が取れる
- **途中でやめられる。** 残りの日数の分が返る。今は解約の手数料が無いが、将来 12% を取るかもしれないと書かれている。返金は請求先ごとに 12 か月で $50,000 まで
  ([交換と返金](https://learn.microsoft.com/en-us/azure/cost-management-billing/reservations/exchange-and-refund-azure-reservations))。
  固定回線が来て 2027-01 に VM をやめるなら、その時に返金する(手数料が始まっていても 1 年の残り ≒ $50 の 12% ≒ $6)
- VM の予約は、2027-02-01 より後に買うと交換ができなくなる(返金はできる)。予約は値引きで、作れることの保証ではない

### 送信の見込み

VM は客と家の間を中継するので、**家から客への分も、客から家への分(アップロード)も、どちらも VM の送信になる**(受信は無料)。
2026-12-10 の昼(ノードの再起動から約 3 時間)の数字から大まかに:

- Web(cloudflared の Pod が送った分): 約 70 MB/3 時間 → 月 ≒ 17 GB
- Forgejo(`forgejo-web` の Pod が送った分。クラスタの中の Renovate などを含む上限): 約 160 MB/3 時間 → 月 ≒ 40 GB 以下
- ノードの外への送信の合計(eno1): 約 200 MB/3 時間 → 月 ≒ 47 GB(中継しない送信も含む上限)
- 通話: 映像つきで外の 2 人(各 1.5 Mbps)なら、上りの転送と下りの配信で 1 時間 ≒ 2.7 GB。音声だけなら小さい

**普段は月 20〜60 GB で 100 GB に収まる見込み。** 映像の通話が月に 15 時間を超えると危ない。超えた分は 1 GB ≒ ¥19(50 GB 超えて ≒ $6)。
予算のアラートで気づけるようにする(手順 1)。

## 切り替える

### 1. サブスクリプションを作る

**済み(2026-12-10)。** 持ち主の az のログインで、当時の pulumi/bootstrap-azure.sh(今は [pulumi/bootstrap/](../pulumi/bootstrap/index.ts))を流して、サブスクリプション doa(Alias `doa-relay`)
(Doa の billing profile と invoice section の下、Production)・CI への RBAC・リソースプロバイダーの登録まで作った
([pulumi/README.md](../pulumi/README.md)「サブスクリプションと CI の権限」)。Pulumi は RBAC を import して持つ。
**作ったら予算のアラートを付ける**(月 ¥3,000 など)。
Japan East で `Standard_B2pts_v2` が作れるか(容量の制限)を、ポータルの VM の作成画面で確かめておく。

### 2. 鍵を作る

**済み(2026-12-10)。** [pulumi/README.md](../pulumi/README.md)「鍵」。VM の秘密鍵は VM が自分で作る。家の秘密鍵は
`tools/t.ps1 sops edit bootstrap/talos.sops.yaml` で `WireguardConfig` の `privateKey` に。VM の公開鍵(Run Command で読む)は同じ文書の `peers[].publicKey` に。

### 3. Pulumi で VM を作る

`Pulumi.prod.yaml` の `doany-cloudflare:relay` を `"true"` にした PR を出す(`home` は `ddns` のまま)。preview で
リソースグループ・VNet・NSG・公開 IP 2 つ・NIC・VM だけが増えるのを見てマージ。`pulumi stack output relayIPv4` / `relayIPv6` で公開 IP を見る。

**2026-12-11 に Azure Linux 4 で作り直した**(持ち主の判断。[relay-os.md](relay-os.md))。入口が止まったのは 04:16〜04:25 UTC(約 9 分)。
VM の名前を決めているので作り直しは「先に消してから作る」(`deleteBeforeReplace`)。**作り直すと wg の鍵が変わる**ので、
新しい公開鍵(`az vm run-command invoke … --scripts "wg pubkey < /etc/wireguard/private.key"`)を
`bootstrap/talos.sops.yaml` の `peers[].publicKey` に入れて手順 4 で当て直す(`publicKey` は暗号化していないので、ファイルを直に書き換えてよい)。

#### VM を作ったら確かめること

2026-12-11 の結果を `[x]` で付けた。作り直したらまた全部見る。

cloud-init は最後に 1 回再起動する。**作ってから 10 分ほど待ってから**見る(SSH は開けていないので Run Command)。

```shell
az vm run-command invoke -g doany-relay -n relay --command-id RunShellScript --scripts "
  cat /etc/os-release | head -3; uname -r; cloud-init status --long; systemctl is-system-running
  getenforce; free -m; df -h /
  systemctl is-enabled nftables wg-quick@wg0 dnf5-automatic.timer; systemctl is-active nftables wg-quick@wg0
  wg show wg0 | grep -v 'private key'; nft list ruleset | head -40
  sysctl net.ipv4.ip_forward net.ipv4.conf.wg0.forwarding net.ipv6.conf.all.forwarding
  ip -6 addr show eth0; ip -6 route; networkctl status eth0 | head -20
  systemctl list-timers dnf5-automatic.timer; cat /etc/dnf/automatic.conf"
```

- [x] **Run Command が返ってくる。** action も managed(`az vm run-command create … --script "id"` → `show … --expand instanceView` → `delete`)も動いた(表に 4 は無いが効く)
- [ ] **serial console に入れる。** ポータルの「パスワードのリセット」(VMAccess。Azure Linux 4 は対象)で `doany` にパスワードを付け、ポータルの serial console で入る。
  入れたら同じ画面で `disablePasswordAuthentication` に戻すか、パスワードを消す(`passwd -d doany`)。**未確認**(VM の設定を変える操作なので、要るときに)
- [x] `cloud-init status --long` が `done`。`systemctl is-system-running` が `running`(Azure Linux 4.0 Cloud Variant、カーネル 6.18.66)
- [x] **wg と nft:** `nftables`・`wg-quick@wg0`・`dnf5-automatic.timer` が `enabled`、上の 2 つが `active`。`table inet relay` がある。
  Talos を当てたあと handshake が出て、VM から `198.18.0.2`・`2001:2::2` に ping が通る
- [x] forwarding が全部 1(`ip_forward`・`wg0`・v6 の `all`)
- [x] **eth0 の v6:** `fd88:88:88::4/128`、`default via fe80::… proto ra`。cloud-init は `10-cloud-init-eth0.network` を書き、drop-in が効いている
- [x] ~~自動パッチ~~ **使えない。** `AutomaticByPlatform` は作成で `The selected VM image is not supported for VM Guest patch operations` と断られたので外した(#1168)
- [x] **dnf5-automatic:** 次の時刻が 19:26 UTC(19:00 + 乱数)。[ ] 翌日 `journalctl -u dnf5-automatic` に流れた跡があるか(未確認)
- [x] `getenforce` が `Enforcing` で wg と nft が動き、起動からの `avc: denied` は 0
- [x] **`free -m`:** total 949・used 297・available 652 MB(swap なし)
- [x] `df -h /` が 7.6G(growpart で広がった。使用 1.9G)

### 4. Talos に当てる

`WireguardConfig` の `peers[].endpoint` に VM の公開 IPv4 を、`deploy/matrix/livekit.yaml` の `node_ip` に `<v4>,<v6>` を入れた PR を出す。
Talos は [bootstrap/talos.md](../bootstrap/talos.md)「ネットワークを変えたとき」に従って `--mode=try` で当てる:

```shell
tools/t --admin bootstrap/apply.sh --mode=try --timeout 10m
tools/t --admin talosctl get links wg0
tools/t --admin talosctl get addresses | grep wg0
```

VM の側で `wg show` の `latest handshake` が出て、VM から `ping 198.18.0.2` が通れば確定(`--mode=no-reboot`)。

Cilium が wg0 を device として拾っているかを見る(**要検証**。拾わないと hostPort の 853・8443 が wg0 で受けられない):

```shell
tools/t kubectl -n kube-system exec ds/cilium -- cilium-dbg status --verbose | grep -A3 -i 'devices\|host firewall'
```

- 拾っていない: `bootstrap/cilium-values.yaml` に `devices` を書く(書くと自動検出が止まるので、今拾っているものも全部並べる。例 `"lan0,wg0"`)
- 拾っている: **Host Firewall は WireGuard の口では動かない、と Cilium の文書にある**
  ([Host Policies の制限](https://docs.cilium.io/en/latest/security/policy/host/)・[cilium#17636](https://github.com/cilium/cilium/issues/17636))。
  wg0 から 443(Gateway。ホストの Envoy)が落ちるなら `hubble observe --from-ip 198.18.0.1 --verdict DROPPED` で理由を見る。
  wg0 で受けるのは VM が DNAT したもの(NSG と VM の nftables で絞ってある)と、wg の `allowedIPs` の VM だけ
- どちらでも、**Host Firewall が wg0 で素通しになっていないか**を VM から見る。VM の wg のアドレスは world 扱いなので、
  `az vm run-command invoke … --scripts "nc -zvw3 198.18.0.2 50000; nc -zvw3 198.18.0.2 10250"`(Talos の API・kubelet)が**つながらない**こと

### 5. 外から確かめる

DNS を替える前に、IP を直に指して確かめる(Gateway は SNI で選ぶので `--resolve` で名前を付ける)。家の外の回線から:

```shell
curl -4 -so /dev/null -w "%{http_code}\n" --resolve fj.doany.io:443:<v4> https://fj.doany.io/
curl -6 -so /dev/null -w "%{http_code}\n" --resolve "fj.doany.io:443:[<v6>]" https://fj.doany.io/
kdig @<v4> +tls-ca +tls-host=d.doany.io doany.io     # DoT(853)。名前は AdGuard の証明書の d.doany.io
```

LiveKit は 6 の後に Element の通話で確かめる(`node_ip` が VM なので、それまでは通話が VM 経由になる)。

### 6. DNS を切り替える

**1 つの PR で 2 つ変える:** `Pulumi.prod.yaml` の `doany-cloudflare:home` を `relay` にし、`deploy/cloudflare-ddns/` を消す
(cloudflare-ddns は外した名前のレコードを消さず、`ip6Provider: none` などにすると逆に Pulumi のレコードを消しに来るので、Application ごと外す)。

1. PR の preview で `home.doany.io` の A と AAAA が足されるだけなのを見る
2. マージする。Argo CD が cloudflare-ddns を消したら、**Cloudflare の DNS の画面で、家の古い AAAA(VM の v6 でないほう)を手で消す**
   (残すと家と VM の 2 つが返る)
3. `nslookup -type=A home.doany.io 1.1.1.1` と `-type=AAAA` が VM の IP だけになるのを見る。TTL は 300 秒
4. 外から `https://fj.doany.io`・NetBird の接続・Element の通話(v4 だけの端末も)・DoT。GitHub Actions の pulumi(v4 だけの runner から nb)も通るようになる

### 7. Web を VM 経由にする(Cloudflare Tunnel をやめる)

6 が落ち着いてから。`Pulumi.prod.yaml` の `doany-cloudflare:ingress` を `direct` にした PR を出す(1 行)。

1. PR の preview で apex と `*.doany.io` の CNAME の行き先が `<トンネル>.cfargotunnel.com` から `home.doany.io` に変わるだけなのを見て、マージする
2. 外から: `curl -sI https://doany.io/ | grep -i 'cf-ray\|server'`(Cloudflare が返す)、コーポレートサイト・`/.well-known/matrix/*`・mado・rybbit
3. GitHub の webhook: GitHub App doa-renovate の Advanced → Recent Deliveries で 1 つ Redeliver して 2xx。hookshot には `curl -X POST` を 1 つ
4. Cloudflare の画面のトンネル `doany` の流量が 0 に落ちるのを見る。数日このまま置き、何も無ければ PR 3(cloudflared を外す)をマージする

戻す(PR 3 の前): `ingress: tunnel` に戻す PR。cloudflared はまだ動いているのですぐ戻る。
PR 3(cloudflared と tunnel.ts と `ingress` の切り替えを消す)をマージしたあとは、apex と `*.doany.io` は常に `home.doany.io` を指し、この戻し方は無くなる。

### 8. 戻す

- Web: PR 3 の前なら `ingress: tunnel`。PR 3 の後は、家に受けの口が無い間は VM のほかに戻す先が無い
- DNS: 6 の PR を revert(`home: ddns` と cloudflare-ddns を戻す)。Pulumi が A / AAAA を消し、cloudflare-ddns が書き直す
- LiveKit: `node_ip` を消して `use_external_ip: true` に戻す
- Talos: `WireguardConfig` を消して当てる(残しておいても害は無い。VM が無ければ張れないだけ)

### 9. 固定回線が来たら VM をやめる

1. 8 の順で DNS・LiveKit・Talos を戻し(PR 3 の後は apex と `*.doany.io` が常に `home.doany.io` を指すので、そこが家の IP に戻れば Web も家へ行く)、docs/router.md の手順で家の受けの口を作る
2. `Pulumi.prod.yaml` を `relay: "false"` にする。**公開 IP は `protect` 付き**なので、先に azure.ts の `protect: true` を外す PR を当ててから
3. `Pulumi.prod.yaml` から `relayHomePublicKey` などを消す
4. サブスクリプション: `relaySubscription: "false"` にして RBAC を state から外し(`pulumi state delete` か、消えてもよいなら当てる)、
   中継のほかに使っていなければポータルで doa を取り消す(Alias は Pulumi の外。Alias を消してもサブスクリプションは残る)

**同時に、proxied の名前へ Cloudflare を通らずに届かないようにする。** 固定回線では接続元の IP が残るので、アプリごとに手を入れず入口で決められる。

| 外からの口 | 通す相手 | Gateway のリスナー |
| --- | --- | --- |
| 443 | 誰でも | 直接つなぐ名前だけ(`cloudflare-proxied: "false"` の HTTPRoute を付ける) |
| Cloudflare 用の別のポート | Cloudflare の IP の範囲だけ(deploy/cluster/host-firewall.yaml) | 全部の名前 |

- Cloudflare は Origin Rules で別のポートへつなぐ。LAN と NetBird の端末は今と同じ 443 で全部の名前に届くようにする
- 先に別のポートを開けて Origin Rules を向け、proxied の名前が動くのを見てから 443 を絞る
- Gateway のクライアント証明書の検証(cilium#48587。1.21 の見込み)は、ポートごとの設定なので、使ってもポートは分ける
- **要検証:** ルーターで外の 443 だけを別のポートへ転送できるか(DMZ のままだと、外と LAN が同じ 443 に来る)

## 要検証(まだ誰も試していない)

- Azure Linux 4 の Azure のイメージ(arm64)で、cloud-init が今の `write_files` / `runcmd` を流すか、Run Command が効くか、eth0 の v6(DHCPv6 と RA)。手順 3 の「VM を作ったら確かめること」
- Cilium が wg0 を device として拾うか、Host Firewall が wg0 で通信を落とさないか(上の 4)
- Pod(LiveKit・AdGuard)から `198.18.0.1` / `2001:2::1` への帰りが wg0 に出るか(`bpf.masquerade` で書き換えられないか)
- 家の外向きが IPv4 の CGNAT でも keepalive 25 秒で NAT の対応が切れないか (MTU は 2026-12-17 に測った: 経路は 1380 まで、家の wg0 は 1280)
- CI の preview(サブスクリプションの Reader)と apply(`Microsoft.Authorization/*/read`)で、ロールと割り当ての import が通るか(中身が pulumi/bootstrap/ と同じか)
- Cloudflare から VM へ v4 と v6 のどちらで来ても通るか(手順 7。`ssl: strict` で `doany-wildcard` の証明書を確かめる)
- PR 3 で tunnel.ts を消したとき、cloudflared のつなぎがまだ残っているとトンネルを消せないか(Argo CD が cloudflared を消す前に pulumi up が走る。失敗したら workflow を流し直す)
- VM の秘密鍵は customData に入るので、VM の中からは IMDS と `/var/lib/cloud/instance/user-data.txt` で読める(22 は開けていないので許容)
