import { describe, expect, test } from "bun:test";
import { diffStops, rollout, Stop, type Sh } from "./rollout.ts";

const file = (path: string, ...lines: string[]): string =>
  `diff --git a/${path} b/${path}\nindex 1234567..89abcde 100644\n--- a/${path}\n+++ b/${path}\n@@ -3 +3 @@ x\n${lines.join("\n")}\n`;
const cilium = file(
  "bootstrap/cilium-values.yaml",
  "-# version: 1.20.6",
  "+# version: 1.20.7",
);

describe("diffStops", () => {
  test("版の行だけなら通す", () => {
    expect(
      diffStops(
        cilium +
          file(
            "tools/Dockerfile",
            "-ARG KUBECTL_VERSION=v1.38.0",
            "+ARG KUBECTL_VERSION=v1.38.1",
          ) +
          file(
            "bootstrap/storage.yaml",
            "-          image: registry.k8s.io/kubectl:v1.38.0",
            "+          image: registry.k8s.io/kubectl:v1.39.0-rc.1",
          ),
      ),
    ).toEqual([]);
  });

  test.each([
    ["スクリプト", file("bootstrap/render.ts", "-// 1.0.0", "+// 1.0.1")],
    ["ほかの場所", file("deploy/a/b.yaml", "-v: 1.0.0", "+v: 1.0.1")],
    [
      "版のほか",
      file("bootstrap/storage.yaml", "-image: a:v1.0.0", "+image: b:v1.0.1"),
    ],
    ["住所", file("bootstrap/talos.sops.yaml", "-a: 10.0.0.4", "+a: 10.0.0.5")],
    [
      "行を足す",
      file("bootstrap/storage.yaml", "-a: 1.0.0", "+a: 1.0.1", "+b: 1"),
    ],
    ["新しいファイル", cilium.replace(" 100644", "").replace("index", "new")],
    ["空", ""],
    [
      "talosctl",
      file(
        "tools/Dockerfile",
        "-ARG TALOSCTL_VERSION=v1.15.0",
        "+ARG TALOSCTL_VERSION=v1.15.1",
      ),
    ],
  ])("%s は止まる", (_, d) => expect(diffStops(d)).not.toEqual([]));
});

