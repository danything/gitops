import { describe, expect, test } from "bun:test";
import { chmodSync, mkdtempSync, readFileSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import {
  apiServerLeft,
  changed,
  gate,
  hide,
  manifestDocs,
  notReady,
  same,
  secretsOf,
  unsynced,
} from "./apply.ts";
import { renovateVersion } from "./render.ts";

test("changed: 文書の名前だけ。v1alpha1 は 2 段目まで", () => {
  expect(
    changed(
      [
        { machine: { sysctls: { a: "1" }, ca: 1 } },
        { kind: "BondConfig", name: "bond0", mode: 1 },
        { kind: "KubeletConfig", image: "a" },
      ],
      [
        { machine: { sysctls: { a: "2" }, ca: 1 } },
        { kind: "KubeletConfig", image: "a" },
        { kind: "KubeInlineManifestConfig", name: "x", manifest: "" },
      ],
    ),
  ).toEqual([
    "machine.sysctls",
    "BondConfig/bond0",
    "KubeInlineManifestConfig/x",
  ]);
});

describe("gate", () => {
  test.each([
    "KubeInlineManifestConfig/cilium",
    "KubeAuthenticationConfig",
    "KubeletConfig",
    "machine.sysctls",
    "UnattendedInstallConfig",
  ])("%s は通す", (n) => expect(gate([n], "v1.38.0", "v1.39.1")).toEqual([]));

  test.each([
    "BondConfig/bond0",
    "LinkConfig/a",
    "LinkAliasConfig/nic0",
    "WireguardConfig/wg0",
    "KubeNetworkConfig",
    "machine.network",
  ])("%s は try を案内して止まる", (n) =>
    expect(gate([n], "v1.38.0", "v1.38.0")[0]).toContain("--mode=try"),
  );

  test.each([
    "machine.kernel",
    "machine.ca",
    "VolumeConfig/EPHEMERAL",
    "KubeEtcdEncryptionConfig",
    "KubeAPIServerCAConfig",
    "SecurityProfileConfig",
    "NewConfig",
  ])("%s は再起動を疑って止まる", (n) =>
    expect(gate([n], "v1.38.0", "v1.38.0")[0]).toContain("再起動"),
  );

  test.each([
    ["v1.38.0", "v1.40.0"],
    ["v1.38.0", "v1.37.9"],
    ["v1.38.0", "v2.38.0"],
    ["v1.38.0", ""],
  ])("%s → %s は止まる", (a, b) => expect(gate([], a, b)).toHaveLength(1));
});

test("same: YAML 1.1 の 8 進数と、末尾の改行の違いは同じと見る", () => {
  const [d] = manifestDocs("mode: 0400\ndata: |\n  a\n");
  expect(same(d, { mode: 256, data: "a" })).toBe(true);
  expect(same(d, { mode: 257, data: "a" })).toBe(false);
  expect(same(d, { mode: 256, data: "b" })).toBe(false);
  expect(same(d, { mode: 256, data: "a", x: 1 })).toBe(false);
  expect(manifestDocs("kind: List\nitems: [{ a: 1 }]\n---\n# 空\n")).toEqual([
    { a: 1 },
  ]);
});

test("hide: Secret の中身・base64 の両方・鍵らしい名前の値を伏せる", () => {
  const s = secretsOf([
    { kind: "WireguardConfig", privateKey: "wgwgwgwg" },
    {
      kind: "KubeInlineManifestConfig",
      manifest: `kind: Secret\ndata: { a: ${btoa("line-one\nline-two")} }\nstringData: { b: plainplain }\n`,
    },
  ]);
  const out = hide(
    `wgwgwgwg ${btoa("line-one\nline-two")} line-two plainplain \`head...\` ok`,
    s,
  );
  expect(out).toBe("<伏せた> <伏せた> <伏せた> <伏せた> <伏せた> ok");
});

test("notReady: 古い世代と、足りないもの", () => {
  const w = (kind: string, status: Record<string, number>) => ({
    kind,
    metadata: { name: "x", generation: 2 },
    spec: {},
    status,
  });
  const ok = { observedGeneration: 2, updatedReplicas: 1, readyReplicas: 1 };
  expect(notReady([w("Deployment", ok)])).toEqual([]);
  expect(
    notReady([
      w("Deployment", { ...ok, observedGeneration: 1 }),
      w("DaemonSet", {
        observedGeneration: 2,
        desiredNumberScheduled: 1,
        updatedNumberScheduled: 1,
      }),
    ]),
  ).toEqual(["Deployment/x", "DaemonSet/x"]);
});

test("apiServerLeft: 古い Pod は Ready でも待つ", () => {
  const pod = (v: string, status: string) => ({
    metadata: { annotations: { v, other: "x" } },
    status: { conditions: [{ type: "Ready", status }] },
  });
  const left = (...p: ReturnType<typeof pod>[]) => apiServerLeft({ v: "2" }, p);
  expect(left(pod("2", "True"))).toEqual([]);
  expect(left(pod("1", "True"))).toEqual(["まだ古い Pod"]);
  expect(left(pod("2", "False"))).toEqual(["新しい Pod が Ready でない"]);
  expect(left()).toEqual(["つながらない。入れ替えの途中"]);
});

test("unsynced: 名前だけ。差分の中身と Job は出さない", () => {
  expect(
    unsynced(
      " < unchanged Secret/a/b\n < Pruned ClusterRole/x\n < created Job/a/j\n < configured Deployment/a/d\n-  configured: secret\n",
    ),
  ).toEqual(["ClusterRole/x", "Deployment/a/d"]);
  expect(unsynced(" < unchanged Secret/a/b\n")).toEqual([]);
  expect(() => unsynced("updating manifests\n")).toThrow("読めない");
});

// 偽の talosctl・kubectl で通しに流す
describe("apply.ts", () => {
  const src = readFileSync(join(import.meta.dir, "talos.sops.yaml"), "utf8");
  const k8s = renovateVersion(src, "kubernetes/kubernetes");
  const secret = "hunter2-hunter2";
  const config = (image: string): string => `machine: {}
---
kind: KubeClusterConfig
endpoint: https://10.0.0.4:6443
---
kind: KubeInlineManifestConfig
name: x
manifest: |
  kind: Secret
  stringData: { a: ${secret} }
  image: ${image}
`;
  const json = (o: unknown): string => JSON.stringify(o, null, 2);

  function run(opts: {
    args?: string[];
    stuck?: boolean;
    k8sError?: string;
    /** 認証の設定も変え、API サーバの Pod が 古い → つながらない → 新しい と進む。old なら古いまま、unrendered なら描き直されない */
    auth?: "new" | "old" | "unrendered";
    /** 前回 upgrade-k8s の前で止まったあと */
    rerun?: boolean;
  }) {
    const d = mkdtempSync(join(tmpdir(), "apply-"));
    const w = (name: string, text: string): string => {
      writeFileSync(join(d, name), text);
      return join(d, name);
    };
    const auth = (v: number): string =>
      opts.auth ? `---\nkind: KubeAuthenticationConfig\nv: ${v}\n` : "";
    w("old.yaml", opts.rerun ? config("new") : config("old") + auth(1));
    w("new.yaml", config("new") + auth(2));
    const manifest = (image: string): string =>
      json({
        metadata: { id: "99-x" },
        spec: [{ kind: "Secret", stringData: { a: secret }, image }],
      });
    w("m-old", manifest(opts.rerun ? "new" : "old"));
    w("m-new", manifest("new"));
    w("k8s-error", opts.k8sError ?? "");
    for (const v of ["1", "2"])
      w(
        `pod-${v}`,
        json({
          items: [
            {
              metadata: { annotations: { v } },
              status: { conditions: [{ type: "Ready", status: "True" }] },
            },
          ],
        }),
      );
    w("version", json({ serverVersion: { gitVersion: k8s } }));
    w(
      "nodes",
      json({
        items: [
          {
            metadata: { name: "main" },
            status: {
              nodeInfo: { kubeletVersion: k8s },
              conditions: [{ type: "Ready", status: "True" }],
            },
          },
        ],
      }),
    );
    w(
      "workloads",
      json({
        items: [
          {
            kind: "Deployment",
            metadata: { name: "a", generation: 1 },
            spec: {},
            status: {
              observedGeneration: 1,
              updatedReplicas: 1,
              readyReplicas: 1,
            },
          },
        ],
      }),
    );
    // 当てたあと、1 回目の get manifests は古いまま
    w(
      "talosctl",
      `#!/bin/sh
cd ${d}
echo "$*" >> log
case "$*" in
"get machineconfig"*) cat old.yaml ;;
"get manifests"*)
  if [ -e applied ] && [ -e polled ] && [ -z "${opts.stuck ? 1 : ""}" ]; then cat m-new; else cat m-old; fi
  [ ! -e applied ] || touch polled ;;
"get staticpod"*) if [ -e applied ] && [ -n "${opts.auth && opts.auth !== "unrendered" ? 1 : ""}" ]; then echo '{"v":"2"}'; else echo '{"v":"1"}'; fi ;;
"get extensions"*) echo '{}' ;;
version*) printf 'Client:\\n\\tTag: v0\\nServer:\\n\\tTag: v0\\n' ;;
"apply-config --dry-run"*) echo 'No changes.' >&2 ;;
apply-config*) touch applied ;;
upgrade-k8s*--dry-run*) printf ' < Pruned ClusterRole/left\n-  a: ${secret}\n' ;;
upgrade-k8s*) cat k8s-error; [ ! -s k8s-error ] ;;
esac
`,
    );
    w(
      "kubectl",
      `#!/bin/sh
cd ${d}
case "$*" in
version*) cat version ;;
*kube-apiserver*)
  echo x >> polls; n=$(wc -l < polls)
  case "${opts.auth ?? ""}$((n))" in
  new2) echo pods-down >> log; exit 1 ;;
  new1|old*) echo pods-old >> log; cat pod-1 ;;
  new*) echo pods-new >> log; cat pod-2 ;;
  *) cat pod-1 ;;
  esac ;;
*nodes*) cat nodes ;;
*) cat workloads ;;
esac
`,
    );
    for (const c of ["talosctl", "kubectl"]) chmodSync(join(d, c), 0o755);
    const p = Bun.spawnSync(
      [process.execPath, "bootstrap/apply.ts", ...(opts.args ?? ["--yes"])],
      {
        cwd: resolve(import.meta.dir, ".."),
        env: {
          ...process.env,
          PATH: `${d}:${process.env.PATH}`,
          CONFIG: join(d, "new.yaml"),
          ROLLOUT_TIMEOUT: "1",
          GITOPS_EP: "",
        },
      },
    );
    const log = readFileSync(join(d, "log"), "utf8");
    const out = `${p.stdout}${p.stderr}`;
    expect(out).not.toContain(secret);
    return { code: p.exitCode, out, log };
  }

  test("引数なしは何も変えない", () => {
    const r = run({ args: [] });
    expect(r.out).toContain("計画だけ");
    expect(r.out).toContain("変わる文書: KubeInlineManifestConfig/x");
    expect(r.out).toContain("別に talosctl upgrade が要る");
    expect(r.code).toBe(0);
    expect(r.out).toContain("当たっていないもの: ClusterRole/left");
    expect(r.log).not.toMatch(/^(apply-config|upgrade-k8s(?!.* --dry-run))/m);
  });

  const upgrade = `upgrade-k8s --to ${k8s} --endpoint https://10.0.0.4:6443`;
  /** 当て始めてからのコマンド */
  const after = (log: string): string[] =>
    log
      .slice(log.indexOf("apply-config"))
      .replace(/ -[fo] .*/g, "")
      .trim()
      .split("\n");

  test("--yes は反映を待ってから、版と endpoint を付けて upgrade-k8s", () => {
    const r = run({});
    expect(r.code).toBe(0);
    expect(after(r.log)).toEqual([
      "apply-config --mode=no-reboot",
      "get manifests",
      "get manifests",
      "get staticpod kube-apiserver",
      upgrade,
      "apply-config --dry-run --mode=no-reboot",
    ]);
  });

  test("API サーバの設定を変えたら、新しい Pod になるまで待つ", () => {
    const r = run({ auth: "new" });
    expect(r.code).toBe(0);
    expect(after(r.log).filter((l) => /^(pods|upgrade)/.test(l))).toEqual([
      "pods-old",
      "pods-down",
      "pods-new",
      upgrade,
    ]);
  });

  test("API サーバが古いままなら upgrade-k8s を流さずに 2 で終わる", () => {
    for (const [auth, text] of [
      ["old", "まだ古い Pod"],
      ["unrendered", "まだ描き直していない"],
    ] as const) {
      const r = run({ auth });
      expect(r.code).toBe(2);
      expect(r.out).toContain(text);
      expect(after(r.log)).not.toContain(upgrade);
    }
  }, 15_000);

  test("差分が無くても upgrade-k8s まで流す", () => {
    const r = run({ rerun: true });
    expect(r.out).toContain("変わる文書: なし");
    expect(r.code).toBe(0);
    expect(after(r.log)).toContain(upgrade);
  });

  test("反映されなければ upgrade-k8s を流さずに 2 で終わる", () => {
    const r = run({ stuck: true });
    expect(r.code).toBe(2);
    expect(r.out).toContain("揃わない(x)");
    expect(after(r.log)).not.toContain(upgrade);
  });

  test("upgrade-k8s の失敗は値を伏せて、immutable は案内する", () => {
    const r = run({ k8sError: `field is immutable: ${secret}\n` });
    expect(r.code).toBe(2);
    expect(r.out).toContain("field is immutable: <伏せた>");
    expect(r.out).toContain("その Job を消して");
  });
});
