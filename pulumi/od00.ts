// OD00(作業用の Windows の PC。2026-12 から厚木)の mado を外から開く入口 `amd.doany.io`。
// 厚木の回線は受けの口が無いので Cloudflare Tunnel を使う。コネクタは OD00 の Windows のサービス cloudflared、
// mado も OD00 の Windows のサービス(MSI)で `"tls": "proxy"` の http 127.0.0.1:8080 だけで待つ(../deploy/mado/README.md「OD00」)。
//
// **秘密を state に入れない。** tunnelSecret を渡さず Cloudflare に作らせ、トークンも読まない(data source で読むと state に入る)。
// トークンは Cloudflare の画面(Networking → Tunnels → `od00`)から取り、OD00 で `cloudflared service install` に渡す。

import * as cloudflare from "@pulumi/cloudflare";

const accountId = process.env.CLOUDFLARE_ACCOUNT_ID;
if (!accountId) throw new Error("CLOUDFLARE_ACCOUNT_ID が要る");
const zoneId = process.env.CLOUDFLARE_ZONE_ID;
if (!zoneId) throw new Error("CLOUDFLARE_ZONE_ID が要る");

const tunnel = new cloudflare.ZeroTrustTunnelCloudflared("od00", { accountId, name: "od00", configSrc: "cloudflare" });

new cloudflare.ZeroTrustTunnelCloudflaredConfig("od00", {
  accountId,
  tunnelId: tunnel.id,
  source: "cloudflare",
  config: {
    ingresses: [
      { hostname: "amd.doany.io", service: "http://127.0.0.1:8080" },
      { service: "http_status:404" },
    ],
  },
});

// ワイルドカード(home.doany.io)より明示のレコードが勝つ
new cloudflare.DnsRecord("amd", {
  zoneId,
  name: "amd.doany.io",
  type: "CNAME",
  content: tunnel.id.apply((id) => `${id}.cfargotunnel.com`),
  proxied: true,
  ttl: 1,
});
