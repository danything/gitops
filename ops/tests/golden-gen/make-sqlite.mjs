// restore-check の試験の SQLite を作る (一度だけ。できたものをコミットしてある)。
//   bun make-sqlite.mjs <良い DB の場所> <壊れた DB の場所>
import { Database } from "bun:sqlite";
import { readFileSync, writeFileSync } from "node:fs";

const make = (file) => {
  const db = new Database(file, { create: true });
  db.run("PRAGMA page_size=1024; PRAGMA journal_mode=DELETE");
  db.run("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
  db.run("CREATE INDEX t_v ON t (v)");
  for (let i = 0; i < 200; i++) db.run("INSERT INTO t (v) VALUES (?)", [`value-${i}`]);
  db.close();
};
const [good, bad] = process.argv.slice(2);
make(good);
make(bad);
// 索引の葉のページの中身を壊す (頭は SQLite のまま、integrity_check が拾う)
const b = readFileSync(bad);
const page = b.length / 1024 - 1;
b.fill(0x41, page * 1024 + 200, page * 1024 + 600);
writeFileSync(bad, b);
