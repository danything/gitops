// doany.io の DNS のうち ExternalDNS が作らないものと、ゾーンの設定・ルール。
// アプリごとの名前は ExternalDNS、家の IP(`home.doany.io` の A / AAAA)は cloudflare-ddns が持つ
// (中継 VM に切り替えたら、ここが VM の公開 IP を書く。下の `home`)。

import * as cloudflare from "@pulumi/cloudflare";
import * as pulumi from "@pulumi/pulumi";

import { relayEnabled, relayIPv4, relayIPv6 } from "./azure.ts";
import { tunnelId } from "./tunnel.ts";

const zoneId = process.env.CLOUDFLARE_ZONE_ID;
if (!zoneId) throw new Error("CLOUDFLARE_ZONE_ID が要る");

const record = (key: string, args: Omit<cloudflare.DnsRecordArgs, "zoneId">, importId?: string) =>
  new cloudflare.DnsRecord(key, { zoneId, ...args }, importId ? { import: `${zoneId}/${importId}` } : undefined);

// --- Web ---------------------------------------------------------------------------------------
// 家の IP(proxied ではない)。直接つなぐ名前をここへ向ける(docs/router.md「家の IP の名前」)
const HOME = "home.doany.io";

// `home.doany.io` の A / AAAA を誰が持つか。Pulumi.prod.yaml の `home` で切り替える(../docs/relay.md)
//   ddns: cloudflare-ddns(家の IP。ここには書かない)。relay: 中継 VM の公開 IP(azure.ts)をここで書く。
// **relay にする PR では cloudflare-ddns の Application も外す**(両方が書くと取り合いになり、家の古い AAAA が残る)
const home = new pulumi.Config().get("home") ?? "ddns";
if (home !== "ddns" && home !== "relay") throw new Error(`home は ddns か relay: ${home}`);
if (home === "relay") {
  if (!relayEnabled || !relayIPv4 || !relayIPv6) throw new Error("home: relay には relay: true(中継 VM)が要る");
  record("home-a", { name: HOME, type: "A", content: relayIPv4, proxied: false, ttl: 300 });
  record("home-aaaa", { name: HOME, type: "AAAA", content: relayIPv6, proxied: false, ttl: 300 });
}

// Cloudflare を通す名前の行き先は Cloudflare Tunnel(tunnel.ts)。直接つなぐ名前だけが `home.doany.io` に来る
const TUNNEL = pulumi.interpolate`${tunnelId}.cfargotunnel.com`;
// apex は CNAME(Cloudflare が平らにして A / AAAA で返す)。A / AAAA が残っていると作れない(docs/router.md「家の IP の名前」)
record("apex", { name: "doany.io", type: "CNAME", content: TUNNEL, proxied: true, ttl: 1 });
// **Cloudflare を通すのが基本。** 名前を足すだけで Cloudflare とトンネルを通って家に来る。
// 通さないものは個別に proxied ではないレコードを持つ: HTTPRoute のあるもの(nb・ah・fj・lk・dp など)は
// ExternalDNS が `cloudflare-proxied: "false"` の注釈から作り、無いものは下に明示する(deploy/external-dns/README.md)
record("wildcard", { name: "*.doany.io", type: "CNAME", content: TUNNEL, proxied: true, ttl: 1 }, "22d196005f64645eca6bccefd4e3fdee");

// Cloudflare を通さない名前のうち、HTTPRoute が無い(= ExternalDNS が作れない)もの。ワイルドカードを proxied に
// するので、明示しないと Cloudflare に吸われる(deploy/external-dns/README.md)
//   ks: API サーバ。6443 は Cloudflare が通さないポート(CI の cilium-drift.yml が使う)
//   px: 3proxy。hostPort の 3129 に直接来る
//   *.s: 2 段の名前(deploy/auth の sub)。Cloudflare の無料の証明書は 1 段しか守れない
//   nb.origin・sn.origin: NetBird の DNS の中の nb.doany.io と sn.doany.io の行き先(pulumi/netbird.ts)。2 段なので NetBird の
//     ゾーンのワイルドカードに当たらない。sn.origin だけは proxied(sn は Cloudflare を通らないと 403。証明書は sn.doany.io の名前で出る)
record("ks", { name: "ks.doany.io", type: "CNAME", content: HOME, proxied: false, ttl: 1 });
record("px", { name: "px.doany.io", type: "CNAME", content: HOME, proxied: false, ttl: 1 });
record("wildcard-s", { name: "*.s.doany.io", type: "CNAME", content: HOME, proxied: false, ttl: 1 });
record("nb-origin", { name: "nb.origin.doany.io", type: "CNAME", content: HOME, proxied: false, ttl: 1 });
record("sn-origin", { name: "sn.origin.doany.io", type: "CNAME", content: TUNNEL, proxied: true, ttl: 1 });

