#!/usr/bin/env bun
// machine config を当て、中のマニフェストまでクラスタに届ける。引数なしは計画だけ、--yes で当てる。コンテナの中で動き、
// ふだんは rollout.ts が呼ぶ(talos.md「当て方」)。
// 描いたものと dry-run の差分は秘密を含むので、出すのは名前だけ。置き場は /dev/shm。talosctl の出力は hide() を通す。

import { existsSync, mkdtempSync, readFileSync, rmSync } from "node:fs";
import { join, resolve } from "node:path";
import { firstComment, renovateVersion } from "./render.ts";

type Obj = Record<string, unknown>;
type Workload = {
  kind: string;
  metadata: { name: string; generation: number };
  spec: { replicas?: number };
  status?: Record<string, number>;
};
type Pod = {
  metadata: { annotations?: Record<string, string> };
  status: { conditions?: { type: string; status: string }[] };
};
type Node = {
  metadata: { name: string };
  status: {
    nodeInfo: { kubeletVersion: string };
    conditions: { type: string; status: string }[];
  };
};
export class Stop extends Error {}
/** 終了コード。当て始める前に止まったら 1、あとなら 2(rollout.ts が見る) */
let exitCode = 1;

const isObj = (x: unknown): x is Obj => typeof x === "object" && x !== null;
export const parseDocs = (text: string): Obj[] =>
  [Bun.YAML.parse(text)].flat().filter(isObj);
const docId = (d: Obj): string =>
  [d.kind ?? "v1alpha1", d.name].filter(Boolean).join("/");

/** 違う文書の名前。v1alpha1 は `machine.sysctls` のように 2 段目まで */
export function changed(old: Obj[], now: Obj[]): string[] {
  const diff = (a: Obj, b: Obj, name: (k: string) => string): string[] =>
    [...new Set([...Object.keys(a), ...Object.keys(b)])]
      .filter((k) => !Bun.deepEquals(a[k], b[k]))
      .map(name);
  const byId = (docs: Obj[]): Obj =>
    Object.fromEntries(docs.map((d) => [docId(d), d]));
  const [a, b] = [byId(old), byId(now)];
  return diff(a, b, (k) => k).flatMap((id) => {
    if (id !== "v1alpha1") return [id];
    const [x, y] = [a[id], b[id]].map((v) => (isObj(v) ? v : {})) as [Obj, Obj];
    return diff(x, y, (k) => k).flatMap((k) =>
      isObj(x[k]) && isObj(y[k]) ? diff(x[k], y[k], (s) => `${k}.${s}`) : [k],
    );
  });
}

// Talos の config/types/network の文書と、Pod の網・v1alpha1 の網
const NETWORK =
  /^(BGP|Blackhole|Bond|Bridge|DHCP|Dummy|Ethernet|HCloud|HTTPProbe|Hostname|KubeFlannel|KubeNetwork|KubeSpan|Layer2|Link|MacVLAN|Network|Resolver|Routing|StaticHost|TCPProbe|TimeSync|VLAN|VRF|VXLAN|Veth|Wireguard|machine\.network)/;
// 動いたまま効くと分かっているもの。Talos 1.14 からは再起動が要る変更も黙って受け取るので、ここに無いものは止める。
// UnattendedInstallConfig はインストールのときだけ読まれる(版と schematic。別に知らせる)
const LIVE =
  /^(Kube(?!Etcd|.*CAConfig|ServiceAccount|Prism)\w*Config|FilesystemTrimConfig|WorkloadResourceConfig|UnattendedInstallConfig|machine\.(sysctls|registries))(\/|$)/;

