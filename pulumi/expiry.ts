// 鍵の期限を API から読み、WARN_DAYS 日を切ったか切れていたら落ちる (pulumi.yml の expiry)。
// 毎週の実行が落ちたことは deploy/cluster/pulumi-weekly.yaml が Matrix に知らせる。
// 鍵は自分の期限だけを読む (KEY=preview|apply): NetBird のトークン、Cloudflare の API トークン、
// Entra のテナントの全シークレットと証明書 (preview だけ。az login 済みであること)。
//   cd pulumi && KEY=preview NB_PAT=… CF_TOKEN=… CF_ACCOUNT=… WARN_DAYS=30 bun expiry.ts
//
// env: KEY NB_PAT CF_TOKEN CF_ACCOUNT WARN_DAYS

import { $ } from "bun";

type Env = Record<string, string | undefined>;

export interface Deps {
  fetch: (url: string, init?: RequestInit) => Promise<Response>;
  /** Graph のアクセストークン (az login のもの) */
  graphToken: () => Promise<string>;
  /** 今 (ミリ秒) */
  now: number;
  /** 標準出力 */
  out: (line: string) => void;
}

export interface Item {
  days: number;
  name: string;
  date: string;
}

/** 残り日数。切り捨てを負の側にも効かせる (切れて 1 日未満を「あと 0 日」にしない) */
export function item(name: string, expires: string, now: number): Item {
  const ms = Date.parse(expires);
  if (Number.isNaN(ms)) throw new Error(`${name} の期限を読めない: ${expires}`);
  const d = Math.floor(ms / 1000) - Math.floor(now / 1000);
  return {
    days: d < 0 ? -Math.ceil(-d / 86400) : Math.floor(d / 86400),
    name,
    date: new Date(ms).toISOString().slice(0, 10),
  };
}

const line = (i: Item): string => `${i.days}\t${i.name}\t${i.date}`;

/** 残り日数の順 (同じ日数なら行の文字の順。sort -n と同じ) */
export function sortItems(items: Item[]): Item[] {
  return items.toSorted(
    (a, b) =>
      a.days - b.days || (line(a) < line(b) ? -1 : line(a) > line(b) ? 1 : 0),
  );
}

async function getJson(
  deps: Deps,
  what: string,
  url: string,
  headers: Record<string, string>,
): Promise<unknown> {
  const res = await deps.fetch(url, { headers });
  if (!res.ok) throw new Error(`${what}: ${res.status} ${res.statusText}`);
  return res.json();
}

/** 期限のあるものを全部集める */
export async function collect(env: Env, deps: Deps): Promise<Item[]> {
  const items: Item[] = [];
  const add = (name: string, expires: string): void =>
    void items.push(item(name, expires, deps.now));

  // NetBird: この鍵のサービスユーザー (gitops-pulumi-<preview|apply>) のトークン。名前で選ぶ:
  // サービスユーザーは users/current が 403 で自分を引けず、apply 用 (Admin) は他人のトークンも読めて二重に数えてしまう
  const nb = (path: string): Promise<unknown> =>
    getJson(
      deps,
      `NetBird ${path.split("?")[0]}`,
      `https://nb.doany.io/api/${path}`,
      {
        Authorization: `Token ${env.NB_PAT}`,
        Accept: "application/json",
      },
    );
  const user = `gitops-pulumi-${env.KEY}`;
  const users = (await nb("users?service_user=true")) as {
    id: string;
    name: string;
  }[];
  const u = users.find((x) => x.name === user);
  if (!u) throw new Error(`NetBird: サービスユーザー ${user} が無い`);
  const tokens = (await nb(`users/${u.id}/tokens`)) as {
    name?: string;
    expiration_date?: string | null;
  }[];
  for (const t of tokens)
    if (t.expiration_date && t.name)
      add(`NetBird ${user} / ${t.name}`, t.expiration_date);

  // Cloudflare: この鍵自身 (期限が無ければ null)。アカウントのトークンは accounts/<ID>/tokens/verify でしか確かめられない
  const cf = (path: string): Promise<unknown> =>
    getJson(
      deps,
      "Cloudflare tokens/verify",
      `https://api.cloudflare.com/client/v4/${path}/tokens/verify`,
      {
        Authorization: `Bearer ${env.CF_TOKEN}`,
      },
    );
  const verified = (await cf("user").catch(() =>
    cf(`accounts/${env.CF_ACCOUNT}`),
  )) as {
    result?: { expires_on?: string | null };
  };
  const cfExp = verified.result?.expires_on;
  if (cfExp) add(`Cloudflare (${env.KEY} 用)`, cfExp);

  // Entra: テナントの全アプリ登録のシークレットと証明書 (preview のジョブだけ。apply と二重に数えない)
  if (env.KEY === "preview") {
    const auth = { Authorization: `Bearer ${await deps.graphToken()}` };
    type Cred = {
      displayName?: string | null;
      keyId?: string;
      endDateTime?: string | null;
    };
    type App = {
      displayName?: string;
      passwordCredentials?: Cred[] | null;
      keyCredentials?: Cred[] | null;
    };
    let url: string | undefined =
      "https://graph.microsoft.com/v1.0/applications?$select=displayName,passwordCredentials,keyCredentials&$top=999";
    while (url) {
      const page = (await getJson(deps, "Graph applications", url, auth)) as {
        value: App[];
        "@odata.nextLink"?: string;
      };
      for (const app of page.value) {
        if (!app.displayName) continue;
        for (const c of [
          ...(app.passwordCredentials ?? []),
          ...(app.keyCredentials ?? []),
        ])
          if (c.endDateTime)
            add(
              `Entra ${app.displayName} / ${c.displayName ?? c.keyId}`,
              c.endDateTime,
            );
      }
      url = page["@odata.nextLink"];
    }
  }
  return items;
}

/** 全部をログに出し、WARN_DAYS 日以内のものがあれば落ちる */
export async function expiry(env: Env, deps: Deps): Promise<void> {
  const warn = Number(env.WARN_DAYS);
  if (!Number.isFinite(warn))
    throw new Error(`WARN_DAYS が数でない: ${env.WARN_DAYS}`);
  const items = sortItems(await collect(env, deps));
  for (const i of items) deps.out(line(i));
  const due = items.filter((i) => i.days <= warn);
  if (due.length)
    throw new Error(
      `鍵の期限が ${warn} 日以内か、切れている。作り直して差し替える (手順は pulumi/README.md):\n${due.map(line).join("\n")}`,
    );
}

if (import.meta.main) {
  const need = ["KEY", "NB_PAT", "CF_TOKEN", "CF_ACCOUNT", "WARN_DAYS"];
  for (const k of need) if (!process.env[k]) throw new Error(`${k} が要る`);
  await expiry(process.env, {
    fetch,
    graphToken: async () => {
      const r =
        await $`az account get-access-token --resource-type ms-graph --query accessToken -o tsv`
          .nothrow()
          .quiet();
      if (r.exitCode !== 0)
        throw new Error(`az account get-access-token が失敗した: ${r.stderr}`);
      return r.stdout.toString().trim();
    },
    now: Date.now(),
    out: (l) => console.log(l),
  });
}