// 証明書を出してよい認証局は Let's Encrypt だけ(Universal SSL のぶんは Cloudflare が自分で足す)
record("caa-issue", { name: "doany.io", type: "CAA", ttl: 1, data: { flags: 0, tag: "issue", value: "letsencrypt.org" } });
record("caa-issuewild", { name: "doany.io", type: "CAA", ttl: 1, data: { flags: 0, tag: "issuewild", value: "letsencrypt.org" } });

// --- メール(Exchange Online)----------------------------------------------------------------------
// DNSSEC に対応した MX(Enable-DnssecForVerifiedDomain で払い出された)。DANE はこれで効く
record("mx-dnssec", { name: "doany.io", type: "MX", content: "doany-io.o-v1.mx.microsoft", priority: 0, ttl: 3600 });
record("autodiscover", { name: "autodiscover.doany.io", type: "CNAME", content: "autodiscover.outlook.com", proxied: false, ttl: 3600 }, "93eb5f05c05d9ca6ae8239cad26089e2");
// 送るのは Exchange だけ(アプリも deploy/smtp-relay → Graph の sendMail で Exchange から出る)なので -all
record("spf", { name: "doany.io", type: "TXT", content: "v=spf1 include:spf.protection.outlook.com -all", ttl: 3600 }, "05522a739cbd45b787b93f1a700b8916");
// DKIM。行き先は Get-DkimSigningConfig の Selector1CNAME / Selector2CNAME。明示しないとワイルドカードに吸われる
record("dkim-selector1", { name: "selector1._domainkey.doany.io", type: "CNAME", content: "selector1-doany-io._domainkey.doany.q-v1.dkim.mail.microsoft", proxied: false, ttl: 3600 });
record("dkim-selector2", { name: "selector2._domainkey.doany.io", type: "CNAME", content: "selector2-doany-io._domainkey.doany.q-v1.dkim.mail.microsoft", proxied: false, ttl: 3600 });
// 集計の報告(rua)は info@ に来る
record("dmarc", { name: "_dmarc.doany.io", type: "TXT", content: "v=DMARC1; p=reject; rua=mailto:info@doany.io", ttl: 1 }, "b1a49318efbb097555b43fede5e26697");

// Cloudflare から送るメール(Email Service の Email Sending。今は UptimeFlare の通知 ../uptimeflare/)。
// 送り元は cf.doany.io(Cloudflare が使う名前。用途はローカル部で分ける)。doany.io の MX・SPF には触らず、
// Cloudflare が cf-bounce.cf.doany.io(MX・SPF)・cf-bounce._domainkey.cf.doany.io(DKIM)・_dmarc.cf.doany.io を足して持つ
new cloudflare.EmailSendingSubdomain("email-sending-cf", { zoneId, name: "cf.doany.io" });
// Workers の無料プランで送れるのは確認済みの宛先だけ。作ると確認のメールが info@ に届き、リンクを押すまで送れない
const accountId = process.env.CLOUDFLARE_ACCOUNT_ID;
if (!accountId) throw new Error("CLOUDFLARE_ACCOUNT_ID が要る");
new cloudflare.EmailRoutingAddress("email-destination-info", { accountId, email: "info@doany.io" });

// MTA-STS(RFC 8461)。方針ファイルは deploy/mta-sts/。**方針を変えたら id も変える**(送り手は id で取り直す)
record("mta-sts", { name: "_mta-sts.doany.io", type: "TXT", content: "v=STSv1; id=20261007T0530", ttl: 3600 });
// TLS-RPT(RFC 8460)。送り手が MTA-STS / DANE で失敗したら、毎日の集計が info@ に届く
record("tls-rpt", { name: "_smtp._tls.doany.io", type: "TXT", content: "v=TLSRPTv1; rua=mailto:info@doany.io", ttl: 3600 });

