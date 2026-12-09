// Cloudflare Tunnel(リモート管理)。家に受けの口が無い回線(CGNAT)でも apex と `*.doany.io` を受けるための入口。
// コネクタは deploy/cloudflared/(トークンを入れるまでは deploy/_cloudflared/ で動かしていない)。DNS をトンネルに向けるかは dns.ts の `ingress`(docs/router.md「入口を切り替える」)。
//
// **秘密を state に入れない。** tunnelSecret を渡さず Cloudflare に作らせ、トークンも読まない(data source で読むと state に入る)。
// トークンは Cloudflare の画面から取って deploy/cloudflared/secrets.sops.yaml に入れる。

import * as cloudflare from "@pulumi/cloudflare";

const accountId = process.env.CLOUDFLARE_ACCOUNT_ID;
if (!accountId) throw new Error("CLOUDFLARE_ACCOUNT_ID が要る");

const tunnel = new cloudflare.ZeroTrustTunnelCloudflared("doany", { accountId, name: "doany", configSrc: "cloudflare" });

// Cilium の Gateway の Service(cilium-gateway-<Gateway の名前>)。Envoy が受けて、いつもどおり HTTPRoute で振り分ける
const gateway = "https://cilium-gateway-doany.kube-system.svc.cluster.local:443";
// SNI を要求の Host にする。Gateway のリスナーは SNI で選ばれ、Let's Encrypt の証明書をそのまま確かめられる
const originRequest = { matchSnItoHost: true };

// トンネルに通すのは 1 段の名前だけ。2 段(`*.s` など)と直接つなぐ名前は DNS がトンネルに向かないので来ない
new cloudflare.ZeroTrustTunnelCloudflaredConfig("doany", {
  accountId,
  tunnelId: tunnel.id,
  source: "cloudflare",
  config: {
    ingresses: [
      { hostname: "doany.io", service: gateway, originRequest },
      { hostname: "*.doany.io", service: gateway, originRequest },
      { service: "http_status:404" },
    ],
  },
});

export const tunnelId = tunnel.id;
