# 家の入口の中継 VM(Azure)

2026-12-17 から家の回線が楽天モバイル(CGNAT)になり、外から家へは IPv4 も IPv6 も届かなくなる。
Web(apex と 1 段の proxied な名前)は Cloudflare Tunnel で受ける(docs/router.md「入口を切り替える」)が、
**直接つなぐ名前(`nb`・`ah`・`fj`・`lk`・`dp`・`*.s` など、`home.doany.io` への CNAME)は届かない。**
NetBird の管理サーバー(nb)もクラスタの中なので VPN も止まる。これを Azure の小さな VM で受けて家へ渡す。

```
客 ── VM の公開 IP(v4 / v6、静的)── nftables: DNAT + SNAT ── WireGuard(家から張る。keepalive 25 秒)── ノード main の wg0
```

| | どこ |
| --- | --- |
| VM・NSG・公開 IP・cloud-init | [pulumi/azure.ts](../pulumi/azure.ts)(`doany-cloudflare:relay`) |
| `home.doany.io` の A / AAAA | [pulumi/dns.ts](../pulumi/dns.ts)(`doany-cloudflare:home`。既定は cloudflare-ddns のまま) |
| 家の側の WireGuard | [bootstrap/talos.sops.yaml](../bootstrap/talos.sops.yaml) の `WireguardConfig` |
| LiveKit の候補の IP | [deploy/matrix/livekit.yaml](../deploy/matrix/livekit.yaml) の `node_ip` |

- **NetBird はこのトンネルに使わない。** NetBird がこの入口に頼るので、互いに頼り合う形になる
- 外に出すのは TCP 443(Gateway)・853(DoT)・8443(LiveKit)と UDP 443・853・8443-8446(LiveKit)。**3129(3proxy)と 6443(`ks`)は出さない**
  ので、`px` と `ks` は外からは使えない(NetBird の中から使う)。NetBird の routing peer の 51820 も出さない(P2P にならず relay に落ちる)
- **送り元は VM で SNAT する。** 家からは全部 `198.18.0.1` / `2001:2::1` から来たように見える(AdGuard のクライアント別の集計・
  LiveKit のログの客の IP も)。送り元を保つのは後回し
- wg のアドレス(`198.18.0.0/30`・`2001:2::/64`。ベンチマーク用でインターネットに経路が無い)は、host-firewall が内側と見なす
  10/8・100.64/10・fc00::/7 と、AdGuard が 53 番を通す 172.16/12・192.168/16 の外。SNAT 中に外の通信が内側扱いにならないため

## 費用

12 か月の無料枠に収める(2026-12-10 に調べた。Japan East、従量課金の 730 時間)。

