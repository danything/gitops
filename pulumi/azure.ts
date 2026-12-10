// 家の入口の中継 VM(Azure)。家の回線が受けの口の無い CGNAT(楽天モバイル)の間、直接つなぐ名前
// (nb・ah・fj・lk・dp・*.s など、`home.doany.io` への CNAME)を、固定の公開 IP を持つ VM で受けて家へ渡す。
// Web の apex と 1 段の proxied な名前は Cloudflare Tunnel のまま(tunnel.ts)。手順は ../docs/relay.md。
//
//   客 ─ VM の公開 IP(v4 / v6)─ nftables で DNAT + SNAT ─ WireGuard(家から張る)─ ノード main
//
// - **NetBird は使わない。** NetBird の管理サーバー(nb)がこの入口の向こうにあるので、互いに頼り合う形になる
// - **送り元は VM で SNAT する**(家からは全部 VM の wg のアドレスから来たように見える)。保つのは後回し
// - 外に出すのは TCP 443・853・8443 と UDP 443・853・8443-8446 だけ(docs/router.md の表)。3129 と 6443 は出さない
// - 22 は開けない。VM の管理は Azure の Run Command と serial console(SSH は wg の中からだけ受ける)
//
// `doany-cloudflare:relay` が true のときだけ作る(既定は作らない。サブスクリプションが無くても preview が通る)。

import * as compute from "@pulumi/azure-native/compute";
import * as network from "@pulumi/azure-native/network";
import * as resources from "@pulumi/azure-native/resources";
import * as pulumi from "@pulumi/pulumi";

const config = new pulumi.Config();
export const relayEnabled = config.getBoolean("relay") ?? false;

// WireGuard のアドレス。**host-firewall が「内側」と見なす 10/8・100.64/10・fc00::/7(と AdGuard が 53 番を通す
// 172.16/12・192.168/16)の外から取る。** VM で SNAT するので、外からの通信は全部この VM のアドレスから家に来る。
// 内側のアドレスにすると、外の誰もが家の LAN と同じ扱いになり、Talos の API・kubelet・平文の 53 番まで届いてしまう。
// どちらもインターネットに経路の無いベンチマーク用(RFC 2544 の 198.18.0.0/15、RFC 5180 の 2001:2::/48)。
// 家の側(../bootstrap/talos.sops.yaml の WireguardConfig)と同じ値にする
export const WG = {
  port: 51820,
  vm4: "198.18.0.1",
  home4: "198.18.0.2",
  prefix4: 30,
  vm6: "2001:2::1",
  home6: "2001:2::2",
  prefix6: 64,
  // 家は楽天モバイルの回線から張る。モバイルの経路は 1500 より小さいことがあるので低めにし、TCP は MSS も絞る
  mtu: 1380,
} as const;

// DNAT するポート。家の中(ノードの wg のアドレス)でも同じ番号で受ける
const TCP_PORTS = ["443", "853", "8443"];
const UDP_PORTS = ["443", "853", "8443-8446"];

const LOCATION = "japaneast";
// 12 か月の無料枠(750 時間/月)に入る Arm のサイズ。B1s は新しいサブスクリプションでは作れない(../docs/relay.md「費用」)
const VM_SIZE = "Standard_B2pts_v2";

let relayIPv4: pulumi.Output<string> | undefined;
let relayIPv6: pulumi.Output<string> | undefined;

