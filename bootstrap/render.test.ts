// render.ts の試験。bun test bootstrap(CI は talos-boot が gitops-tools のイメージで流す)
//
// 下の golden は、置き換える前の render.sh と同じ入力で両方を流し、出力が 1 バイトも違わないかを見る。
// 本物の秘密を復号するので手元だけ(tools/t の中で、TMPDIR=/dev/shm に置く)。中身は出さず、ハッシュだけ比べる:
//   git show <render.sh が在った版>:bootstrap/render.sh > .render-golden.sh
//   tools/t sh -c 'TMPDIR=/dev/shm GOLDEN=.render-golden.sh bun test bootstrap; rm .render-golden.sh'

import { describe, expect, test } from "bun:test";
import { createHash } from "node:crypto";
import { copyFileSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import {
  addNamespace,
  check,
  firstComment,
  flatten,
  inline,
  renovateField,
  renovateVersion,
  splitValues,
} from "./render.ts";

const HEAD = `# chart と版
# renovate: datasource=helm depName=argo-cd registryUrl=https://argoproj.github.io/argo-helm
# version: 10.20.12
# renovate: datasource=github-releases depName=siderolabs/talos
# version:   v1.15.0
# schematic: abc
# version: 9.9.9
`;

describe("版を読む", () => {
  test("depName の次の # version:", () => {
    expect(renovateVersion(HEAD, "siderolabs/talos")).toBe("v1.15.0");
    // depName は行の最後のものだけ見る(chart の行は registryUrl が最後なので引かない)
    expect(renovateVersion(HEAD, "argo-cd")).toBe("");
    expect(renovateVersion(HEAD, "kubernetes/kubernetes")).toBe("");
    // 次の行が # version: でなければ空(別の版を掴まない)
    expect(
      renovateVersion("# renovate: depName=x\n# other\n# version: 1\n", "x"),
    ).toBe("");
  });
  test("最初の # version: と # schematic:", () => {
    expect(firstComment(HEAD, "version")).toBe("10.20.12");
    expect(firstComment(HEAD, "schematic")).toBe("abc");
  });
  test("# renovate: の行の depName と registryUrl", () => {
    const src =
      "# renovate: datasource=helm depName=cilium registryUrl=https://helm.cilium.io\n";
    expect(renovateField(src, "depName")).toBe("cilium");
    expect(renovateField(src, "registryUrl")).toBe("https://helm.cilium.io");
  });
});

describe("inline", () => {
  test("4 つ字下げして包む。空行も字下げする", () => {
    expect(inline("x", "a: 1\n\nb: 2\n")).toBe(
      "apiVersion: v1alpha1\nkind: KubeInlineManifestConfig\nname: x\nmanifest: |-\n    a: 1\n    \n    b: 2\n",
    );
  });
  test("最後の改行が無ければ無いまま", () => {
    expect(inline("x", "a: 1")).toEndWith("manifest: |-\n    a: 1");
  });
});

describe("addNamespace", () => {
  const rendered = `---
# Source: a/sa.yaml
apiVersion: v1
kind: ServiceAccount
metadata:
  name: sa
  labels:
    app: a
spec:
  metadata:
    x: 1
---
# Source: a/cr.yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata:
  name: cr
---
# Source: a/cm.yaml
apiVersion: v1
kind: ConfigMap
metadata:
  name: cm
  namespace: other
data:
  namespace: x
---
# Source: a/empty.yaml
`;
  test("namespace の無い名前空間スコープのものにだけ足す", () => {
    expect(addNamespace(rendered, "ns")).toBe(`---
# Source: a/sa.yaml
apiVersion: v1
kind: ServiceAccount
metadata:
  namespace: ns
  name: sa
  labels:
    app: a
spec:
  metadata:
    x: 1
---
# Source: a/cr.yaml
apiVersion: rbac.authorization.k8s.io/v1
kind: ClusterRole
metadata:
  name: cr
---
# Source: a/cm.yaml
apiVersion: v1
kind: ConfigMap
metadata:
  name: cm
  namespace: other
data:
  namespace: x
---
# Source: a/empty.yaml
`);
  });
  test("最後の行に改行を足す", () => {
    expect(addNamespace("kind: Service\nmetadata:\n  name: s", "ns")).toBe(
      "kind: Service\nmetadata:\n  namespace: ns\n  name: s\n",
    );
  });
});

test("splitValues: 2 つめ以降のドキュメントは Secret に分ける", () => {
  expect(
    splitValues("---\na: 1\n---\nkind: Secret\n---\nkind: Secret\n"),
  ).toEqual(["a: 1\n", "kind: Secret\n---\nkind: Secret\n"]);
  expect(splitValues("a: 1\n")).toEqual(["a: 1\n", ""]);
});

test("flatten: エスケープを戻して字下げを落とす", () => {
  expect(flatten('  manifest: "kind: A\\n  x: \\"1\\"\\n"\n')).toBe(
    'manifest: "kind: A\nx: "1"\n"\n',
  );
});

test("check: 足りないものを言う", () => {
  const v = { k8s: "v1", snap: "v8", gwapi: "v1.4", certmgr: "v1.19" };
  expect(() => check("", v, () => "")).toThrow(
    "'kube-apiserver:v1' が生成物に無い",
  );
});

const sha = (f: string): string =>
  createHash("sha256").update(readFileSync(f)).digest("hex");

describe.skipIf(!process.env.GOLDEN)("golden: render.sh と同じ出力", () => {
  test("controlplane.yaml・worker.yaml・標準出力が同じ", async () => {
    // 平文の秘密を置くので tmpfs だけ
    expect(tmpdir()).toStartWith("/dev/shm");
    const root = resolve(import.meta.dir, "..");
    const old = join(root, "bootstrap", ".render-golden.sh");
    const g = mkdtempSync(join(tmpdir(), "golden."));
    copyFileSync(resolve(process.env.GOLDEN!), old);
    try {
      const run = async (cmd: string[], out: string): Promise<string> => {
        const p = Bun.spawn([...cmd, join(g, out)], {
          cwd: root,
          stdout: "pipe",
          stderr: "ignore",
        });
        const text = await new Response(p.stdout).text();
        expect(await p.exited).toBe(0);
        return text.replaceAll(join(g, out), "OUT");
      };
      const a = await run(["sh", old], "a");
      const b = await run(["bun", join(root, "bootstrap", "render.ts")], "b");
      // 中身は出さない(toBe の差分に秘密が出る)
      expect(a === b).toBe(true);
      for (const f of ["controlplane.yaml", "worker.yaml"])
        expect(sha(join(g, "b", f))).toBe(sha(join(g, "a", f)));
    } finally {
      rmSync(g, { recursive: true, force: true });
      rmSync(old, { force: true });
    }
  }, 600_000);
});
