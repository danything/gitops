// trivy の golden を作るときの preload。fetch を <case>/routes.json の答えに向け (同じ URL は responses を順に、最後は繰り返す)、
// GET 以外の要求を expected-requests.json に、console.log/error を expected-log.txt に書く。
import { readFileSync, writeFileSync } from "node:fs";

const dir = process.env.CASE;
const now = Date.parse(readFileSync(`${dir}/now.txt`, "utf8").trim());
Date.now = () => now;
const routes = JSON.parse(readFileSync(`${dir}/routes.json`, "utf8"));
const used = new Map();
const writes = [];
const log = [];
const save = () => {
  writeFileSync(`${dir}/expected-requests.json`, JSON.stringify(writes, null, 1) + "\n");
  writeFileSync(`${dir}/expected-log.txt`, log.join("\n") + "\n");
};
process.on("exit", save);
console.log = (...a) => log.push(`out: ${a.join(" ")}`);
console.error = (...a) => log.push(`err: ${a.join(" ")}`);

globalThis.fetch = async (url, opts = {}) => {
  const method = opts.method ?? "GET";
  const headers = new Headers(opts.headers ?? {});
  url = String(url);
  const i = routes.findIndex((r) => r.method === method && r.url === url && (!r.auth || r.auth === headers.get("authorization")));
  if (i < 0) throw new Error(`知らない要求: ${method} ${url}`);
  if (method !== "GET") writes.push({ method, url, body: opts.body ? JSON.parse(opts.body) : null });
  const n = used.get(i) ?? 0;
  used.set(i, n + 1);
  const r = routes[i].responses[Math.min(n, routes[i].responses.length - 1)];
  const body = r.file ? readFileSync(`${dir}/${r.file}`) : r.json !== undefined ? JSON.stringify(r.json) : (r.text ?? "");
  return new Response(r.status === 204 ? null : body, { status: r.status, headers: r.headers ?? {} });
};