describe("rollout", () => {
  const bot = { login: "doa-renovate[bot]", type: "Bot" };
  const REPO = "danything/gitops";
  const talos = "# renovate: x depName=siderolabs/talos\n# version: v1.15.0\n";

  function world() {
    return {
      pr: {
        state: "open",
        draft: false,
        html_url: "https://example.com/1",
        commits: 1,
        user: bot,
        base: { ref: "main" },
        head: { sha: "aaaaaaaaaa", repo: { full_name: REPO } },
      },
      commits: [
        {
          author: bot,
          committer: { login: "web-flow", type: "User" },
          commit: { verification: { verified: true } },
        },
      ],
      checks: [
        { name: "boot", bucket: "pass" },
        { name: "claude-review", bucket: "pass" },
        { name: "up", bucket: "skipping" },
      ],
      comments: [
        { user: { login: "claude[bot]", type: "Bot" }, body: "問題なし" },
      ],
      ancestor: 0,
      talos,
      diff: cilium,
      main: "bbbbbbbbbb",
      plan: 0,
      apply: 0,
      merge: 0,
      state: "MERGED",
      /** 計画が済んだときに起きること */
      afterPlan: (): void => {},
    };
  }
  type World = ReturnType<typeof world>;

  function run(args: string[], change: (w: World) => void = () => {}) {
    const w = world();
    change(w);
    const log: string[] = [];
    const sh: Sh = (cmd) => {
      const c = cmd.join(" ");
      const ok = (out: unknown = "", code = 0) => ({
        code,
        out: typeof out === "string" ? out : JSON.stringify(out),
      });
      if (c.endsWith("--admin bootstrap/apply.ts")) {
        log.push("plan");
        w.afterPlan();
        return ok("", w.plan);
      }
      if (c.endsWith("--admin bootstrap/apply.ts --yes")) {
        log.push("apply");
        return ok("", w.apply);
      }
      if (c.startsWith("gh pr merge")) {
        log.push(c);
        return ok("", w.merge);
      }
      if (c.startsWith("git worktree")) log.push(cmd[2]!);
      if (c.includes(" checkout ")) log.push(c);
      if (c.startsWith("gh pr view")) return ok(w.state);
      if (c.startsWith("gh pr checks")) return ok(w.checks, 1);
      if (c.includes("/commits?")) return ok(w.commits);
      if (c.includes("issues/1/comments")) return ok(w.comments);
      if (c.includes("pulls/1/comments")) return ok([]);
      if (c === `gh api repos/${REPO}/pulls/1`) return ok(w.pr);
      if (c.startsWith("git merge-base")) return ok("", w.ancestor);
      if (c.startsWith("git show origin/main")) return ok(talos);
      if (c.startsWith("git show")) return ok(w.talos);
      if (c.startsWith("git diff --name-only"))
        return ok("bootstrap/cilium-values.yaml\n");
      if (c.startsWith("git diff")) return ok(w.diff);
      if (c.startsWith("git rev-parse")) return ok(w.main);
      return ok();
    };
    let error = "";
    try {
      rollout(sh, args, "/tmp/w");
    } catch (e) {
      if (!(e instanceof Stop)) throw e;
      error = e.message;
    }
    return { log, error };
  }

  const checkout =
    "git -C /tmp/w checkout -q aaaaaaaaaa -- bootstrap/cilium-values.yaml";
  const merge = `gh pr merge 1 -R ${REPO} --squash --match-head-commit aaaaaaaaaa`;

  test("番号なしは main。マージはしない", () => {
    expect(run([])).toEqual({ log: ["add", "plan", "remove"], error: "" });
    expect(run(["--yes"])).toEqual({
      log: ["add", "plan", "apply", "remove"],
      error: "",
    });
  });

  test("PR は計画 → 当てる → マージの順", () => {
    expect(run(["1"])).toEqual({
      log: ["add", checkout, "plan", "remove"],
      error: "",
    });
    expect(run(["1", "--yes"])).toEqual({
      log: ["add", checkout, "plan", "apply", merge, "remove"],
      error: "",
    });
  });

  test.each<[string, (w: World) => void]>([
    ["閉じている", (w) => (w.pr.state = "closed")],
    ["draft", (w) => (w.pr.draft = true)],
    ["fork", (w) => (w.pr.head.repo.full_name = "a/gitops")],
    ["main 宛てでない", (w) => (w.pr.base.ref = "x")],
    ["人の PR", (w) => (w.pr.user = { login: "a", type: "User" })],
    [
      "人のコミット",
      (w) => (w.commits[0]!.author = { login: "a", type: "User" }),
    ],
    [
      "署名の無いコミット",
      (w) => (w.commits[0]!.commit.verification.verified = false),
    ],
    ["CI の途中", (w) => (w.checks[2]!.bucket = "pending")],
    ["CI の失敗", (w) => (w.checks[2]!.bucket = "fail")],
    ["boot が無い", (w) => w.checks.shift()],
    ["CI が無い", (w) => (w.checks = [])],
    ["遅れている", (w) => (w.ancestor = 1)],
    ["Talos の版", (w) => (w.talos = talos.replace("15", "16"))],
    ["余計な変更", (w) => (w.diff = file("a.ts", "-1.0.0", "+1.0.1"))],
    ["要確認", (w) => (w.comments[0]!.body = "要確認: x")],
    ["レビューが無い", (w) => (w.comments = [])],
  ])("%s なら何もしない", (_, change) => {
    const r = run(["1", "--yes"], change);
    expect(r.log).toEqual([]);
    expect(r.error).toContain("#1 は当てられない");
  });

  test("--reviewed は「要確認」だけを通す", () => {
    const note = (w: World) => (w.comments[0]!.body = "要確認: x");
    expect(run(["1", "--yes", "--reviewed"], note).log).toContain(merge);
  });

  test("計画の間に PR か main が動いたら当てない", () => {
    for (const change of [
      (w: World) => (w.pr.head.sha = "cccccccccc"),
      (w: World) => (w.main = "dddddddddd"),
    ]) {
      const r = run(["1", "--yes"], (w) => {
        w.afterPlan = () => void change(w);
      });
      expect(r.log).toEqual(["add", checkout, "plan", "remove"]);
      expect(r.error).toContain("変えていない");
    }
  });

  test("計画や当てるのに失敗したらマージしない", () => {
    expect(run(["1", "--yes"], (w) => (w.plan = 1)).log).not.toContain("apply");
    for (const [code, text] of [
      [1, "クラスタは変えていない"],
      [2, "node bootstrap/rollout.ts --yes"],
    ] as const) {
      const r = run(["1", "--yes"], (w) => (w.apply = code));
      expect(r.log).toEqual(["add", checkout, "plan", "apply", "remove"]);
      expect(r.error).toContain(text);
    }
  });

  test("マージだけ失敗したら、はっきり言う", () => {
    const r = run(["1", "--yes"], (w) => {
      w.merge = 1;
      w.state = "OPEN";
    });
    expect(r.error).toContain("クラスタは新しい、main は古い");
  });

  test("知らない旗は断る", () => {
    expect(run(["1", "--force"]).error).toContain("使い方");
  });
});
