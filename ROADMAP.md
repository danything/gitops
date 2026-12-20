# ROADMAP

ここには**やること と 進捗**、それと進めるのに要る手順だけを置く。**なぜそうしたかは [`docs/decisions.md`](docs/decisions.md)**、
建て直しの手順は [`recovery/README.md`](recovery/README.md)。

## いまここ

**2026-10-31 に HP Z440 へ移し、Talos(OpenEBS LVM)で全部のアプリが動いている。** バックアップは 2026-11-01 に VolSync に替えた。遠隔管理は AMT(10.0.0.3)。

## やること

- [ ] **Talos 1.15.0 の正式版が出たら乗り換える**(Renovate の PR)
- [ ] **32GB に合わせた bootstrap の値と kubelet の予約・追い出しを当てる**(`bootstrap/apply.sh --mode=no-reboot` → `talosctl upgrade-k8s`。[docs/decisions.md](docs/decisions.md)「メモリを 32GB に合わせる」)。
  そのあと、まだ BestEffort のアプリ(adguardhome・auth・netbird など)にも requests と limits を足す
- [ ] **メトリクスとアラート**(kube-prometheus-stack、[deploy/monitoring/](deploy/monitoring/application.yaml))。
  段階 1(2026-12-20): 入れて 1 週間、メモリと系列の数を測る。
  段階 2(2026-12-20): Alertmanager を Matrix の部屋 alerts(hookshot の `&slack`)へ。Watchdog で毎日の「無事」の 1 通。外からの監視は UptimeFlare(別)。
  段階 3: cert-manager・VolSync・lvm-localpv の ServiceMonitor、自作のルール(VG の空き・PSI・OOMKilled・CronJob・VolSync の最終成功)、blackbox。
  段階 4: ops の notify を消す
- [ ] (いつか)小さいサーバ(Talos)に NetBird の入口を任せる。ノードが止まっていても外から AMT に届くようになる

## ノード main(HP Z440)

| | |
| --- | --- |
| CPU・メモリ | Xeon E5-2696 v4(22 コア)、DDR4 Registered 8GB × 4 = 32GB(Samsung M393A1G43DB1-CRC。2026-11-20 に 48GB から減った。上限の決め方は [docs/decisions.md](docs/decisions.md)「メモリを 32GB に合わせる」。Registered 専用・8 スロット。挿す順はサービスガイドの 66 ページ: CPU に近い 7・8 番を空ける) |
| ディスク | SATA の Radeon R7 447GB(`/dev/sda`)。EPHEMERAL 64GiB と、残りを VG `data`(thin プール `data_thinpool` は VG の 90%)。[docs/decisions.md](docs/decisions.md) の「組んだ形」 |
| GPU | **Intel Arc A310 を常設**(Xeon E5 は内蔵 GPU が無く、**Z440 は GPU が無いと POST しない**)。extension は `siderolabs/i915` と、HuC を読む `siderolabs/mei`(`xe` とは両方入れない)。QSV の ICQ は AV1・H.264 で通り、H.265 は VA-API に回る |
| NIC | 内蔵の I218-LM(`eno1`、`48:0f:cf:67:0d:4e`)だけを使う(HP 361T は 2026-12-17 から使わない)。名前ではなく元の MAC で `LinkAliasConfig` の別名 `nic0` を付け、DL360 の MAC と `\|\|` で並べてある。AMT もこの口に乗る |
| ほか | PT3(`siderolabs/dvb-pt3`)、B-CAS のカードリーダー(GemPC Twin)。起動は UEFI・CSM 無効・セキュアブート無効、After Power Loss = On |

**ファームで踏んだこと**(2026-10-31。BIOS 02.62、ME 9.1.45.3000)

- 古い BIOS は Arc を初期化できずに止まる(白い LED だけ、ビープ無し)。BIOS を上げるまでは補助電源の要らない古いグラボで作業する
- **02.62 は USB から起動できない**(F9 の一覧が空。Esc の BIOS の更新だけは USB を読む)。ISO や UEFI シェルは **DVD**(El Torito の UEFI イメージ)で起動する
- ME の更新(`FwUpdLcl.efi`、SoftPaq sp90102)は v2 の UEFI シェルだと `Error 8714` になり、**EDK1 の v1 のシェル(`Shell_Full.efi`)から動かすと通る**。
  v2 のシェルで `connect -r` → `map -r` すると USB も見えるので、v1 のシェルを USB に置いて起動する。`-generic` は無い。終わったら電源コードを抜いて入れ直す。
  9.1.37 以前は AMT にパスワード無しで入れる(CVE-2017-5689)
- 入れ直しのあとに直したもの: 存在しない NIC の sysctl は `KernelParamSpecController` を止める、xfs は 300MB 未満を作れない、
  OpenEBS LVM は `shared: "yes"` が無いと 2 つ目の Pod がマウントできない(バックアップの Pod が止まる)、Talos の防火壁は Pod からの Gateway を捨てる(Cilium の Host Firewall にした)

## AMT

