// machine config と Kubernetes をクラスタに当てる。ホストの node で動く(git・gh の認証を使う。talos.md「当て方」):
//   node bootstrap/rollout.ts [--yes]                          # 今の main。--yes が無ければ計画だけ
//   node bootstrap/rollout.ts <PR 番号> [--yes] [--reviewed]   # Renovate の PR。当てて確かめてからマージまで
// 当てるのは一時の worktree で、コードは main のもの、PR からは版だけを読む。

import { spawnSync } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

export class Stop extends Error {}
export type Result = { code: number; out: string };
/** コマンドを流す。show は画面に出すだけで out は空 */
export type Sh = (cmd: string[], show?: boolean) => Result;

type User = { login: string; type: string } | null;
type Pr = {
  state: string;
  draft: boolean;
  html_url: string;
  commits: number;
  user: User;
  base: { ref: string };
  head: { sha: string; repo: { full_name: string } | null };
};
type Commit = {
  author: User;
  committer: User;
  commit: { verification: { verified: boolean } };
};
type Comment = { user: User; body: string };

const REPO = "danything/gitops";
const BOT = "doa-renovate[bot]";

/** PR の差分(git diff -U0)を見て、版の行だけの変更でない理由を返す */
export function diffStops(diff: string): string[] {
  const stops: string[] = [];
  for (const file of diff.split(/^diff --git /m).slice(1)) {
    const path = /^a\/(\S+) b\/\1\n/.exec(file)?.[1] ?? "";
    // 版を書く行の、版とイメージの digest(ほかの行の住所などは版と見ない)
    const lines = (sign: string): string[] =>
      (
        file
          .split(/^@@.*$/m)
          .slice(1)
          .join("\n")
          .match(/^[-+].*$/gm) ?? []
      )
        .filter((l) => l[0] === sign)
        .map((l) => l.slice(1))
        .map((l) =>
          /^\s*# version: |^ARG \w+_VERSION=|\b(image|tag): /.test(l)
            ? l
                .replace(/\bv?\d+(\.\d+)+(-[0-9a-z.]+)?\b/g, "<版>")
                .replace(/sha256:[0-9a-f]{64}/g, "<digest>")
            : l,
        );
    const [del, add] = [lines("-"), lines("+")];
    if (/^[-+].*(TALOSCTL|schematic)/im.test(file))
      stops.push("Talos 本体か schematic が変わる");
    if (
      !/^(bootstrap\/[\w.-]+\.yaml|tools\/Dockerfile)$/.test(path) ||
      !/^index \S+ \d+$/m.test(file) ||
      !del.length ||
      del.join("\n") !== add.join("\n")
    )
      stops.push(`版のほかも変わる(${path || "名前の変更"})`);
  }
  return stops.length || diff ? [...new Set(stops)] : ["差分が無い"];
}

/** `# renovate:` の depName=siderolabs/talos の次の行 */
const talosVersion = (text: string): string =>
  /depName=siderolabs\/talos\s*\n(.*)/.exec(text)?.[1] ?? "";

function must(sh: Sh, ...cmd: string[]): string {
  const r = sh(cmd);
  if (r.code !== 0) throw new Stop(`${cmd.slice(0, 3).join(" ")} に失敗した`);
  return r.out;
}

/** 当ててよい PR か確かめて、見た SHA を返す。1 つでも外れたら止まる */
export function checkPr(sh: Sh, n: string, reviewed: boolean): string {
  const api = <T>(path: string): T =>
    JSON.parse(must(sh, "gh", "api", `repos/${REPO}/${path}`));
  const pr = api<Pr>(`pulls/${n}`);
  const sha = pr.head.sha;
  const stops: string[] = [];
  const need = (ok: boolean, why: string): void => {
    if (!ok) stops.push(why);
  };
  need(pr.state === "open" && !pr.draft, "開いていないか draft");
  need(pr.base.ref === "main", "main 宛てでない");
  need(pr.head.repo?.full_name === REPO, "fork からの PR");
  need(
    pr.user?.login === BOT && pr.user.type === "Bot",
    `作者が ${BOT} でない`,
  );
  // 作者の名前は書き換えられるので、GitHub が App として署名したものだけ信じる
  need(
    pr.commits <= 100 &&
      api<Commit[]>(`pulls/${n}/commits?per_page=100`).every(
        (c) =>
          c.author?.login === BOT &&
          c.committer?.login === "web-flow" &&
          c.commit.verification.verified,
      ),
    `${BOT} のものでないコミットがある`,
  );
  // 失敗や途中のときは終了コードが 0 でないので、出力だけ見る
  const out = sh([
    "gh",
    "pr",
    "checks",
    n,
    "-R",
    REPO,
    "--json",
    "name,bucket",
  ]);
  const checks: { name: string; bucket: string }[] = JSON.parse(
    out.out || "[]",
  );
  const bad = checks.filter((c) => !["pass", "skipping"].includes(c.bucket));
  need(!bad.length, `CI が通っていない(${bad.map((c) => c.name).join("、")})`);
  for (const name of ["boot", "claude-review"])
    need(
      checks.some((c) => c.name === name && c.bucket === "pass"),
      `CI の ${name} が済んでいない`,
    );

  must(sh, "git", "fetch", "-q", "origin", "main", `pull/${n}/head`);
  need(
    sh(["git", "merge-base", "--is-ancestor", "origin/main", sha]).code === 0,
    "main より遅れている。PR の本文の rebase の欄にチェックを付けて、Renovate に作り直させる",
  );
  const diff = ["git", "diff", "--no-ext-diff", "--no-renames", "-U0"];
  need(
    talosVersion(
      must(sh, "git", "show", `${sha}:bootstrap/talos.sops.yaml`),
    ) ===
      talosVersion(
        must(sh, "git", "show", "origin/main:bootstrap/talos.sops.yaml"),
      ),
    "Talos 本体の版が変わる。talosctl upgrade で上げる(talos.md「Talos 本体」)",
  );
  stops.push(...diffStops(must(sh, ...diff, `origin/main...${sha}`)));

  // 「要確認」が問題なしの文にも出るので、機械では決めずに人に見てもらう
  const notes = [
    ...api<Comment[]>(`issues/${n}/comments?per_page=100`),
    ...api<Comment[]>(`pulls/${n}/comments?per_page=100`),
  ].filter((c) => c.user?.login === "claude[bot]");
  need(
    reviewed ||
      (notes.length > 0 && !notes.some((c) => c.body.includes("要確認"))),
    `claude-review に「要確認」があるか、コメントが無い。${pr.html_url} を読んで、よければ --reviewed を付ける`,
  );
  if (stops.length)
    throw new Stop([`#${n} は当てられない`, ...stops].join("\n  - "));
  return sha;
}

