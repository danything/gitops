#!/usr/bin/env bun
// machine config を作る: ./bootstrap/render.ts <出力先>。ふだんは bootstrap/apply.sh が /dev/shm に描いて当てる
// chart の値と版は bootstrap/<name>-values(.sops).yaml、Talos などの版は talos.sops.yaml の先頭のコメントが正本。ここに写さない(../docs/decisions.md)。
// SOPS は自分で復号する。CI は鍵が無いので SECRETS などの env にダミーを渡す。
// 出力は秘密を含み、出力先は丸ごと作り直す。当て方は talos.md。復号したものの置き場は TMPDIR(apply.sh は /dev/shm)。

import { $ } from "bun";
import {
  existsSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";

// helm の描き出しに namespace を補うとき、足さないもの(クラスタスコープ。足すと API が弾く)
const CLUSTER_SCOPED = new Set([
  "Namespace",
  "ClusterRole",
  "ClusterRoleBinding",
  "CustomResourceDefinition",
  "ValidatingWebhookConfiguration",
  "MutatingWebhookConfiguration",
  "APIService",
  "StorageClass",
  "PriorityClass",
  "RuntimeClass",
  "IngressClass",
  "PersistentVolume",
  "ClusterIssuer",
  "CiliumClusterwideNetworkPolicy",
]);

export class RenderError extends Error {}

/** 行に分ける。最後の改行の後ろの空は行に数えない(sed・awk と同じ) */
function lines(text: string): string[] {
  const l = text.split("\n");
  if (l.at(-1) === "") l.pop();
  return l;
}

/** 版のコメント `# renovate: … depName=<dep>` の次の `# version:` の行(Renovate が上げる)。depName で引く */
export function renovateVersion(text: string, dep: string): string {
  let found = false;
  for (const line of lines(text)) {
    if (found) {
      const m = /^# version: *(.*)$/.exec(line);
      return m ? m[1]! : "";
    }
    if (
      line.startsWith("# renovate: ") &&
      line.trim().split(/\s+/).at(-1) === `depName=${dep}`
    )
      found = true;
  }
  return "";
}

/** 最初の `# <key>: ` の行の値(chart の版の `# version:`、Talos の `# schematic:`) */
export function firstComment(text: string, key: string): string {
  const prefix = `# ${key}: `;
  const line = lines(text).find((l) => l.startsWith(prefix));
  return line ? line.slice(prefix.length).replace(/^ */, "") : "";
}

/** `# renovate:` の行の `<key>=値`(chart は depName、repo は registryUrl) */
export function renovateField(text: string, key: string): string {
  // nosemgrep: javascript_dos_rule-non-literal-regexp -- key は呼ぶ側の定数 (depName・registryUrl) だけ
  const re = new RegExp(`^# renovate:.* ${key}=([^ ]*)`);
  return lines(text)
    .flatMap((l) => re.exec(l)?.[1] ?? [])
    .join("\n");
}

/** KubeInlineManifestConfig に包む。中身は 4 つ字下げしたブロック */
export function inline(name: string, manifest: string): string {
  const body = manifest.split("\n");
  const last = body.pop()!;
  return (
    `apiVersion: v1alpha1\nkind: KubeInlineManifestConfig\nname: ${name}\nmanifest: |-\n` +
    body.map((l) => `    ${l}\n`).join("") +
    (last === "" ? "" : `    ${last}`)
  );
}

/** helm の描き出しに namespace を補う(chart によっては書かず、Talos の適用では default に落ちる)。行は全部改行で終える */
export function addNamespace(rendered: string, ns: string): string {
  const out: string[] = [];
  let buf: string[] = [];
  const flush = (): void => {
    if (!buf.length) return;
    const doc = Bun.YAML.parse(buf.join("\n")) as {
      kind?: unknown;
      metadata?: unknown;
    } | null;
    const meta = doc?.metadata;
    const add =
      typeof doc?.kind === "string" &&
      doc.kind !== "" &&
      !CLUSTER_SCOPED.has(doc.kind) &&
      !(meta && typeof meta === "object" && "namespace" in meta);
    const mi = add ? buf.lastIndexOf("metadata:") : -1;
    buf.forEach((l, i) => {
      out.push(l);
      if (i === mi) out.push(`  namespace: ${ns}`);
    });
    buf = [];
  };
  for (const l of lines(rendered)) {
    if (l === "---") {
      flush();
      out.push(l);
    } else buf.push(l);
  }
  flush();
  return out.map((l) => `${l}\n`).join("");
}

/** 1 つめのドキュメント(chart の値)と、2 つめ以降(machine config に別に載せる Secret)に分ける。先頭の `---` は飛ばす */
export function splitValues(text: string): [values: string, secret: string] {
  const v: string[] = [];
  const s: string[] = [];
  let second = false;
  lines(text).forEach((l, i) => {
    if (i === 0 && l === "---") return;
    if (!second && l === "---") second = true;
    else (second ? s : v).push(`${l}\n`);
  });
  return [v.join(""), s.join("")];
}

/** 中身を見るために、生成物のエスケープ(\n と \")を戻して字下げを落とす */
export function flatten(text: string): string {
  return lines(text.replaceAll("\\n", "\n").replaceAll('\\"', '"'))
    .map((l) => `${l.replace(/^ */, "")}\n`)
    .join("");
}

/** コマンドの標準出力を受ける。標準エラーはそのまま流し、失敗したら止める */
async function out(p: ReturnType<typeof $>): Promise<string> {
  const r = await p.nothrow().quiet();
  process.stderr.write(r.stderr);
  if (r.exitCode !== 0)
    throw new RenderError(`コマンドが ${r.exitCode} で終わった`);
  return r.stdout.toString();
}

const read = (f: string): string => readFileSync(f, "utf8");
const encrypted = (text: string): boolean => text.includes("ENC[");

export async function render(
  outDir: string,
  env: Record<string, string | undefined> = process.env,
): Promise<void> {
  const work = mkdtempSync(join(tmpdir(), "render."));
  const cleanup = (): void => rmSync(work, { recursive: true, force: true });
  // 止められたら復号したものを消して 128+シグナルで終わる。走っている helm・talosctl は同じプロセスグループなので
  // 端末の Ctrl-C とコンテナの停止で一緒に止まる
  const onInt = (): never => {
    cleanup();
    process.exit(130);
  };
  const onTerm = (): never => {
    cleanup();
    process.exit(143);
  };
  process.once("SIGINT", onInt).once("SIGTERM", onTerm);
  try {
    await renderIn(work, outDir, env);
  } finally {
    process.off("SIGINT", onInt).off("SIGTERM", onTerm);
    cleanup();
  }
}

async function renderIn(
  work: string,
  outDir: string,
  env: Record<string, string | undefined>,
): Promise<void> {
  const w = (name: string): string => join(work, name);
  // env で渡された平文を使い、無ければ SOPS で復号する(`sops -d` の失敗はそこで止まる)
  const plain = async (
    envName: string,
    sopsFile: string,
    file: string,
  ): Promise<string> => {
    const given = env[envName];
    const text = given ? read(given) : await out($`sops -d ${sopsFile}`);
    if (encrypted(text))
      throw new RenderError(
        `${sopsFile.replace(/^bootstrap\//, "")} に暗号文が残っている`,
      );
    writeFileSync(w(file), text, { mode: 0o600 });
    return w(file);
  };

  const secrets =
    env.SECRETS ||
    (await plain(
      "SECRETS",
      "bootstrap/talos-secrets.sops.yaml",
      "secrets.yaml",
    ));
  // 手で書く部分。password と privateKey の値だけ SOPS で暗号化してある(../.sops.yaml)。CI は ENC をダミーにしたものを渡す
  const controlplane = await plain(
    "CONTROLPLANE",
    "bootstrap/talos.sops.yaml",
    "controlplane.yaml",
  );

  // 版はどれもコメントの `# renovate:` の次の `# version:` の行(Renovate が上げる)
  const talosSrc = read("bootstrap/talos.sops.yaml");
  const vfile = (name: string): string =>
    existsSync(`bootstrap/${name}-values.sops.yaml`)
      ? `bootstrap/${name}-values.sops.yaml`
      : `bootstrap/${name}-values.yaml`;
  const bver = (name: string): string =>
    firstComment(read(vfile(name)), "version");
  const v = {
    talos: renovateVersion(talosSrc, "siderolabs/talos"),
    schematic: firstComment(talosSrc, "schematic"),
    k8s: renovateVersion(talosSrc, "kubernetes/kubernetes"),
    gwapi: renovateVersion(talosSrc, "kubernetes-sigs/gateway-api"),
    snap: renovateVersion(talosSrc, "kubernetes-csi/external-snapshotter"),
    cilium: bver("cilium"),
    certmgr: bver("cert-manager"),
    argocd: bver("argocd"),
    lvm: bver("lvm-localpv"),
  };
  if (Object.values(v).some((x) => !x))
    throw new RenderError(
      "talos.sops.yaml / <name>-values(.sops).yaml の # version: から版を読めなかった",
    );
  console.log(
    `talos=${v.talos} k8s=${v.k8s} gateway-api=${v.gwapi} external-snapshotter=${v.snap}`,
  );
  console.log(
    `cilium=${v.cilium} cert-manager=${v.certmgr} argo-cd=${v.argocd} lvm-localpv=${v.lvm}`,
  );

  // <name>-values.sops.yaml は復号して、2 つめのドキュメント(ArgoCD が復号できない Secret)を分ける。CI は <NAME>_VALUES に平文を渡す
  for (const [name, envName] of [
    ["argocd", "ARGOCD_VALUES"],
    ["cert-manager", "CERT_MANAGER_VALUES"],
  ] as const) {
    const all = read(
      await plain(
        envName,
        `bootstrap/${name}-values.sops.yaml`,
        `${name}-all.yaml`,
      ),
    );
    const [values, secret] = splitValues(all);
    writeFileSync(w(`${name}-values.yaml`), values, { mode: 0o600 });
    if (secret)
      writeFileSync(w(`${name}-secret.yaml`), secret, { mode: 0o600 });
  }

  const putInline = (name: string, manifest: string): void =>
    writeFileSync(w(`inline-${name}.yaml`), inline(name, manifest), {
      mode: 0o600,
    });

  // chart と repo は <name>-values(.sops).yaml の `# renovate:` の行から読む。
  // kube-system 以外は Namespace を先頭に付ける(chart は描かず、最初は誰も作らない)
  const chart = async (
    name: string,
    ns: string,
    ...extra: string[]
  ): Promise<void> => {
    const f = vfile(name);
    const values = f.endsWith(".sops.yaml") ? w(`${name}-values.yaml`) : f;
    const src = read(f);
    const repo = renovateField(src, "registryUrl");
    const chartName = renovateField(src, "depName");
    if (!repo || !chartName)
      throw new RenderError(
        `${f} の # renovate: の行から chart と repo を読めなかった`,
      );
    await out($`helm repo add --force-update ${name} ${repo}`);
    const rendered = await out(
      $`helm template ${name} ${`${name}/${chartName}`} --version ${bver(name)} -n ${ns} -f ${values} ${extra} --kube-version ${v.k8s}`,
    );
    // 注釈は VolSync の mover を root で動かすため(../deploy/volsync/application.yaml)。bootstrap 層の namespace はここで作る
    const head =
      ns === "kube-system"
        ? ""
        : `apiVersion: v1\nkind: Namespace\nmetadata:\n  name: ${ns}\n  annotations:\n    volsync.backube/privileged-movers: "true"\n---\n`;
    putInline(name, head + addNamespace(rendered, ns));
    console.log(
      `  ${name} -> ${Bun.file(w(`inline-${name}.yaml`)).size} バイト`,
    );
  };

  const external = (name: string, url: string): string =>
    `apiVersion: v1alpha1\nkind: KubeExternalManifestConfig\nname: ${name}\nurl: ${url}\n`;
  let crds = "";

  // `--api-versions` が無いと helm template は GatewayClass を黙って描かず、公開経路が全部死ぬ
  await chart(
    "cilium",
    "kube-system",
    "--api-versions",
    "gateway.networking.k8s.io/v1/GatewayClass",
  );

  // PVC の置き場。chart(CSI ドライバ)と、chart が描かないもの(StorageClass・VolumeSnapshotClass・thin プール)は storage.yaml
  await chart("lvm-localpv", "kube-system");
  putInline("storage", read("bootstrap/storage.yaml"));

  // CI と人の RBAC。締め出されても直せるよう ArgoCD に載せない(ArgoCD は bootstrap/ を argocd-repos.yaml しか見ない)
  putInline("apiserver-rbac", read("bootstrap/apiserver-rbac.yaml"));

  await chart("argocd", "argocd");

  // CRD は URL で渡す(理由は argocd-values.sops.yaml の `crds`)。版は chart の appVersion から取る
  const shown = await out(
    $`helm show chart argocd/argo-cd --version ${v.argocd} 2> /dev/null`,
  ).catch(() => "");
  const appVersion = (Bun.YAML.parse(shown) as { appVersion?: unknown } | null)
    ?.appVersion;
  if (!appVersion)
    throw new RenderError("argo-cd の appVersion を読めなかった");
  console.log(`  argocd の CRD: ${appVersion}`);
  for (const c of ["application", "applicationset", "appproject"])
    crds += `${external(`argocd-${c}-crd`, `https://raw.githubusercontent.com/argoproj/argo-cd/${appVersion}/manifests/crds/${c}-crd.yaml`)}---\n`;

  await chart("cert-manager", "cert-manager");

  // ArgoCD が復号できない Secret(DNS-01 用)。cert-manager-values.sops.yaml の 2 つめのドキュメント
  const cfSecret = w("cert-manager-secret.yaml");
  if (!existsSync(cfSecret))
    throw new RenderError(
      "cert-manager-values.sops.yaml に 2 つめのドキュメント(Secret)が無い",
    );
  putInline("cloudflare-secret", read(cfSecret));

  // クラスタの中で SopsSecret を復号する age の鍵(sops-secrets-operator が読む。Argo CD は復号できない)。CI は SOPS_AGE にダミーを渡す
  putInline(
    "sops-age",
    read(
      await plain("SOPS_AGE", "bootstrap/sops-age.sops.yaml", "sops-age.yaml"),
    ),
  );

  // cert-manager の CRD も URL(理由は cert-manager-values.sops.yaml の `crds`)
  crds += `${external("cert-manager-crds", `https://github.com/cert-manager/cert-manager/releases/download/${v.certmgr}/cert-manager.crds.yaml`)}---\n`;

  // Gateway API の CRD。Cilium の chart は同梱しない。standard で足りる
  writeFileSync(
    w("gateway-api.yaml"),
    external(
      "gateway-api",
      `https://github.com/kubernetes-sigs/gateway-api/releases/download/${v.gwapi}/standard-install.yaml`,
    ),
  );

  // VolumeSnapshot の CRD 3 つと snapshot-controller(kube-system)。上流の置き場のまま、タグで固定して渡す。
  // グループのスナップショット(groupsnapshot.storage.k8s.io)は機能を有効にしていないので入れない
  const snapUrl = `https://raw.githubusercontent.com/kubernetes-csi/external-snapshotter/${v.snap}`;
  for (const c of [
    "volumesnapshotclasses",
    "volumesnapshotcontents",
    "volumesnapshots",
  ])
    crds += `${external(`snapshot-${c}-crd`, `${snapUrl}/client/config/crd/snapshot.storage.k8s.io_${c}.yaml`)}---\n`;
  crds += `${external("snapshot-controller-rbac", `${snapUrl}/deploy/kubernetes/snapshot-controller/rbac-snapshot-controller.yaml`)}---\n`;
  writeFileSync(w("external-crds.yaml"), crds);
  // 本体は上流のマニフェストのイメージが一つ前の版のまま(v8.7.1 のタグでも v8.6.0)なので、タグに合わせて書き換えて inline に入れる
  // 回線が切れやすいので、詰まったら 1 分で切ってやり直す
  let setup = "";
  for (let i = 1; !setup; i++) {
    try {
      const res = await fetch(
        `${snapUrl}/deploy/kubernetes/snapshot-controller/setup-snapshot-controller.yaml`,
        { signal: AbortSignal.timeout(60_000) },
      );
      if (!res.ok) throw new Error(`${res.status}`);
      setup = await res.text();
      if (!setup) throw new Error("空だった");
    } catch (e) {
      if (i >= 3)
        throw new RenderError(
          `snapshot-controller のマニフェストを取れなかった (${(e as Error).message})`,
        );
    }
  }
  putInline(
    "snapshot-controller",
    setup
      .split("\n")
      .map((l) =>
        l.replace(
          /sig-storage\/snapshot-controller:v[0-9.]*/,
          `sig-storage/snapshot-controller:${v.snap}`,
        ),
      )
      .join("\n"),
  );

  const patches = [
    controlplane,
    w("gateway-api.yaml"),
    w("external-crds.yaml"),
    ...readdirSync(work)
      .filter((f) => f.startsWith("inline-") && f.endsWith(".yaml"))
      .sort()
      .map(w),
  ].flatMap((f) => ["--config-patch", `@${f}`]);

  rmSync(outDir, { recursive: true, force: true });
  await out(
    $`talosctl gen config doany https://10.0.0.4:6443 --with-secrets ${secrets} --kubernetes-version ${v.k8s} --install-image ${`factory.talos.dev/installer/${v.schematic}:${v.talos}`} ${patches} --output-dir ${outDir}`,
  );
  const generated = read(join(outDir, "controlplane.yaml"));
  console.log(
    `wrote ${outDir}/controlplane.yaml (${lines(generated).length} 行)`,
  );

  check(generated, v, (name) => read(w(`inline-${name}.yaml`)));
  process.stdout.write(
    await out(
      $`talosctl validate --config ${join(outDir, "controlplane.yaml")} --mode metal`,
    ),
  );
}

/**
 * 描いたものが入ったか。controlplane.yaml のキーは gen config が知らないキーで落とすので見ない(helm は黙って捨てる)。
 * 生成物の manifest は、talosctl の版と中身によって 1 行のエスケープ文字列にもブロック(|-)にもなる
 * (v1.15.0-alpha.2 までは前者、beta.0 から後者)。どちらでも同じに探せるよう flatten したものを見る
 */
export function check(
  generated: string,
  v: { k8s: string; snap: string; gwapi: string; certmgr: string },
  inlineOf: (name: string) => string,
): void {
  const flat = flatten(generated);
  const needles = [
    `kube-apiserver:${v.k8s}`,
    `ghcr.io/siderolabs/kubelet:${v.k8s}`,
    "name: cilium",
    "cilium-operator",
    "KUBERNETES_SERVICE_PORT",
    'value: "7445"',
    'cgroup-root: "/sys/fs/cgroup"',
    "kind: GatewayClass",
    "io.cilium/gateway-controller",
    "kind: RawVolumeConfig",
    "kind: LVMVolumeGroupConfig",
    "name: dm_thin_pool",
    "name: lvm-localpv",
    "lvm-localpv-node",
    "lvm-localpv-controller",
    "storageCapacity: false",
    "doany.io/lvm-thinpool: ready",
    "name: storage",
    "name: local-path",
    "provisioner: local.csi.openebs.io",
    "volgroup: data",
    "kind: VolumeSnapshotClass",
    "name: lvm-thinpool",
    `external-snapshotter/${v.snap}/client/config/crd/snapshot.storage.k8s.io_volumesnapshots.yaml`,
    `external-snapshotter/${v.snap}/deploy/kubernetes/snapshot-controller/rbac-snapshot-controller.yaml`,
    `sig-storage/snapshot-controller:${v.snap}`,
    "hubble-generate-certs",
    "name: apiserver-rbac",
    "name: cilium-drift",
    `gateway-api/releases/download/${v.gwapi}/standard-install.yaml`,
    "name: argocd",
    "argocd-server",
    "name: argocd-application-crd",
    "manifests/crds/applicationset-crd.yaml",
    "name: cert-manager",
    "cert-manager-webhook",
    "name: cert-manager-crds",
    "kind: KubeletConfig",
    "memory: 2GiB",
    "chunkSize: 1GiB",
    "evictionSoft:",
    `cert-manager/releases/download/${v.certmgr}/cert-manager.crds.yaml`,
    "name: cloudflare-secret",
  ];
  for (const n of needles)
    if (!flat.includes(n)) throw new RenderError(`'${n}' が生成物に無い`);
  // bootstrap 層の Namespace(chart() が先頭に付けたもの)。3 行が続いていることを見る
  const fl = lines(flat);
  for (const ns of ["argocd", "cert-manager"])
    if (
      !fl.some(
        (l, i) =>
          i >= 2 &&
          fl[i - 2] === "kind: Namespace" &&
          fl[i - 1] === "metadata:" &&
          l === `name: ${ns}`,
      )
    )
      throw new RenderError(`Namespace ${ns} が生成物に無い`);
  // 無いことを見る側(flannel はドキュメントが在るだけで有効になる)
  // (VolumeSnapshot の CRD は URL で、snapshot-controller は上で入れるので、chart の同梱が混ざると 2 つになる)
  if (
    fl.filter((l) => l.includes("sig-storage/snapshot-controller:")).length !==
    1
  )
    throw new RenderError("snapshot-controller が 1 つではない");
  for (const n of [
    "KubeFlannelCNIConfig",
    "rancher.io/local-path",
    "UserVolumeConfig",
    "volumesnapshots.snapshot.storage.k8s.io",
  ])
    if (generated.includes(n))
      throw new RenderError(`'${n}' が生成物に残っている`);
  // CRD は inline に入れない(入ると MB 単位で増える)。包む前のファイルを見る
  for (const c of ["argocd", "cert-manager"])
    if (inlineOf(c).includes("kind: CustomResourceDefinition"))
      throw new RenderError(`${c} の CRD が inline に入っている`);
  // Hubble の証明書はクラスタ内で作る(cilium-values.yaml の `hubble.tls`)
  if (lines(inlineOf("cilium")).includes("    kind: Secret"))
    throw new RenderError(
      "cilium の inline に Secret(Hubble の証明書)が入っている",
    );
}

if (import.meta.main) {
  const outArg = process.argv[2];
  if (!outArg) {
    console.error("usage: render.ts <output-dir>");
    process.exit(1);
  }
  // 入力のパスは repo の根から見る(SECRETS などの env も同じ)
  process.chdir(resolve(import.meta.dir, ".."));
  try {
    await render(outArg);
  } catch (e) {
    console.error(e instanceof RenderError ? `ERROR: ${e.message}` : e);
    process.exit(1);
  }
}