| | 無料枠の中 | 外れたあと | 出典 |
| --- | --- | --- | --- |
| VM `Standard_B2pts_v2`(Arm・2 vCPU・1 GiB) | ¥0(B2pts v2 と B2ats v2 が各 750 時間/月) | $7.88 ≒ ¥1,254/月 | [無料サービス](https://azure.microsoft.com/ja-jp/pricing/free-services/)・[Retail Prices API](https://prices.azure.com/api/retail/prices) |
| OS ディスク Premium SSD P6(64 GiB) | ¥0(P6 が 2 台まで) | $11.74 ≒ ¥1,868/月(E4 の Standard SSD にすれば ¥382) | 同上 |
| 公開 IPv4(Standard・静的) | **無料枠に無い** | $3.65 ≒ ¥581/月 | Retail Prices API |
| 公開 IPv6 | ¥0 | ¥0 | [IPv6 の概要](https://learn.microsoft.com/en-us/azure/virtual-network/ip-services/ipv6-overview) |
| 送信 | 毎月 100 GB まで無料(+ 無料枠の 15 GB) | 超えた分 $0.12/GB | [帯域幅](https://azure.microsoft.com/en-us/pricing/details/bandwidth/) |

無料枠の間は **≒ ¥581/月(IPv4 だけ)**、外れたら **≒ ¥3,700/月**(ディスクを E4 にすれば ≒ ¥2,220)。
B1s は B シリーズ v1 で、新しいサブスクリプションでは作れない([廃止と容量の制限](https://learn.microsoft.com/en-us/azure/virtual-machines/sizes/lifecycle/retirements-and-capacity-restrictions))。

## 切り替える

### 1. サブスクリプションを作る

Doa の Entra テナント(`vars.AZURE_TENANT_ID`)で Azure の無料アカウントを作る。**作ったら予算のアラートを付ける**(無料枠を超えたら気づくように)。
Japan East で `Standard_B2pts_v2` が作れるか(容量の制限)を、ポータルの VM の作成画面で確かめておく。

### 2. 鍵を作る

[pulumi/README.md](../pulumi/README.md)「鍵と config を入れる」。VM の秘密鍵は Pulumi の secret の config、家の秘密鍵は
`tools/t.ps1 sops edit bootstrap/talos.sops.yaml` で `WireguardConfig` の `privateKey` に。VM の公開鍵は同じ文書の `peers[].publicKey` に。
あわせて CI の権限を付ける([pulumi/README.md](../pulumi/README.md)「CI の権限」)。

### 3. Pulumi で VM を作る

`Pulumi.prod.yaml` の `doany-cloudflare:relay` を `"true"` にした PR を出す(`home` は `ddns` のまま)。preview で
リソースグループ・VNet・NSG・公開 IP 2 つ・NIC・VM だけが増えるのを見てマージ。`pulumi stack output relayIPv4` / `relayIPv6` で公開 IP を見る。

VM の中を確かめる(SSH は開けていないので Run Command):

```shell
az vm run-command invoke -g doany-relay -n relay --command-id RunShellScript \
  --scripts "wg show wg0 | grep -v 'private key'; nft list ruleset | head -40; ip -6 addr show eth0; ip -6 route"
```

- **要検証:** Debian 13 の Azure のイメージで eth0 に v6 の住所(DHCPv6)と既定経路(RA)が付くか。付かなければ cloud-init で networkd の設定を足す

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

- 拾っていない: `bootstrap/cilium-values.yaml` に `devices` を書く(書くと自動検出が止まるので、今拾っているものも全部並べる。例 `"bond0,eno1,wg0"`)
- 拾っている: **Host Firewall は WireGuard の口では動かない、と Cilium の文書にある**
  ([Host Policies の制限](https://docs.cilium.io/en/latest/security/policy/host/)・[cilium#17636](https://github.com/cilium/cilium/issues/17636))。
  wg0 から 443(Gateway。ホストの Envoy)が落ちるなら `hubble observe --from-ip 198.18.0.1 --verdict DROPPED` で理由を見る。
  wg0 で受けるのは VM が DNAT したもの(NSG と VM の nftables で絞ってある)と、wg の `allowedIPs` の VM だけ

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

### 7. 戻す

- DNS: 6 の PR を revert(`home: ddns` と cloudflare-ddns を戻す)。Pulumi が A / AAAA を消し、cloudflare-ddns が書き直す
- LiveKit: `node_ip` を消して `use_external_ip: true` に戻す
- Talos: `WireguardConfig` を消して当てる(残しておいても害は無い。VM が無ければ張れないだけ)

### 8. 固定回線が来たら VM をやめる

1. 7 の順で DNS・LiveKit・Talos を戻し、docs/router.md の手順で家の受けの口を作る
2. `Pulumi.prod.yaml` を `relay: "false"` にする。**公開 IP は `protect` 付き**なので、先に azure.ts の `protect: true` を外す PR を当ててから
3. Pulumi の config から `relayWireguardPrivateKey` などを消す(`pulumi config rm`)。CI のロールの割り当てとロールを消す
4. 無料枠が切れる前に終える(費用は上の「費用」)。サブスクリプションごと消すなら Azure のポータルから

## 要検証(まだ誰も試していない)

- Debian 13 の Azure のイメージ(arm64)で、cloud-init が今の `write_files` / `runcmd` を流すか。eth0 の名前と v6 の住所(DHCPv6)
- Cilium が wg0 を device として拾うか、Host Firewall が wg0 で通信を落とさないか(上の 4)
- Pod(LiveKit・AdGuard)から `198.18.0.1` / `2001:2::1` への帰りが wg0 に出るか(`bpf.masquerade` で書き換えられないか)
- 楽天モバイルの経路の MTU(wg の MTU を 1380 にし、VM で TCP の MSS を絞っている)
- 家の外向きが IPv4 の CGNAT でも keepalive 25 秒で NAT の対応が切れないか
