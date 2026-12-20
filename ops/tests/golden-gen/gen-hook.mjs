// hook の golden を作る (oven/bun:1.5 の中で)。  bun gen-hook.mjs <hook.mjs>
// 移す前の hook.mjs を DRY_RUN で立て、決まった要求を順に送って、答えとログ (時刻を除く) を Golden/hook/all に書く。
// 要求は requests.json (署名もここで付ける。C# の試験は同じバイトを送る)
import { createHmac } from "node:crypto";
import { writeFileSync } from "node:fs";

const dir = `${import.meta.dir}/../Ops.Tests/Golden/hook/all`;
const GH = "ghsecret", FJ = "fjsecret";
const sign = (s, b) => createHmac("sha256", s).update(b).digest("hex");
const repo = (full_name, default_branch = "main") => ({ full_name, default_branch });
const gh = (event, p, o = {}) => {
  const body = typeof p === "string" ? p : JSON.stringify(p);
  return { method: "POST", path: "/github", headers: { "content-type": "application/json", "x-github-event": event, "x-hub-signature-256": `sha256=${o.sig ?? sign(GH, body)}` }, body };
};
const fj = (headers, p, o = {}) => {
  const body = JSON.stringify(p);
  return { method: "POST", path: "/forgejo", headers: { "content-type": "application/json", ...headers(o.sig ?? sign(FJ, body)) }, body };
};
const reqs = [
  { method: "GET", path: "/healthz", headers: {}, body: "" },
  { method: "GET", path: "/github", headers: {}, body: "" },
  { method: "POST", path: "/other", headers: {}, body: "{}" },
  { method: "POST", path: "/github", headers: { "x-github-event": "push" }, body: "{}" },
  gh("push", { ref: "refs/heads/main", repository: repo("danything/app") }, { sig: "00".repeat(32) }),
  gh("push", "{not json"),
  gh("push", { ref: "refs/heads/main", repository: repo("danything/app"), sender: { login: "5ym" } }),
  gh("push", { ref: "refs/heads/feature", repository: repo("danything/app"), sender: { login: "5ym" } }),
  gh("push", { ref: "refs/heads/main", repository: repo("danything/app"), sender: { login: "doa-renovate[bot]" } }),
  gh("pull_request", { action: "closed", pull_request: { merged: true }, repository: repo("5ym/x"), sender: { login: "5ym" } }),
  gh("pull_request", { action: "closed", pull_request: { merged: false }, repository: repo("5ym/y") }),
  gh("pull_request", { action: "edited", changes: { body: { from: "a" } }, pull_request: { head: { ref: "renovate/all" } }, repository: repo("DANYTHING/app2") }),
  gh("pull_request", { action: "edited", changes: { title: { from: "a" } }, pull_request: { head: { ref: "renovate/all" } }, repository: repo("danything/app3") }),
  gh("pull_request", { action: "opened", pull_request: {}, repository: repo("danything/app") }),
  gh("issues", { action: "edited", changes: { body: {} }, issue: { title: "Dependency Dashboard" }, repository: repo("danything/app") }),
  gh("issues", { action: "edited", changes: { body: {} }, issue: { title: "bug" }, repository: repo("danything/app") }),
  gh("push", { ref: "refs/heads/main", repository: repo("other/x") }),
  gh("push", { ref: "refs/heads/main", repository: {} }),
  fj((s) => ({ "x-gitea-event": "push", "x-gitea-signature": s }), { ref: "refs/heads/master", repository: repo("doa/tool", "master"), sender: { login: "doa-user" } }),
  fj((s) => ({ "x-forgejo-event": "issues", "x-forgejo-signature": s.toUpperCase() }), { action: "edited", changes: { body: {} }, issue: { title: "dependency dashboard" }, repository: repo("doa/tool") }),
  fj((s) => ({ "x-forgejo-event": "push", "x-forgejo-signature": `zz${s}` }), { ref: "refs/heads/main", repository: repo("doa/tool") }),
  fj((s) => ({ "x-forgejo-signature": s }), { ref: "refs/heads/main", repository: repo("doa/tool") }),
  fj((s) => ({ "x-forgejo-event": "push", "x-forgejo-signature": s }), { ref: "refs/heads/main", repository: repo("doa/tool"), sender: { login: "renovate" } }),
];
writeFileSync(`${dir}/requests.json`, JSON.stringify(reqs, null, 1) + "\n");

const p = Bun.spawn(["bun", process.argv[2]], {
  env: { ...process.env, DRY_RUN: "1", DEBOUNCE_MS: "300", POLL_MS: "1000000", GITHUB_WEBHOOK_SECRET: GH, FORGEJO_WEBHOOK_SECRET: FJ },
  stdout: "pipe",
});
const lines = [];
(async () => {
  const dec = new TextDecoder();
  let buf = "";
  for await (const c of p.stdout) {
    buf += dec.decode(c);
    let i;
    while ((i = buf.indexOf("\n")) >= 0) {
      lines.push(buf.slice(0, i).replace(/^\S+ /, ""));
      buf = buf.slice(i + 1);
    }
  }
})();
for (let i = 0; i < 50 && !lines.length; i++) await Bun.sleep(100);
const got = [];
for (const r of reqs) {
  const res = await fetch(`http://127.0.0.1:8080${r.path}`, { method: r.method, headers: r.headers, body: r.method === "GET" ? undefined : r.body });
  got.push({ status: res.status, body: await res.text() });
}
const at = lines.length;
await Bun.sleep(1000);
p.kill();
writeFileSync(`${dir}/expected.json`, JSON.stringify(got, null, 1) + "\n");
const head = lines.slice(0, at).filter((l) => !l.startsWith("待ち受け"));
writeFileSync(`${dir}/expected-log.txt`, [...head, "--- まとめた後 (並びは問わない) ---", ...lines.slice(at).sort()].join("\n") + "\n");