/** 当てずに止まる理由 */
export function gate(names: string[], from: string, to: string): string[] {
  const minor = (v: string): number[] =>
    /^v(\d+)\.(\d+)\./.exec(v)?.slice(1).map(Number) ?? [NaN, NaN];
  const [f, t] = [minor(from), minor(to)];
  const step = t[1]! - f[1]!;
  const net = names.filter((n) => NETWORK.test(n));
  const rest = names.filter((n) => !NETWORK.test(n) && !LIVE.test(n));
  return [
    ...(f[0] !== t[0] || !(step === 0 || step === 1)
      ? [
          `Kubernetes は ${from} から ${to} へ一度に上げられない(マイナーは 1 つずつ)`,
        ]
      : []),
    ...(net.length
      ? [
          `ネットワークが変わる(${net.join("、")})。先に bootstrap/apply.sh --mode=try で試す(talos.md「ネットワークを変えたとき」)`,
        ]
      : []),
    ...(rest.length
      ? [
          `再起動しないと効かないかもしれない(${rest.join("、")})。確かめてから bootstrap/apply.sh で当てる(talos.md「再起動が要るもの」)`,
        ]
      : []),
  ];
}

/** マニフェストの文書。List は中身に開く(Talos も開いて持つ) */
export const manifestDocs = (text: string): Obj[] =>
  parseDocs(text).flatMap((d) =>
    /List$/.test(String(d.kind)) && Array.isArray(d.items) ? d.items : [d],
  );

/**
 * 描いたもの(Bun が読む)とノードの中身(Talos が読む)が同じか。読み方の違いは同じと見る:
 * 0400 は Talos では 256。文書の最後のブロックの末尾の改行は Talos では落ちる
 */
export function same(want: unknown, have: unknown): boolean {
  if (typeof want === "number" && typeof have === "number")
    return want === have || parseInt(String(want), 8) === have;
  if (typeof want === "string" && typeof have === "string")
    return want.replace(/\n$/, "") === have.replace(/\n$/, "");
  if (!isObj(want) || !isObj(have)) return want === have;
  const keys = Object.keys(want);
  return (
    Array.isArray(want) === Array.isArray(have) &&
    keys.length === Object.keys(have).length &&
    keys.every((k) => k in have && same(want[k], have[k]))
  );
}

/** ノードにまだ届いていないマニフェストの名前(消えるはずのものも)。`have` は `talosctl get manifests -o json` */
export function pending(want: Map<string, Obj[]>, have: string): string[] {
  const node = new Map<string, unknown>();
  for (const x of have.split(/(?<=^\})\n(?=\{)/m).filter((s) => s.trim())) {
    const { metadata, spec } = JSON.parse(x);
    // 99- は inlineManifests と externalManifests。ほかは Talos が自分で作る
    if (metadata.id.startsWith("99-")) node.set(metadata.id.slice(3), spec);
  }
  return [
    ...[...want].filter(([n, d]) => !same(d, node.get(n))).map(([n]) => n),
    ...[...node.keys()].filter((n) => !want.has(n)),
  ];
}

/** 出力から消す値: Secret の中身と、名前が鍵らしいもの。複数行のものは 1 行ずつ */
export function secretsOf(docs: Obj[]): string[] {
  const found = new Set<string>();
  const add = (v: unknown): void => {
    if (isObj(v)) return Object.values(v).forEach(add);
    if (typeof v !== "string") return;
    for (const s of [v, Buffer.from(v, "base64").toString()])
      for (const l of s.split("\n"))
        if (l.trim().length >= 6) found.add(l.trim());
  };
  const walk = (o: Obj): void => {
    if (o.kind === "Secret") [o.data, o.stringData].forEach(add);
    for (const [k, v] of Object.entries(o)) {
      if (typeof v === "string") {
        if (/(key|token|secret|password)$/i.test(k)) add(v);
      } else if (isObj(v)) walk(v);
    }
  };
  for (const d of docs) {
    walk(d);
    if (typeof d.manifest === "string") manifestDocs(d.manifest).forEach(walk);
  }
  return [...found].sort((a, b) => b.length - a.length);
}

