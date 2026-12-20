#!/bin/sh
# 移す前の JS で golden (Golden/<cmd>/<case>/expected.txt) を作る。oven/bun:1.5 の中で root で動かす
# (ServiceAccount のファイルと /tools/restic を置くため)。
#   gen.sh <cmd> <JS のファイル>   例: gen.sh notify /js/notify.js
# JS は移す前のマニフェストの ConfigMap から取り出したもの (ops/README.md の「golden」)
set -eu
cmd=$1 js=$2
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p /var/run/secrets/kubernetes.io/serviceaccount /tools
echo token > /var/run/secrets/kubernetes.io/serviceaccount/token
echo ca > /var/run/secrets/kubernetes.io/serviceaccount/ca.crt
cp "$here/fake-restic.sh" /tools/restic
chmod +x /tools/restic
for c in "$here/../Ops.Tests/Golden/$cmd"/*/; do
  c=${c%/}
  rm -rf /work
  CASE=$c FAKE_RESTIC_DIR=$c/repos ENDPOINT=https://0123abcd.r2.cloudflarestorage.com BUCKET=bucket \
    WEBHOOK=https://m.doany.io/webhook/x bun --preload "$here/mock.mjs" "$js" >/dev/null
done