if (relayEnabled) {
  // VM の WireGuard の秘密鍵(state には暗号化されて入る)と、家の側の公開鍵。作り方は README.md「中継 VM」
  const wgPrivateKey = config.requireSecret("relayWireguardPrivateKey");
  const homePublicKey = config.require("relayHomePublicKey");
  // Azure の Linux VM は鍵かパスワードのどちらかが要る。22 は外に開けないので、実際に使うのは wg の中からだけ
  const sshPublicKey = config.require("relaySshPublicKey");

  const rg = new resources.ResourceGroup("relay", { resourceGroupName: "doany-relay", location: LOCATION });
  const common = { resourceGroupName: rg.name, location: LOCATION };

  const vnet = new network.VirtualNetwork("relay", {
    ...common,
    virtualNetworkName: "relay",
    addressSpace: { addressPrefixes: ["10.88.0.0/24", "fd88:88:88::/48"] },
    // サブネットはここに書く(別のリソースにすると VNet の更新のたびに消し合う)。IPv6 のサブネットは /64 ちょうど
    subnets: [{ name: "relay", addressPrefixes: ["10.88.0.0/26", "fd88:88:88::/64"] }],
  });

  const rule = (name: string, priority: number, protocol: string, ports: string[]) => ({
    name,
    priority,
    direction: "Inbound",
    access: "Allow",
    protocol,
    sourceAddressPrefix: "*",
    sourcePortRange: "*",
    destinationAddressPrefix: "*",
    destinationPortRanges: ports,
  });
  // Standard の公開 IP は、NSG で許したものしか通さない。ここに無いもの(22 も)は既定の DenyAllInBound で止まる
  const nsg = new network.NetworkSecurityGroup("relay", {
    ...common,
    networkSecurityGroupName: "relay",
    securityRules: [
      rule("wireguard", 100, "Udp", [String(WG.port)]),
      rule("dnat-tcp", 110, "Tcp", TCP_PORTS),
      rule("dnat-udp", 120, "Udp", UDP_PORTS),
    ],
  });

  // Standard は静的だけ。v6 は無料、v4 は無料枠の外(../docs/relay.md「費用」)。
  // **VM を作り直しても IP は残る**(別のリソース)。消すと DNS と LiveKit の node_ip の書き直しになるので protect
  const ip = (version: "IPv4" | "IPv6") =>
    new network.PublicIPAddress(
      `relay-${version.toLowerCase()}`,
      {
        ...common,
        publicIpAddressName: `relay-${version.toLowerCase()}`,
        sku: { name: "Standard" },
        publicIPAllocationMethod: "Static",
        publicIPAddressVersion: version,
      },
      { protect: true },
    );
  const ip4 = ip("IPv4");
  const ip6 = ip("IPv6");

  const subnetId = vnet.subnets.apply((s) => s?.[0]?.id ?? "");
  const nic = new network.NetworkInterface("relay", {
    ...common,
    networkInterfaceName: "relay",
    networkSecurityGroup: { id: nsg.id },
    // IPv4 の設定が 1 つは要る(主)。v6 は 2 つめ
    ipConfigurations: [
      { name: "ipv4", primary: true, privateIPAddressVersion: "IPv4", subnet: { id: subnetId }, publicIPAddress: { id: ip4.id } },
      { name: "ipv6", privateIPAddressVersion: "IPv6", subnet: { id: subnetId }, publicIPAddress: { id: ip6.id } },
    ],
  });

  const cloudInit = pulumi.all([wgPrivateKey]).apply(([privateKey]) =>
    renderCloudInit({ privateKey, homePublicKey }),
  );

  // customData を変えると VM は作り直しになる(IP・NIC は残る)
  new compute.VirtualMachine(
    "relay",
    {
      ...common,
      vmName: "relay",
      hardwareProfile: { vmSize: VM_SIZE },
      storageProfile: {
        // Debian 13 の Arm 版(Bpsv2 は Gen2 だけ。https://wiki.debian.org/Cloud/MicrosoftAzure)
        imageReference: { publisher: "Debian", offer: "debian-13", sku: "13-arm64", version: "latest" },
        // 無料枠は P6(64 GiB の Premium SSD)2 台まで。イメージの既定の大きさのままだと P6 に当たらない
        osDisk: {
          name: "relay-os",
          createOption: "FromImage",
          managedDisk: { storageAccountType: "Premium_LRS" },
          diskSizeGB: 64,
          deleteOption: "Delete",
        },
      },
      osProfile: {
        computerName: "relay",
        adminUsername: "doany",
        customData: pulumi.secret(cloudInit.apply((s) => Buffer.from(s).toString("base64"))),
        linuxConfiguration: {
          disablePasswordAuthentication: true,
          ssh: { publicKeys: [{ path: "/home/doany/.ssh/authorized_keys", keyData: sshPublicKey }] },
        },
      },
      networkProfile: { networkInterfaces: [{ id: nic.id, primary: true }] },
      // serial console に要る(保存先は Azure 持ち)
      diagnosticsProfile: { bootDiagnostics: { enabled: true } },
    },
    { replaceOnChanges: ["osProfile.customData"] },
  );

  relayIPv4 = ip4.ipAddress.apply((a) => a ?? "");
  relayIPv6 = ip6.ipAddress.apply((a) => a ?? "");
}

