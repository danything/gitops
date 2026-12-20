#!/bin/sh
# ops trivy の試験の `opengrep scan` の代わり。今のディレクトリ (展開した先) の _fake/opengrep.json を --output に写す。
# --config のディレクトリが無いとき、--severity が ERROR と WARNING でないとき、結果が無いときは 2
set -eu
out= config= sev=
while [ $# -gt 0 ]; do
  case $1 in --output) out=$2; shift ;; --config) config=$2; shift ;; --severity) sev="$sev $2"; shift ;; esac
  shift
done
[ -d "$config" ] && [ "$sev" = " ERROR WARNING" ] || { echo "[ERROR] bad arguments" >&2; exit 2; }
[ -f _fake/opengrep.json ] || { echo "[ERROR] Opengrep failed: out of memory" >&2; exit 2; }
cp _fake/opengrep.json "$out"
