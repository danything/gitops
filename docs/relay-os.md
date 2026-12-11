# 中継 VM の OS(比較)

[relay.md](relay.md) の中継 VM(Japan East・`Standard_B2pts_v2` = Arm・Gen2 だけ・1 GiB)の OS を比べた(2026-12-11)。
持ち主の問いは「Talos でなくてよいが、Debian でよいか。Debian のどのイメージか」。

**結論: Azure Linux 4(`microsoftazurelinux:azurelinux-4:4-arm64:latest`)にした(2026-12-11、持ち主の判断)。**
最初の比べた結果は「Debian 13 のまま」だったが、持ち主が Azure Linux 4 に決めた。理由と残る不確かなことは下の「決めたこと」。
下の表は 2026-12-11 に比べたときのもの(Azure Linux 4 の行は、決めたあとに確かめた事実で直した)。

表の書き方: 出典があるものは確かめた事実。**(推定)** は出典で確かめていないもの。メモリは誰も測っていないので全部推定
(VM を作ったら Run Command で `free -m` を見る)。

## 候補

| | 入手 | イメージ / URN |
| --- | --- | --- |
| Debian 13 azure(最初の案) | Marketplace | `Debian:debian-13:13-arm64`([wiki](https://wiki.debian.org/Cloud/MicrosoftAzure)) |
| Debian 13 amd64(gen1 `13`・gen2 `13-gen2`) | Marketplace | 同じ offer。**x64 のサイズでしか使えない**(B2ats v2 は月 +$1.10。[relay.md](relay.md)「費用」) |
| Debian 13 daily | Marketplace(推定) | `debian-13-daily`(推定。Debian 11 のときの命名 `debian:debian-11-daily` から。[debian-cloud](https://lists.debian.org/debian-cloud/2021/05/msg00041.html))。中身は [daily](https://cloud.debian.org/images/cloud/trixie/daily/) と同じ毎日のビルド |
| Debian 13 genericcloud / generic / nocloud | 自分でアップロード | [cloud.debian.org](https://cloud.debian.org/images/cloud/) の arm64 の raw / qcow2 |
| Ubuntu 24.04(server / minimal) | Marketplace | `Canonical:ubuntu-24_04-lts:server-arm64` / `minimal-arm64`([Canonical](https://ubuntu.com/azure/docs/azure-how-to/instances/find-ubuntu-images/))。26.04 LTS も同じ形である |
| **Azure Linux(採った)** | Marketplace | **VM のイメージは 4 だけ**: `microsoftazurelinux:azurelinux-4:4-arm64`([Learn](https://learn.microsoft.com/en-us/azure/azure-linux/azure-linux-vm-vmss-overview))。3 の arm64 は Marketplace から直接作れない([Arm](https://learn.arm.com/learning-paths/servers-and-cloud-computing/azure-vm/))うえ、2027 夏に EOL([Microsoft](https://techcommunity.microsoft.com/blog/azuretoolsblog/announcement-of-migrating-to-azure-linux-3-0-for-azure-cli/4419582)) |
| Flatcar | Marketplace | `kinvolk:flatcar-container-linux-corevm:stable`(arm64 は Gen2 だけ。[Flatcar](https://www.flatcar.org/docs/latest/deploy/cloud/azure/)) |
| Fedora CoreOS | 自分でアップロード | Marketplace に無い([FCOS](https://raw.githubusercontent.com/coreos/fedora-coreos-docs/main/modules/ROOT/pages/provisioning-azure.adoc))。aarch64 の azure の VHD はある([stream](https://builds.coreos.fedoraproject.org/streams/stable.json)) |
| Alpine 3.25 | 自分でアップロード | aarch64 の azure の VHD がある(tiny-cloud 版と cloud-init 版。[Alpine](https://alpinelinux.org/cloud/)) |
| Talos(参考) | 自分でアップロード | [Image Factory](https://factory.talos.dev/) の `azure-arm64.vhd.xz`(v1.14.8 で 200 が返る。約 90 MB) |
| AlmaLinux 9 | Marketplace | `almalinux:almalinux-arm:9-arm-gen2`。**使う前に EULA の同意が要る**([AlmaLinux](https://wiki.almalinux.org/cloud/Azure)) |

自分でアップロードする arm64 のイメージは **Azure Compute Gallery が要る**(managed image は Arm64 に対応しない。
[Learn](https://learn.microsoft.com/en-us/azure/virtual-machines/migration-managed-image-to-compute-gallery))。
VHD は固定サイズ・1 MB 単位([Learn](https://learn.microsoft.com/en-us/azure/virtual-machines/linux/create-upload-generic))。

## 比べた表(1): 大きさと運用

| | ディスク(イメージ) | 最小の OS ディスク・月 | アイドルのメモリ(推定) | SSH なしの運用 | 初期化(Pulumi) |
| --- | --- | --- | --- | --- | --- |
| Debian azure | 30 GB([image.yaml](https://salsa.debian.org/cloud-team/debian-cloud-images/-/blob/master/src/debian_cloud_images/resources/image.yaml)) | E4 $2.40 | 150〜250 MB | **Run Command 可**(Debian 11+ の arm64。[Learn](https://learn.microsoft.com/en-us/azure/virtual-machines/linux/run-command))。waagent 2.12 入り([一覧](https://cloud.debian.org/images/cloud/trixie/latest/debian-13-azure-arm64.json)) | cloud-init 25.1(同じ一覧。今の `renderCloudInit` のまま) |
| Debian genericcloud | 3 GB(image.yaml) | **E1 $0.30** | 120〜200 MB | **waagent が無い**ので Run Command 不可(cloud-init で入れれば可。推定) | cloud-init。ギャラリーとアップロードを Pulumi の外か別リソースで |
| Debian generic | 3 GB | E1 | genericcloud と同じ程度 | 同上 | 同上。物理機の driver が増えるだけで利点なし |
| Debian nocloud | 3 GB | E1 | — | 不可 | **cloud-init が無い**(root に素で入る。[cloud.debian.org](https://cloud.debian.org/images/cloud/))。customData が効かず使えない |
| Ubuntu 24.04 server / minimal | 30 GB(推定) | E4 | 250〜350 / 200〜300 MB | Run Command 可(24.04 の arm64) | cloud-init。今のまま |
| **Azure Linux 4(採った)** | **5 GB**([Learn](https://learn.microsoft.com/en-us/azure/azure-linux/azure-linux-vm-vmss-overview)・[marketplace.xml](https://github.com/microsoft/azurelinux/blob/4.0/base/images/teams/cloud/marketplace.xml)) | **E2 $0.60** | 150〜250 MB | waagent(WALinuxAgent 2.15)入り。VMAccess は 4 を掲載。**Run Command の表は 2.x だけ(4 は未掲載)** | cloud-init 25.2 入り。dnf5 |
| Flatcar | 30 GB(推定) | E4(推定) | 150〜250 MB | Run Command 可(3374.2+ の arm64)。waagent が動く | **Ignition**(JSON を customData に。最初の起動だけ)。TS で JSON を組むか Butane を通す |
| Fedora CoreOS | 10 GB 前後(推定) | E2〜E3(推定) | 300〜400 MB | waagent が無い(推定)ので Run Command 不可 | Ignition(customData) |
| Alpine | 1 GB 前後(推定) | E1(推定) | 50〜100 MB | 不可(Run Command の表に無い) | tiny-cloud か cloud-init |
| Talos | 10 GiB 以上が要件([要件](https://docs.siderolabs.com/talos/v1.14/getting-started/system-requirements.md)) | E3 $1.20 | 500 MB〜 | シェル無し。talosctl の API(50000)を wg の中に出す | machine config(customData) |
| AlmaLinux 9 | 30 GB(推定) | E4(推定) | 200〜300 MB | Run Command 可(8/9 の arm64) | cloud-init |

ディスクの値段は [Retail Prices API](https://prices.azure.com/api/retail/prices)(Japan East・Standard SSD・従量課金)。E1 4 GiB・E2 8 GiB・E3 16 GiB・E4 32 GiB。

**serial console は、どの OS でもパスワードのある利用者が要る**([Learn](https://learn.microsoft.com/en-us/troubleshoot/azure/virtual-machines/linux/serial-console-linux))。
今の VM は `disablePasswordAuthentication: true` なので、使うときはポータルの「パスワードのリセット」(VMAccess 拡張 = waagent 経由)で作る。
waagent の無い OS では serial console にも入れない。

## 比べた表(2): 更新・期限・安全・費用・移行

| | 自動更新と再起動 | サポート期限 | WireGuard・nftables | 攻撃面 | ライセンス料 | 移行の手間 |
| --- | --- | --- | --- | --- | --- | --- |
| Debian azure | unattended-upgrades(**イメージに入っている**)。再起動の時刻は今の設定。Azure の自動パッチ(AutomaticByPlatform)は**対象外**([Learn](https://learn.microsoft.com/en-us/azure/virtual-machines/automatic-vm-guest-patching)) | 2028-08-09 まで security、LTS 2030-06-30([Debian](https://www.debian.org/releases/trixie/)) | どちらも `=m`([kernel config](https://salsa.debian.org/kernel-team/linux/-/blob/debian/6.12/trixie/debian/config/config))。cloud 版でも外していない。`nftables` と `wireguard-tools` は入っていない(cloud-init が入れる) | 約 330 パッケージ([一覧](https://cloud.debian.org/images/cloud/trixie/latest/debian-13-azure-arm64.json)。2026-12-09 の版)。waagent(Python・root)・sshd(NSG と nft で閉じている)。ルートは書ける | 無料 | **無し** |
| Debian genericcloud | 同じ | 同じ | 同じ | 約 350 パッケージ([一覧](https://cloud.debian.org/images/cloud/trixie/latest/debian-13-genericcloud-arm64.json))。waagent 無し | 無料(ギャラリーの置き場が少し) | 中〜大: アップロード・ギャラリー・CI のロールに `Microsoft.Compute/galleries` を足す(今の `gitops pulumi relay` は VM とディスクだけ)。新しい版のたびにアップロードし直す |
| Ubuntu 24.04 | unattended-upgrades。**AutomaticByPlatform は `server-arm64` だけ**(minimal は対象外) | 2029-05(Pro の ESM で 2034-05。26.04 は 2031-05)([Ubuntu](https://ubuntu.com/about/release-cycle)) | 入っている(推定) | server は snapd などが増える。minimal は少ない | 無料(Pro の SKU は有料) | 小: `imageReference` だけ |
| **Azure Linux 4(採った)** | AutomaticByPlatform の対象(`azurelinux-4` の `4-arm64`)。入るのは Critical・Security だけ。ほかは dnf5-automatic(下の「決めたこと」) | **未公表**(2026-12-11 時点。公表されたら直す)。GA は 2026-11-17([Microsoft](https://techcommunity.microsoft.com/blog/linuxandopensourceblog/azure-linux-4-is-generally-available/4573381)) | どちらも `=m`(カーネル 6.18。[config](https://github.com/microsoft/azurelinux/blob/4.0/base/comps/kernel/6.18-aarch64-azl.config))。`wireguard.ko` と `nf_tables.ko` は kernel-modules-core。`nftables` はイメージに入っていて、`wireguard-tools` と `nftables-services` は cloud-init が入れる | 小さい。SELinux(targeted)入り。CIS 寄りの既定(forwarding 0 など)。ルートは書ける | 無料 | 中(済み): パッケージ名・サービス名・自動更新・sysctl を書き直した |
| Flatcar | update_engine が A/B の `/usr` に入れ、locksmithd が再起動(時間帯を指定できる。[Flatcar](https://www.flatcar.org/docs/latest/updates-releases/releases/update-strategies/)) | 常に最新の stable。LTS は 18 か月([releases](https://www.flatcar.org/releases)) | 入っている(推定) | **`/usr` は読み取り専用**。最小限 | 無料(arm64 の CoreVM は同意不要(推定)) | 大: cloud-init を Ignition に書き直す(wg は networkd、nft は unit で) |
| Fedora CoreOS | Zincati(immediate / periodic / fleet_lock。[Zincati](https://raw.githubusercontent.com/coreos/zincati/main/docs/usage/updates-strategy.md)) | Fedora に合わせて常に最新 | 入っている(推定) | `/usr` は読み取り専用 | 無料(ギャラリーの置き場) | 大: Ignition + アップロード + Run Command 無し |
| Alpine 3.25 | 仕組みは無い(cron で `apk upgrade` を自分で。推定) | 2028-11-01([Alpine](https://alpinelinux.org/releases/)) | 入っている(推定) | 最小 | 無料(同上) | 大: アップロード + OpenRC 用に書き直し + Run Command 無し |
| Talos | 自動は無い。`talosctl upgrade` | 版ごと | WireGuard は入っている(家の Talos で使っている)。**DNAT は machine config で書けず、hostNetwork の Pod が要る** | 最小(シェル・SSH 無し、読み取り専用) | 無料(同上) | 最大(下) |
| AlmaLinux 9 | dnf-automatic を自分で(推定) | 2032-05(推定) | 入っている(推定) | RHEL 系の標準 | 無料。ただし EULA の同意(Pulumi に `plan` と同意のリソース、CI のロールに `Microsoft.MarketplaceOrdering`) | 中 |

### Talos が 1 GiB で動くか

**動かない(要件を満たさない)。** 1 台だけの Talos はコントロールプレーンになり、最小 2 GiB・2 コア([要件](https://docs.siderolabs.com/talos/v1.14/getting-started/system-requirements.md))。
1 GiB で足りるのは worker(最小 1 GiB)だけで、それは家のクラスタに VM を参加させることになる(入口が家のクラスタに頼り、家のクラスタが入口に頼る)。
DNAT + SNAT も Pod で持つことになり、Run Command も無い。

## 決めたこと

**Azure Linux 4(`microsoftazurelinux:azurelinux-4:4-arm64:latest`)にした(2026-12-11、持ち主の判断)。** 書いたものは
[pulumi/azure.ts](../pulumi/azure.ts)(`imageReference`・`patchSettings`・OS ディスク・`renderCloudInit`)。

最初の比べた結果は「Debian 13 のまま」だった(変えて得られるのはディスク代の月 $1.80 だけで、Run Command の可否を確かめ直す手間が要る、という理由)。
持ち主はそれを見たうえで、Azure の自動パッチ・Microsoft が持つイメージ・小さいディスクを取った。

### 確かめた事実(2026-12-11)

| | 事実 | 出典 |
| --- | --- | --- |
| URN | `microsoftazurelinux:azurelinux-4:4-arm64:latest`。**Gen2 だけ**(Bpsv2 も Gen2 だけなので合う)。ARM テンプレートの例に `plan` が無く、Marketplace の同意は要らない | [VM の概要](https://learn.microsoft.com/en-us/azure/azure-linux/azure-linux-vm-vmss-overview)・[VM の作り方](https://learn.microsoft.com/en-us/azure/azure-linux/create-vm-azure-linux-4-0) |
| GA | 2026-11-17 | [Microsoft のブログ](https://techcommunity.microsoft.com/blog/linuxandopensourceblog/azure-linux-4-is-generally-available/4573381) |
| ディスク | イメージは 5 GB(ext4・UEFI・`console=ttyAMA0`)。E1(4 GiB)には入らないので E2(8 GiB)にして、8 GiB まで広げる | 同上・[marketplace.xml](https://github.com/microsoft/azurelinux/blob/4.0/base/images/teams/cloud/marketplace.xml) |
| 中身 | WALinuxAgent・cloud-init・nftables・systemd-networkd・SELinux(targeted)・dnf5 がイメージに入る。firewalld と cron は入らない | [common.xml](https://github.com/microsoft/azurelinux/blob/4.0/base/images/components/common.xml)(`CloudCore`)・marketplace.xml |
| 版(リポジトリの最新、aarch64) | cloud-init 25.2・WALinuxAgent 2.15.0.1・カーネル 6.18.66・nftables 1.1.3・wireguard-tools 1.0.20260223・dnf5 5.2.18 | [packages.microsoft.com](https://packages.microsoft.com/azurelinux/4/prod/base/aarch64/) の repodata |
| cloud-init | `packages:`・`write_files`・`runcmd` は upstream のまま使える(パッチは distro 名・既定の利用者 `azureuser`・ネットワークの renderer(netplan・networkd・NetworkManager の順)の手当て。今回は `adminUsername` で `doany` を作る) | [cloud-init のパッチ](https://github.com/microsoft/azurelinux/tree/4.0/base/comps/cloud-init) |
| パッケージ名 | `wireguard-tools`(`wg`・`wg-quick@.service`)、`nftables`(`nft`)と **`nftables-services`(`nftables.service`。`/etc/sysconfig/nftables.conf` を読む)**、`dnf5-plugin-automatic`(`dnf5-automatic.timer`。`dnf-automatic.timer` はその別名) | repodata の filelists |
| カーネル | `CONFIG_WIREGUARD=m`・`CONFIG_NF_TABLES=m`・`CONFIG_NFT_NAT`・`NFT_MASQ`・`NFT_FIB_INET` ほか `=m`。`.ko` は kernel-modules-core。CIS の denylist(`/usr/lib/modprobe.d/60-…`)は atm・can・jffs2・tipc・sctp・usb-storage だけ | [kernel config](https://github.com/microsoft/azurelinux/blob/4.0/base/comps/kernel/6.18-aarch64-azl.config)・[azurelinux-release](https://github.com/microsoft/azurelinux/tree/4.0/base/comps/azurelinux-release) |
| 既定の sysctl | `/usr/lib/sysctl.d/70-azurelinux-hardening.conf` が forwarding を 0、`rp_filter` を 1、`accept_ra` を 0 にする。**`/etc/sysctl.d/90-relay.conf` で forwarding を上書きした** | azurelinux-release |
| 自動パッチ | **`Microsoft`・`azurelinux-4`・`4` / `4-arm64` が対象の表にある。** 入るのは Critical と Security だけ。月 1 回の配布を 30 日以内に、VM の off-peak の時間に入れる。評価は数日おき。`rebootSetting` は `IfRequired`・`Never`・`Always`。waagent 2.2.53.1 以上が要る | [自動パッチ](https://learn.microsoft.com/en-us/azure/virtual-machines/automatic-vm-guest-patching) |
| 更新の出し方 | セキュリティの修正は毎月。Critical と High の CVE は月を待たずに出す。半年ごとに 4.1・4.2 のマイナー版 | [リリースの周期](https://learn.microsoft.com/en-us/azure/azure-linux/release-cadence-lifecycle) |
| Run Command | action も managed も、表の Azure Linux は **2.x だけ**(x64・ARM64) | [action](https://learn.microsoft.com/en-us/azure/virtual-machines/linux/run-command)・[managed](https://learn.microsoft.com/en-us/azure/virtual-machines/linux/run-command-managed) |
| VMAccess | **Azure Linux 4 を x64・ARM64 とも掲載**(serial console のパスワードのリセットに使う) | [VMAccess](https://learn.microsoft.com/en-us/azure/virtual-machines/extensions/vmaccess-linux) |
| 期限 | **未公表。** リリースの周期の文書は「カーネルと主なパッケージごとに始まりと終わりの日を出す」とだけ書き、4 の終わりの日は無い | リリースの周期 |

### 自動更新

**2 つを重ねる。** 持ち主の希望は「全部のパッケージが自動で更新される」。Azure の自動パッチだけでは足りないので、VM の中の dnf5-automatic を足した。

| | 何を | いつ | 再起動 |
| --- | --- | --- | --- |
| Azure の自動パッチ(`patchMode: AutomaticByPlatform`) | Critical と Security だけ | 月 1 回の配布を、30 日以内の VM の off-peak の時間に。評価(`assessmentMode: AutomaticByPlatform`)は数日おき | `rebootSetting: IfRequired`(要るときだけ) |
| dnf5-automatic(cloud-init が入れる) | **全部**(`upgrade_type = default`) | 毎日 19:00 UTC(04:00 JST)+ 最大 30 分 | `reboot = when-needed`(要るときだけ、5 分後) |

- **dnf5-automatic が本体。** Azure Linux は Critical と High の CVE を月を待たずに出すので、毎日入れるほうが早い。自動パッチは、dnf5-automatic が止まったときの受け皿と、
  更新の状態をポータル(Azure Update Manager・Resource Graph)で見るために入れる。評価は自動パッチを使うなら Azure 任せでよく、別に要るものではないが、
  `ImageDefault` のままだと Azure が評価しないので `AutomaticByPlatform` にした
- 2 つが同じ時刻に dnf を動かすと片方がロック待ちで失敗する(次の回にやり直す)。害は無い
- Ubuntu は自動パッチが有効になると OS の自動更新を止める、RHEL は手で止める、と文書にあるが、Azure Linux については書いていない。**止めない**(止めると全部のパッケージが入らなくなる)

### 残る不確かなこと

- **期限が未公表。** 公表されたらここと [relay.md](relay.md) を直す。en ひかりが来るまでの一時的な VM なので、今は困らない
- **Run Command(action・managed)の表に Azure Linux 4 が無い。** waagent は入っていて VMAccess の表には 4 があるので動く見込みだが、実機で確かめていない。
  動かなければ serial console(VMAccess でパスワードを作る)で入る。どちらも駄目なら、wg の中から SSH(22 は wg0 だけ開けている)
- **自動パッチの表の publisher が `Microsoft`**(Marketplace の publisher は `microsoftazurelinux`)。表は「publisher・offer・sku の組み合わせがちょうど合うものだけ」と書く。
  作るときに `AutomaticByPlatform` が断られたら、`patchMode` と `assessmentMode` を外し(`ImageDefault`)、dnf5-automatic だけにする
- **eth0 の v6。** networkd は forwarding が 1 の口では RA を受けない。`10-cloud-init-eth0.network` の drop-in で `IPv6AcceptRA=yes` にしたが、cloud-init がこの名前で書くかは実機で見る
- **SELinux(targeted)の下で wg-quick と nftables.service が動くか。** Fedora と同じ作りなので動く見込み
- メモリ(1 GiB で足りるか)は `free -m` で見る

確かめ方は [relay.md](relay.md)「VM を作ったら確かめること」。