// --- ドメインの確認 ---------------------------------------------------------------------------------
// Google Search Console のドメインの確認。もう 1 つあった WTZR-… は info@doany.io の分で、Search Console が
// 「未使用の所有権トークン」と出した(その持ち主はもう確認済みの所有者ではない)ので 2026-10-25 に外した
record("google-site-verification-2", { name: "doany.io", type: "TXT", content: "google-site-verification=py7V3FVpxDREahHV8QWIHKhJMU8hVUGVwHznj-HRiCU", ttl: 3600 }, "4465983a89e131cf6be2170696ac44f8");
// GitHub の組織 danything のドメインの確認
record("github-verification", { name: "_gh-danything-o.doany.io", type: "TXT", content: '"f39e74c26c"', ttl: 1 }, "71200b09aa051711661e46f5f2e95b60");

// --- ゾーンの設定(Cloudflare を通す名前にだけ効く)-----------------------------------------------
// 取り込まずに書く(PATCH なので同じ。security_header を import するとプロバイダーが nil pointer で落ちる)
const setting = (settingId: string, value: unknown) =>
  new cloudflare.ZoneSetting(`setting-${settingId}`, { zoneId, settingId, value });

setting("ssl", "strict");
setting("always_use_https", "on");
setting("min_tls_version", "1.2");
// HSTS。サブドメインは含めない(直接つなぐアプリにはここの設定が届かない)
setting("security_header", {
  strict_transport_security: { enabled: true, max_age: 31536000, include_subdomains: false, preload: false, nosniff: true },
});

// --- sonae の公開用(sn.doany.io)のルール ---------------------------------------------------------
// ゾーンの Ruleset は phase ごとに 1 つ。同じ phase のルールを足すときは、ここの rules に足す(README.md「DNS とゾーンの設定」)
const sonaePublic = 'http.host eq "sn.doany.io"';

// Cloudflare を通った印。無い要求は sonae が断る。値が config に無い間は作らない
const sonaeFrontSecret = new pulumi.Config().getSecret("sonaeFrontSecret");
if (sonaeFrontSecret) {
  new cloudflare.Ruleset("request-headers", {
    zoneId,
    name: "request headers",
    kind: "zone",
    phase: "http_request_late_transform",
    rules: [
      {
        ref: "sonae_public_front",
        description: "sonae の公開用: Cloudflare を通った印",
        expression: sonaePublic,
        action: "rewrite",
        actionParameters: { headers: { "x-sonae-front": { operation: "set", value: sonaeFrontSecret } } },
      },
    ],
  });
}

// 地図の下地(gsi-vector)は外す: Cloudflare は覚える要求の Range を落として全体を取りに行くが、sonae は Range の無い要求を断る。
// 既定では HTML・JSON と /api を覚えない。覚えてよいかと長さは sonae の Cache-Control で決め、無ければ覚えない(bypass_by_default)
new cloudflare.Ruleset("cache", {
  zoneId,
  name: "cache",
  kind: "zone",
  phase: "http_request_cache_settings",
  rules: [
    {
      ref: "sonae_public_cache",
      description: "sonae の公開用: 画面・/api・/relay・地図の形",
      expression:
        `${sonaePublic} and not starts_with(http.request.uri.path, "/api/stream") and (http.request.uri.path eq "/" ` +
        'or starts_with(http.request.uri.path, "/api/") or starts_with(http.request.uri.path, "/relay/") ' +
        'or starts_with(http.request.uri.path, "/areas/") or starts_with(http.request.uri.path, "/plates/") ' +
        'or starts_with(http.request.uri.path, "/cameras/") or starts_with(http.request.uri.path, "/traveltime/") ' +
        'or starts_with(http.request.uri.path, "/map/")) ' +
        'and not starts_with(http.request.uri.path, "/relay/gsi-vector/")',
      action: "set_cache_settings",
      actionParameters: { cache: true, edgeTtl: { mode: "bypass_by_default" } },
    },
  ],
});
