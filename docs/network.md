# 構成図

家のネットワークとクラスタの図は、ここだけに置く。**構成を変えたら、ここも直す。**

## 今

```mermaid
flowchart TB
  user["外の利用者"] --> cf["Cloudflare"]
  user -->|"直接つなぐ名前"| vm["中継 VM (Azure)<br/>DNAT + SNAT"]

  subgraph lan["家の LAN 10.0.0.0/24"]
    pocket["ルーター .1<br/>Rakuten WiFi Pocket 5G (CGNAT)"]
    dev["PC .2・プリンター .20・ほかの端末"]
    subgraph node["ノード main (Z440・Talos) .4"]
      tunnel["cloudflared"]
      gw["Gateway doany<br/>443・全部の名前"]
      direct["Gateway doany-direct<br/>4443・直接つなぐ名前だけ"]
      ports["AdGuard Home 853<br/>LiveKit 8443-8446"]
      dns["AdGuard Home<br/>DNS・DHCP"]
      apps["アプリ"]
    end
  end

  cf -->|"Cloudflare Tunnel"| tunnel --> gw --> apps
  vm -->|"WireGuard (wg0)"| direct --> apps
  vm -->|"WireGuard (wg0)"| ports
  dev --> gw
  dev -.->|"DNS・DHCP"| dns
  pocket ---|"USB か有線"| node
  pocket ---|"Wi-Fi"| dev
```

- Tunnel と WireGuard は家の側から張るので、CGNAT でも受けられる。実際の通信はどちらもルーターを通る
- NetBird の端末は、LAN の端末と同じく Gateway `doany` に入る
- くわしくは、ルーターと LAN は [router.md](router.md)、外からの入口は [relay.md](relay.md)

## ルーター PC を置いたあと(まだ作っていない)

```mermaid
flowchart TB
  net["インターネット・ひかり電話"] --- onu["ONU"]

  subgraph pc["ルーター PC (Talos・クラスタのワーカー)"]
    nic1["NIC1<br/>ホストの IP なし"]
    openwrt["OpenWrt (Talos の VM)<br/>経路・NAT・ファイアウォール・DHCP"]
    subgraph k8s["k8s"]
      koukan["koukan"]
      adguard["AdGuard Home"]
    end
    nic2["LAN 側の NIC (ブリッジ)"]
  end

  onu ---|"Cat6A"| nic1
  nic1 ---|"インターネット"| openwrt
  nic1 ---|"電話だけ"| koukan
  openwrt --- nic2
  koukan ---|"内線"| nic2
  adguard --- nic2
  nic2 ---|"DAC"| z440["ノード main (Z440)"]
  nic2 --- ap["アクセスポイント"]
  ap ---|"Wi-Fi"| dev["PC・スマホ・プリンター"]
```

外からの入口は、Cloudflare を通す名前は今と同じ Cloudflare Tunnel、直接つなぐ名前は固定 IP を OpenWrt が受けてノード main へ転送する(中継 VM は要らなくなる)。理由・止まるもの・決まっていないことは [router-pc.md](router-pc.md)。
