// 移す前の JS を Bun で動かして golden (Golden/<cmd>/<case>/expected.txt) を作るときの preload。
// fetch を <case> のファイルに向け、Date.now を now.txt に固定し、webhook に送った本文を expected.txt に書く。
// 使い方は README.md
import { existsSync, readFileSync, writeFileSync } from "node:fs";

const dir = process.env.CASE;
const now = Date.parse(readFileSync(`${dir}/now.txt`, "utf8").trim());
Date.now = () => now;

const name = (url) => {
  const p = new URL(url).pathname;
  if (p.endsWith("/replicationsources")) return "replicationsources";
  if (p.endsWith("/cronjobs")) return "cronjobs";
  return null;
};
globalThis.fetch = async (url, opts = {}) => {
  const n = name(String(url));
  if (n) {
    const status = existsSync(`${dir}/${n}.status`) ? Number(readFileSync(`${dir}/${n}.status`, "utf8")) : 200;
    return new Response(readFileSync(`${dir}/${n}.json`), { status });
  }
  if (String(url).includes("/webhook/")) {
    writeFileSync(`${dir}/expected.txt`, JSON.parse(opts.body).text);
    return new Response("ok");
  }
  throw new Error(`知らない URL: ${url}`);
};