Z440 は Intel AMT 9.x(ME 9.1)を持つ。OS が止まっていても**電源の操作・シリアルコンソール(SOL)・ISO をつなぐ(IDE-R)**が使える。
**画面(KVM)は使えない**(CPU 内蔵の GPU が前提)ので、BIOS とブートメニューは Arc につないだモニタで見る。

- **場所**: AMT は内蔵の I218-LM(`eno1` = `nic0`)にしか乗らない。10.0.0.3(2026-12-17 から。それまでは 10.10.0.3)。作業用 PC から直接届く
- **設定(MEBx。起動中に Ctrl+P)**: IPv4 は固定で 10.0.0.3/24・ゲートウェイ 10.0.0.1(住所を変えるときは MEBx で打ち直す)、IPv6 は無効、SOL と IDE-R は有効、Network Access は Activate、
  User Consent はなし、電源は「ON in S0, ME Wake in S3, S4-5」。パスワードは Infisical に置いていた(2026-11-02 にやめた)
- **守り**: パスワード 1 つで電源もコンソールも握れるので**家の外に出さない**(外からの入口は中継 VM の DNAT で、ノードの決まったポートだけなので当たらない)。
  口は 16992・16993(管理)と 16994・16995(SOL・IDE-R)。ノード自身からは自分の AMT に届かない
- **つなぎ方**: Windows は Intel の [Device Management Toolkit の Console](https://github.com/device-management-toolkit/console)(`console_windows_x64.exe`。常駐させない)。
  だめなら [MeshCentral](https://github.com/Ylianst/MeshCentral) を一時的に。Linux は `amtterm`(SOL)と `amttool`(電源)
- **SOL**: ポートは `ttyS0`(ME の KT、PCI 00:16.3)。schematic の `extraKernelArgs` に `console=tty0 console=ttyS0,115200n8`(後に書いた ttyS0 が `/dev/console`)。
  出るのはこの schematic で起動したときだけで、ISO の maintenance mode は出ない

**別名(`LinkAliasConfig`)を別の NIC に付け替えると、古い NIC の住所と接続経路が残る。** `AddressSpec` の名前(`nic0/10.10.0.4/24`)が同じなので
Talos が消さない。#667 では古い経路が先に当たり、10.10 から一切届かなくなった。hostNetwork・`NET_ADMIN` の使い捨ての Pod で
`ip addr del 10.10.0.4/24 dev ens3f1` をして直した(再起動でも直る)。付け替える前に別の道(作業用 PC を eno1 に直につなぐなど)を用意しておく
(docs/move-2026-12.md「届かないとき」)。

## 済んだこと(記録)

- **AMT を使えるようにした(2026-11-01)。** 10.10.0.3(2026-12-17 から 10.0.0.3)で電源と SOL(`ttyS0`)。`eno1` を 10.10 側に回し(#667)、MEBx を設定して、
  schematic に `console=` を足した(#670)。iLO の記述を直した
- **バックアップを k8up から VolSync に替えた(2026-11-01)。** PVC ごとにスナップショットから restic で R2 へ([deploy/volsync/](deploy/volsync/))。
  戻すのは VolSync の populator(PVC を作ると R2 の最新から埋まる。2026-11-02)。見張りと etcd は [deploy/backup/](deploy/backup/)。k8up と pg_dump・tar のサイドカーはやめた。
  k8up の頃のリポジトリ(R2 のバケットの根)と Matrix の PVC の `backups/` も同じ日に消した(VolSync からの全件の取り出し確認が通ったあと)
- **HP Z440 へ移した(2026-10-31)。** DL360 の SSD を移して Talos を入れ直し、PV を restic から戻した。PV の置き場を OpenEBS LVM LocalPV にし
  (#649〜#656)、ノードの防火壁を Cilium の Host Firewall に(#658。経緯は [bootstrap/talos.md](bootstrap/talos.md))、Arc の HuC を読めるようにした(#659)
- **Talos へ移した(2026-10-17)。** git から建て直し、PV を restic から戻した([recovery/README.md](recovery/README.md))
- **バックアップと復元の確認を自動に。** PVC と etcd を日次、月次の取り出し確認、machine config は PR ごとに QEMU で起動([deploy/backup/README.md](deploy/backup/README.md)。初めは k8up、2026-11-01 から VolSync)
- **PT3 の付け直し(pt3-rebind)を外した(2026-10-29)。** 並び順を守る PR([siderolabs/talos#14652](https://github.com/siderolabs/talos/pull/14652))は
  「カーネルが必要な時に読み込む形にすべき」(smira)として閉じられ、その実装 [siderolabs/talos#14724](https://github.com/siderolabs/talos/pull/14724) が
  v1.15.0-alpha.2 に入った。#607 で `kernel.modules` を `earth-pt3` だけにし、alpha.2(Kubernetes 1.37.2)に上げて、
  tc90522・qm1d1c0042・mxl301rf が自動で読まれてチューナー 4 つ(adapter0〜3 と frontend0)が付くのを確かめた
