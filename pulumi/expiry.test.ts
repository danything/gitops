// expiry.ts の試験 (API は偽物)。bun test expiry.test.ts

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
): Promise<{ out: string[]; error?: string }> {
  const out: string[] = [];
  const deps: Deps = {
    fetch: async (url) =>
      url in API
        ? Response.json(API[url])
        : new Response("no", { status: 401 }),
    graphToken: async () => "graph-token",
    now: NOW,
    out: (l) => void out.push(l),
  };
  const error = await expiry(
    {
      KEY: "preview",
      NB_PAT: "n",
      CF_TOKEN: "c",
      CF_ACCOUNT: "ACC",
      WARN_DAYS: "30",
      ...env,
    },
    deps,
  ).then(
    () => undefined,
    (e: Error) => e.message,
  );
  return { out, error };
}

const DUE = [
  "-20\tNetBird gitops-pulumi-preview / old\t2026-12-01",
  "-1\tNetBird gitops-pulumi-preview / today\t2026-12-19",
  "5\tEntra App A / s1\t2026-12-25",
  "20\tNetBird gitops-pulumi-preview / ci\t2027-01-10",
  "29\tEntra 日本語のアプリ / x\t2027-01-19",
  "29\tEntra 日本語のアプリ / y\t2027-01-19",
];

test("全部をログに出し、WARN_DAYS 日以内のものがあれば落ちる", async () => {
  const r = await run({});
  expect(r.out).toEqual([
    ...DUE,
    "70\tCloudflare (preview 用)\t2027-03-01",
    "376\tEntra App A / k-1\t2028-01-01",
  ]);
  expect(r.error?.split("\n").slice(1)).toEqual(DUE);
});

test("近いものが無ければ落ちない", async () => {
  const r = await run({ WARN_DAYS: "-30" });
  expect(r.out).toHaveLength(8);
  expect(r.error).toBeUndefined();
});

test("apply は Entra を見ない。サービスユーザーが無ければ落ちる", async () => {
  expect((await run({ KEY: "apply" })).error).toBe(
    "NetBird: サービスユーザー gitops-pulumi-apply が無い",
  );
});

test("残り日数は負の側も切り捨てる", () => {
  expect(item("a", "2026-12-20T08:59:59Z", NOW).days).toBe(-1);
  expect(item("a", "2026-12-21T08:59:59Z", NOW).days).toBe(0);
  expect(item("a", "2026-12-21T09:00:00Z", NOW).days).toBe(1);
});

test("WARN_DAYS が数でなければ落ちる (黙って「無い」と言わない)", async () => {
  expect((await run({ WARN_DAYS: "30日" })).error).toContain(
    "WARN_DAYS が数でない",
  );
});
