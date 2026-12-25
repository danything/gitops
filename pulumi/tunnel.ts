// Cloudflare Tunnel(リモート管理)。Cloudflare を通す名前(apex と `*.doany.io`)の入口。コネクタは deploy/cloudflared/。
//
// **秘密を state に入れない。** tunnelSecret を渡さず Cloudflare に作らせ、トークンも読まない(data source で読むと state に入る)。

import * as cloudflare from "@pulumi/cloudflare";

const accountId = process.env.CLOUDFLARE_ACCOUNT_ID;
if (!accountId) throw new Error("CLOUDFLARE_ACCOUNT_ID が要る");

const tunnel = new cloudflare.ZeroTrustTunnelCloudflared("doany", { accountId, name: "doany", configSrc: "cloudflare" });

// Cilium の Gateway の Service(cilium-gateway-<Gateway の名前>)。HTTPRoute で振り分けるのは今までどおり
const service = "https://cilium-gateway-doany.kube-system.svc.cluster.local:443";
// SNI を要求の Host にする。リスナーが SNI で選ばれ、Let's Encrypt の証明書もそのまま確かめられる
const originRequest = { matchSnItoHost: true };

new cloudflare.ZeroTrustTunnelCloudflaredConfig("doany", {
  accountId,
  tunnelId: tunnel.id,
  source: "cloudflare",
  config: {
    ingresses: [
      { hostname: "doany.io", service, originRequest },
      { hostname: "*.doany.io", service, originRequest },
      { service: "http_status:404" },
    ],
  },
});

export const tunnelId = tunnel.id;