/** 値を伏せる。`…` は Go の YAML のエラーが値の頭を引用する形 */
export const hide = (text: string, secrets: string[]): string =>
  secrets
    .reduce((t, s) => t.replaceAll(s, "<伏せた>"), text)
    .replace(/`[^`\n]*`/g, "<伏せた>");

/** 揃っていない Deployment・DaemonSet・StatefulSet(`kubectl get deploy,ds,sts -o json`) */
export function notReady(items: Workload[]): string[] {
  return items
    .filter((o) => {
      const s = o.status ?? {};
      const ds = o.kind === "DaemonSet";
      const want = ds ? s.desiredNumberScheduled : (o.spec.replicas ?? 1);
      const updated = ds ? s.updatedNumberScheduled : s.updatedReplicas;
      const ready = ds ? s.numberReady : s.readyReplicas;
      return (
        s.observedGeneration !== o.metadata.generation ||
        (updated ?? 0) < want ||
        (ready ?? 0) < want
      );
    })
    .map((o) => `${o.kind}/${o.metadata.name}`);
}

/**
 * API サーバが Talos の描いた今の設定で動いているか。`want` は StaticPod の注釈で、設定・証明書を変えると版が進む。
 * 古い Pod も止まるまでは Ready なので、Ready だけでは見分けられない
 */
export function apiServerLeft(
  want: Record<string, string>,
  pods: Pod[],
): string[] {
  if (!pods.length) return ["つながらない。入れ替えの途中"];
  if (
    pods.some((p) =>
      Object.entries(want).some(([k, v]) => p.metadata.annotations?.[k] !== v),
    )
  )
    return ["まだ古い Pod"];
  return pods.every((p) =>
    p.status.conditions?.some((c) => c.type === "Ready" && c.status === "True"),
  )
    ? []
    : ["新しい Pod が Ready でない"];
}

/** `upgrade-k8s --dry-run` の出力から、当たっていないものの名前。終わると消える Job はいつも出るので除く */
export function unsynced(out: string): string[] {
  const all = [...out.matchAll(/^ < (\w+) ([A-Z]\w+\/[\w.:/-]+)$/gm)];
  if (!all.length)
    throw new Stop("upgrade-k8s --dry-run の出力を読めない(形が変わった?)");
  return all
    .filter((m) => m[1] !== "unchanged" && !m[2]!.startsWith("Job/"))
    .map((m) => m[2]!);
}

async function run(
  cmd: string[],
  env: Record<string, string> = {},
): Promise<{ code: number; out: string; err: string }> {
  const p = Bun.spawn(cmd, {
    env: { ...process.env, ...env },
    stdin: "ignore",
    stdout: "pipe",
    stderr: "pipe",
  });
  const [out, err] = await Promise.all([
    new Response(p.stdout).text(),
    new Response(p.stderr).text(),
  ]);
  return { code: await p.exited, out, err };
}

async function main(yes: boolean): Promise<void> {
  const seconds = Number(process.env.ROLLOUT_TIMEOUT ?? 300);
  const work = mkdtempSync("/dev/shm/rollout.");
  process.on("exit", () => rmSync(work, { recursive: true, force: true }));
  for (const s of ["SIGINT", "SIGTERM"] as const)
    process.on(s, () => process.exit(130));

  // CI は VM に合わせて直したものを CONFIG で渡す
  let file = process.env.CONFIG;
  if (!file) {
    file = join(work, "c", "controlplane.yaml");
    const r = await run(["./bootstrap/render.ts", join(work, "c")], {
      TMPDIR: work,
    });
    if (r.code !== 0 || !existsSync(file))
      throw new Stop(
        "描けなかった(回線が切れただけなら打ち直す)。理由は `tools/t sh -c 'TMPDIR=/dev/shm bootstrap/render.ts /dev/shm/c'` で見る",
      );
  }
  const now = parseDocs(readFileSync(file, "utf8"));
  const secrets = secretsOf(now);
  const must = async (what: string, ...cmd: string[]): Promise<string> => {
    const r = await run(cmd);
    if (r.code !== 0)
      throw new Stop(`${what}に失敗した: ${hide(r.err.trim(), secrets)}`);
    return r.out;
  };
  /** 空になるまで待つ。時間切れなら残りの名前を付けて止まる */
  const until = async (
    what: string,
    left: () => Promise<string[]>,
    limit = seconds,
  ): Promise<void> => {
    const end = Date.now() + limit * 1000;
    for (;;) {
      const l = await left();
      if (!l.length) return console.log(`ok: ${what}`);
      if (Date.now() > end)
        throw new Stop(`${what}: ${limit} 秒待っても揃わない(${l.join("、")})`);
      await Bun.sleep(Math.min(5000, seconds * 100));
    }
  };

  // 計画
  const src = readFileSync("bootstrap/talos.sops.yaml", "utf8");
  const to = renovateVersion(src, "kubernetes/kubernetes");
  const talos = renovateVersion(src, "siderolabs/talos");
  const schematic = firstComment(src, "schematic");
  const endpoint = process.env.GITOPS_EP
    ? `https://${process.env.GITOPS_EP}:6443`
    : String(now.find((d) => d.kind === "KubeClusterConfig")?.endpoint ?? "");
  if (!to || !talos || !endpoint.startsWith("https://"))
    throw new Stop("Kubernetes・Talos の版か endpoint を読めない");
  const old = parseDocs(
    await must(
      "今の machine config の読み取り(tools/t --admin が要る)",
      ...["talosctl", "get", "machineconfig", "v1alpha1"],
      ...["-o", "jsonpath={.spec}"],
    ),
  );
  const from: string = JSON.parse(
    await must("API サーバの版の読み取り", "kubectl", "version", "-o", "json"),
  ).serverVersion.gitVersion;
  const isManifest = (d: Obj): boolean =>
    /^Kube(Inline|External)ManifestConfig$/.test(String(d.kind));
  const want = new Map<string, Obj[]>();
  for (const d of now.filter(isManifest)) {
    // raw.githubusercontent.com はたまに数十秒 503 を返すので、長めにやり直す
    const text = d.url
      ? await must(
          `${d.name} の取得`,
          ...["curl", "-fsSL", "--retry", "8", "--retry-all-errors"],
          String(d.url),
        )
      : String(d.manifest);
    want.set(String(d.name), manifestDocs(text));
  }
  const left = async (): Promise<string[]> =>
    pending(
      want,
      await must(
        "ノードのマニフェストの読み取り",
        ...["talosctl", "get", "manifests", "-o", "json"],
      ),
    );
  const names = changed(old, now);
  const list = (l: string[]): string => l.join("、") || "なし";
  console.log(`Kubernetes: ${from} → ${to}`);
  console.log(`machine config で変わる文書: ${list(names)}`);
  console.log(`ノードに届いていないマニフェスト: ${list(await left())}`);
  // 前回 upgrade-k8s の前で止まっていると、上の 2 つは「なし」でもここに残る。出力は差分の中身を含むので名前だけ
  const upgrade = [
    "talosctl",
    "upgrade-k8s",
    "--to",
    to,
    "--endpoint",
    endpoint,
  ];
  const dryRun = await run([
    ...upgrade,
    "--dry-run",
    "--pre-pull-images=false",
  ]);
  if (dryRun.code !== 0) throw new Stop("upgrade-k8s --dry-run に失敗した");
  console.log(
    `クラスタに当たっていないもの: ${list(unsynced(dryRun.out + dryRun.err))}`,
  );

  const running = /Server:[\s\S]*?Tag:\s*(\S+)/.exec(
    await must("Talos の版の読み取り", "talosctl", "version"),
  )?.[1];
  const ext = await must(
    "拡張の読み取り",
    ...["talosctl", "get", "extensions", "-o", "json"],
  );
  if (running !== talos || !ext.includes(schematic))
    console.log(
      `別に talosctl upgrade が要る: Talos ${running} → ${talos}${ext.includes(schematic) ? "" : "、schematic も違う"}(talos.md「Talos 本体」)`,
    );

  const stops = gate(names, from, to);
  if (stops.length) throw new Stop(stops.join("\n"));
  if (!yes) return console.log("計画だけ。何も変えていない");

  const apiServer = (): Promise<string> =>
    must(
      "StaticPod の読み取り",
      ...["talosctl", "get", "staticpod", "kube-apiserver"],
      ...["-o", "jsonpath={.spec.metadata.annotations}"],
    );
  const before = await apiServer();

  // 当てる
  exitCode = 2;
  await must(
    "machine config を当てるの",
    ...["talosctl", "apply-config", "--mode=no-reboot", "-f", file],
  );
  console.log("ok: machine config を当てた");
  await until("ノードのマニフェストが描いたものと同じ", left);

  const get = async <T>(...args: string[]): Promise<T[]> => {
    const r = await run([
      ...["kubectl", "get", "--request-timeout=10s", ...args, "-o", "json"],
    ]);
    return r.code === 0 ? JSON.parse(r.out).items : [];
  };
  // API サーバの設定が変わると Pod が入れ替わり、その間 6443 は落ちる。kubelet は古い Pod の片付けの前に
  // PVC を 1 つずつ API に聞いて時間切れを待つので、PVC の数だけ延びる(2026-12-27 は 6 分)
  const touched = names.some((n) =>
    /^Kube(APIServer|Auth|Admission|AuditPolicy)/.test(n),
  );
  await until(
    "API サーバが新しい設定で動いている",
    async () => {
      const now = await apiServer();
      if (touched && now === before)
        return ["Talos が Pod をまだ描き直していない"];
      return apiServerLeft(
        JSON.parse(now),
        await get<Pod>(
          "pods",
          "-n",
          "kube-system",
          "-l",
          "k8s-app=kube-apiserver",
        ),
      );
    },
    seconds * 3,
  );
  const up = Bun.spawn(upgrade, {
    stdin: "ignore",
    stdout: "pipe",
    stderr: "pipe",
  });
  let log = "";
  const show = async (s: ReadableStream<Uint8Array>): Promise<void> => {
    const dec = new TextDecoder();
    let rest = "";
    const line = (l: string): void => {
      log += `${l}\n`;
      console.log(`  ${hide(l, secrets)}`);
    };
    for await (const c of s) {
      const l = (rest + dec.decode(c, { stream: true })).split("\n");
      rest = l.pop()!;
      l.forEach(line);
    }
    if (rest) line(rest);
  };
  await Promise.all([show(up.stdout), show(up.stderr)]);
  if ((await up.exited) !== 0)
    throw new Stop(
      `upgrade-k8s に失敗した${/immutable/.test(log) ? "。終わった Job が残っているなら、その Job を消して打ち直す(talos.md「当て方」)" : ""}`,
    );
  console.log("ok: upgrade-k8s");

  // 確認。API サーバが入れ替わった直後の失敗は、待ちの中でやり直す
  await until(`ノードが Ready で ${to}`, async () => {
    const nodes = await get<Node>("nodes");
    if (!nodes.length) return ["API"];
    return nodes
      .filter(
        (n) =>
          n.status.nodeInfo.kubeletVersion !== to ||
          !n.status.conditions.some(
            (c) => c.type === "Ready" && c.status === "True",
          ),
      )
      .map((n) => n.metadata.name);
  });
  // cilium は kube-system
  for (const ns of ["kube-system", "argocd", "cert-manager"])
    await until(`${ns} の Pod が揃っている`, async () => {
      const w = await get<Workload>("deploy,ds,sts", "-n", ns);
      return w.length ? notReady(w) : ["API"];
    });
  const dry = await run([
    ...["talosctl", "apply-config", "--dry-run", "--mode=no-reboot"],
    ...["-f", file],
  ]);
  // talosctl は結果を標準エラーに出す
  if (dry.code !== 0 || !/No changes\./.test(dry.out + dry.err))
    throw new Stop("当てたのに machine config の差分が残っている");
  console.log("ok: machine config に差分は残っていない");
}

if (import.meta.main) {
  process.chdir(resolve(import.meta.dir, ".."));
  const args = process.argv.slice(2);
  try {
    if (args.some((a) => a !== "--yes"))
      throw new Stop("使い方: tools/t --admin bootstrap/apply.ts [--yes]");
    await main(args.includes("--yes"));
  } catch (e) {
    // 知らない例外は中身に値を含むかもしれないので、種類だけ出す
    console.error(
      `止めた: ${e instanceof Stop ? e.message : `思わぬ失敗 (${(e as Error).name})`}`,
    );
    process.exit(exitCode);
  }
}