export function rollout(sh: Sh, args: string[], dir: string): void {
  const flags = args.filter((a) => a.startsWith("-"));
  const [n, ...more] = args.filter((a) => !a.startsWith("-"));
  if (
    more.length ||
    (n && !/^[1-9]\d*$/.test(n)) ||
    flags.some((f) => !["--yes", "--reviewed"].includes(f))
  )
    throw new Stop(
      "使い方: node bootstrap/rollout.ts [PR 番号] [--yes] [--reviewed]",
    );
  const reviewed = flags.includes("--reviewed");
  let sha = "";
  if (n) sha = checkPr(sh, n, reviewed);
  else must(sh, "git", "fetch", "-q", "origin", "main");
  const main = must(sh, "git", "rev-parse", "origin/main").trim();
  console.log(
    n
      ? `#${n} (${sha.slice(0, 7)}) の版を当てる`
      : `main (${main.slice(0, 7)})`,
  );

  must(sh, "git", "worktree", "add", "-q", "--detach", dir, main);
  try {
    if (n) {
      const names = must(
        sh,
        ...["git", "diff", "--name-only", main, sha, "--", "bootstrap"],
      );
      const files = names.split("\n").filter(Boolean);
      if (!files.length) throw new Stop("bootstrap/ に変更が無い");
      must(sh, "git", "-C", dir, "checkout", "-q", sha, "--", ...files);
    }
    const apply = (...a: string[]): number =>
      sh(
        [
          ...["pwsh", "-NoProfile", "-File", join(dir, "tools", "t.ps1")],
          ...["--admin", "bootstrap/apply.ts", ...a],
        ],
        true,
      ).code;
    if (apply() !== 0) throw new Stop("クラスタは変えていない");
    if (!flags.includes("--yes")) return;

    // 計画の間に PR か main が動いていたら、見たものと違うものを当てることになる
    if (n && checkPr(sh, n, reviewed) !== sha)
      throw new Stop("PR が変わった。クラスタは変えていない");
    if (!n) must(sh, "git", "fetch", "-q", "origin", "main");
    if (must(sh, "git", "rev-parse", "origin/main").trim() !== main)
      throw new Stop("main が進んだ。クラスタは変えていない");

    const code = apply("--yes");
    // apply.ts は、当てる前に止まったときだけ 1
    if (code === 1) throw new Stop("クラスタは変えていない");
    if (code !== 0)
      throw new Stop(
        n
          ? `途中まで当たっているかもしれない。#${n} はマージしていない。原因を見て打ち直すか、main の設定に戻す(Kubernetes のマイナーを上げたあとは戻せない):\n  node bootstrap/rollout.ts --yes`
          : "途中まで当たっているかもしれない。原因を見て打ち直す",
      );
    if (!n) return;

    const merged =
      sh([
        ...["gh", "pr", "merge", n, "-R", REPO],
        ...["--squash", "--match-head-commit", sha],
      ]).code === 0;
    const state = sh([
      ...["gh", "pr", "view", n, "-R", REPO],
      ...["--json", "state", "-q", ".state"],
    ]).out.trim();
    if (!merged || state !== "MERGED")
      throw new Stop(
        `クラスタは新しい、main は古い。#${n} をマージできていない(${state})。当てたのは ${sha}。PR が変わっていなければ手でマージする`,
      );
    console.log(`ok: #${n} をマージした`);
  } finally {
    sh(["git", "worktree", "remove", "--force", dir]);
  }
}

if (import.meta.main) {
  const dir = mkdtempSync(join(tmpdir(), "gitops-rollout-"));
  // Ctrl+C は子が受けて終わる。こちらは残って片付ける
  process.on("SIGINT", () => {});
  try {
    rollout(
      ([cmd, ...args], show) => {
        const r = spawnSync(cmd!, args, {
          cwd: join(import.meta.dirname, ".."),
          encoding: "utf8",
          maxBuffer: 1 << 28,
          stdio: ["ignore", show ? "inherit" : "pipe", "inherit"],
        });
        return { code: r.status ?? 130, out: r.stdout ?? "" };
      },
      process.argv.slice(2),
      dir,
    );
  } catch (e) {
    if (!(e instanceof Stop)) throw e;
    console.error(`止めた: ${e.message}`);
    process.exitCode = 1;
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}
