// expiry.ts の試験 (API は偽物)。bun test expiry.test.ts
// 期待する文面は、置き換える前の expiry.sh に同じ応答を返して出したものと同じ。

import { expect, test } from "bun:test";
import { type Deps, expiry, item } from "./expiry.ts";

const NOW = Date.parse("2026-12-20T09:00:00Z");

const API: Record<string, unknown> = {
  "https://nb.doany.io/api/users?service_user=true": [
    { id: "u1", name: "gitops-pulumi-preview" },
    { id: "u2", name: "other" },
  ],
  "https://nb.doany.io/api/users/u1/tokens": [
    { name: "ci", expiration_date: "2027-01-10T03:04:05.123456Z" },
    { name: "old", expiration_date: "2026-12-01T00:00:00Z" },
    { name: "never", expiration_date: null },
    { name: "today", expiration_date: "2026-12-19T23:00:00Z" },
  ],
  // user/tokens/verify は無い (アカウントのトークン) ので accounts/<ID> に落ちる
  "https://api.cloudflare.com/client/v4/accounts/ACC/tokens/verify": {
    success: true,
    result: { id: "x", status: "active", expires_on: "2027-03-01T00:00:00Z" },
  },
  "https://graph.microsoft.com/v1.0/applications?$select=displayName,passwordCredentials,keyCredentials&$top=999":
    {
      value: [
        {
          displayName: "App A",
          passwordCredentials: [
            { displayName: "s1", endDateTime: "2026-12-25T12:00:00Z" },
          ],
          keyCredentials: [
            {
              displayName: null,
              keyId: "k-1",
              endDateTime: "2028-01-01T00:00:00.1234567Z",
            },
          ],
        },
        { displayName: "B", passwordCredentials: null, keyCredentials: null },
        {
          displayName: "日本語のアプリ",
          passwordCredentials: [
            { displayName: "y", endDateTime: "2027-01-19T00:00:00Z" },
            { displayName: "x", endDateTime: "2027-01-19T00:00:00Z" },
          ],
          keyCredentials: [],
        },
      ],
    },
};

async function run(
  env: Record<string, string>,
): Promise<{ out: string[]; err: string[]; posted?: unknown }> {
  const out: string[] = [];
  const err: string[] = [];
  let posted: unknown;
  const deps: Deps = {
    fetch: async (url, init) => {
      if (init?.method === "POST") {
        expect(url).toBe("https://hook.example/x");
        posted = JSON.parse(String(init.body));
        return new Response("ok");
      }
      return url in API
        ? Response.json(API[url])
        : new Response("no", { status: 401 });
    },
    graphToken: async () => "graph-token",
    now: NOW,
    out: (l) => void out.push(l),
    err: (l) => void err.push(l),
  };
  await expiry(
    {
      KEY: "preview",
      NB_PAT: "n",
      CF_TOKEN: "c",
      CF_ACCOUNT: "ACC",
      WEBHOOK: "https://hook.example/x",
      WARN_DAYS: "30",
      DRY_RUN: "false",
      REPORT_ALL: "false",
      ...env,
    },
    deps,
  );
  return { out, err, posted };
}

const DUE = `- **NetBird gitops-pulumi-preview / old**: 2026-12-01 (切れている)
- **NetBird gitops-pulumi-preview / today**: 2026-12-19 (切れている)
- **Entra App A / s1**: 2026-12-25 (あと 5 日)
- **NetBird gitops-pulumi-preview / ci**: 2027-01-10 (あと 20 日)
- **Entra 日本語のアプリ / x**: 2027-01-19 (あと 29 日)
- **Entra 日本語のアプリ / y**: 2027-01-19 (あと 29 日)`;

test("WARN_DAYS 日以内のものを投稿する", async () => {
  const r = await run({});
  expect(r.posted).toEqual({
    text: `:key: 鍵の期限 (preview 用、30 日以内)\n\n${DUE}\n\n作り直して差し替える。手順は gitops の pulumi/README.md`,
  });
  // ログは全部 (残り日数<TAB>名前<TAB>期限)
  expect(r.err).toEqual([
    "-20\tNetBird gitops-pulumi-preview / old\t2026-12-01",
    "-1\tNetBird gitops-pulumi-preview / today\t2026-12-19",
    "5\tEntra App A / s1\t2026-12-25",
    "20\tNetBird gitops-pulumi-preview / ci\t2027-01-10",
    "29\tEntra 日本語のアプリ / x\t2027-01-19",
    "29\tEntra 日本語のアプリ / y\t2027-01-19",
    "70\tCloudflare (preview 用)\t2027-03-01",
    "376\tEntra App A / k-1\t2028-01-01",
  ]);
});

test("REPORT_ALL は全部、DRY_RUN は投稿せずに出す", async () => {
  const r = await run({ REPORT_ALL: "true", DRY_RUN: "true" });
  expect(r.posted).toBeUndefined();
  expect(r.out).toEqual([
    "--- 投稿する内容 (PR なので投稿しない)",
    `:key: 鍵の期限 (preview 用、全部)\n\n${DUE}\n- **Cloudflare (preview 用)**: 2027-03-01 (あと 70 日)\n- **Entra App A / k-1**: 2028-01-01 (あと 376 日)`,
  ]);
});

test("近いものが無ければ投稿しない", async () => {
  const r = await run({ WARN_DAYS: "-30" });
  expect(r.posted).toBeUndefined();
  expect(r.out).toEqual(["期限が近いものは無い"]);
});

test("apply は Entra を見ない。サービスユーザーが無ければ落ちる", async () => {
  await expect(run({ KEY: "apply" })).rejects.toThrow(
    "NetBird: サービスユーザー gitops-pulumi-apply が無い",
  );
});

test("残り日数は負の側も切り捨てる", () => {
  expect(item("a", "2026-12-20T08:59:59Z", NOW).days).toBe(-1);
  expect(item("a", "2026-12-21T08:59:59Z", NOW).days).toBe(0);
  expect(item("a", "2026-12-21T09:00:00Z", NOW).days).toBe(1);
});

test("WARN_DAYS が数でなければ落ちる (黙って「無い」と言わない)", async () => {
  await expect(run({ WARN_DAYS: "30日" })).rejects.toThrow(
    "WARN_DAYS が数でない",
  );
});
