#!/bin/sh
# static-leases の golden を作る (busybox の中で root で)。  gen-static-leases.sh <static-leases.sh>
# Golden/static-leases/<case>/ の leases (Secret) と leases.json (前の DB、無くてもよい) で動かし、
# 書いた leases.json を expected-leases.json (書かなければ無し) に、標準エラーを expected-stderr.txt に置く
set -eu
here=$(cd "$(dirname "$0")" && pwd)
for c in "$here/../Ops.Tests/Golden/static-leases"/*/; do
  c=${c%/}
  rm -rf /opt/adguardhome /static-leases
  mkdir -p /static-leases
  [ -f "$c/leases" ] && cp "$c/leases" /static-leases/leases
  if [ -f "$c/leases.json" ]; then mkdir -p /opt/adguardhome/work/data && cp "$c/leases.json" /opt/adguardhome/work/data/; fi
  rm -f "$c/expected-leases.json"
  sh "$1" 2> "$c/expected-stderr.txt"
  if [ -f /opt/adguardhome/work/data/leases.json ]; then cp /opt/adguardhome/work/data/leases.json "$c/expected-leases.json"; fi
done