// dns.ts が `home.doany.io` に書く。LiveKit の node_ip(../deploy/matrix/livekit.yaml)にも手で写す
export { relayIPv4, relayIPv6 };

export function renderCloudInit({ privateKey, homePublicKey }: { privateKey: string; homePublicKey: string }): string {
  const wg0 = `[Interface]
Address = ${WG.vm4}/${WG.prefix4}, ${WG.vm6}/${WG.prefix6}
ListenPort = ${WG.port}
MTU = ${WG.mtu}
PrivateKey = ${privateKey}

# 家(ノード main)。家が張りに来るので Endpoint は書かない(楽天モバイルの CGNAT で、家の住所は変わる)
[Peer]
PublicKey = ${homePublicKey}
AllowedIPs = ${WG.home4}/32, ${WG.home6}/128
`;

  const tcp = TCP_PORTS.join(", ");
  const udp = UDP_PORTS.join(", ");
  const nft = `#!/usr/sbin/nft -f
flush ruleset

table inet relay {
	# 外(eth0)から来た 443・853・8443 などを家の wg のアドレスへ。ポートはそのまま
	chain prerouting {
		type nat hook prerouting priority dstnat; policy accept;
		iifname "wg0" return
		fib daddr type local meta nfproto ipv4 tcp dport { ${tcp} } dnat ip to ${WG.home4}
		fib daddr type local meta nfproto ipv4 udp dport { ${udp} } dnat ip to ${WG.home4}
		fib daddr type local meta nfproto ipv6 tcp dport { ${tcp} } dnat ip6 to ${WG.home6}
		fib daddr type local meta nfproto ipv6 udp dport { ${udp} } dnat ip6 to ${WG.home6}
	}

	# 最初は送り元を VM の wg のアドレスにする(家の帰りの経路を wg に向けるため)。送り元を保つのは後回し
	chain postrouting {
		type nat hook postrouting priority srcnat; policy accept;
		oifname "wg0" ct status dnat masquerade
	}

	chain forward {
		type filter hook forward priority filter; policy drop;
		# wg の MTU が小さいので MSS を合わせる
		tcp flags syn tcp option maxseg size set rt mtu
		ct state established,related accept
		oifname "wg0" ct status dnat accept
	}

	# VM 自身が受けるもの。22 は wg の中からだけ(NSG でも開けていない)
	chain input {
		type filter hook input priority filter; policy drop;
		ct state established,related accept
		ct state invalid drop
		iif "lo" accept
		meta l4proto { icmp, ipv6-icmp } accept
		udp dport ${WG.port} accept
		iifname "wg0" tcp dport 22 accept
		# DHCPv6(Azure は v6 の住所を DHCPv6 で配る)
		udp sport 547 udp dport 546 accept
	}
}
`;

  // all.forwarding=1 にすると eth0 が RA を無視して v6 の既定経路が消えるので accept_ra=2
  const sysctl = `net.ipv4.ip_forward = 1
net.ipv6.conf.all.forwarding = 1
net.ipv6.conf.eth0.accept_ra = 2
`;

  // 再起動は 04:00 JST(VM は UTC)
  const apt = `Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "19:00";
`;
  const auto = `APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";
`;

  const file = (path: string, content: string, permissions = "0644") =>
    `  - path: ${path}\n    permissions: "${permissions}"\n    content: |\n${content.replace(/^/gm, "      ").replace(/ +$/gm, "")}`;

  return `#cloud-config
package_update: true
package_upgrade: true
packages:
  - wireguard-tools
  - nftables
  - unattended-upgrades
write_files:
${file("/etc/wireguard/wg0.conf", wg0, "0600")}
${file("/etc/nftables.conf", nft, "0755")}
${file("/etc/sysctl.d/90-relay.conf", sysctl)}
${file("/etc/apt/apt.conf.d/52relay-reboot", apt)}
${file("/etc/apt/apt.conf.d/20auto-upgrades", auto)}
runcmd:
  - sysctl --system
  - systemctl enable --now nftables
  - systemctl enable --now wg-quick@wg0
  - systemctl enable --now unattended-upgrades
`;
}
