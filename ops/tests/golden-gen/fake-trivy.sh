#!/bin/sh
# trivy の試験の trivy の代わり。最後の引数 (clone の URL) の <owner>/<repo> を $TRIVY_CACHE_DIR/<owner>__<repo>.json に読み替え、
# --output に写す (置き場は TRIVY_CACHE_DIR。呼ぶ側が渡す env はそれだけなので)。無ければ URL (トークン入り) を標準エラーに出して 1 (伏せ字を見るため)
set -eu
out= url=
while [ $# -gt 0 ]; do
  case $1 in --output) out=$2; shift ;; *) url=$1 ;; esac
  shift
done
name=$(echo "$url" | sed -e 's#^https://[^@]*@[^/]*/##' -e 's#\.git$##' -e 's#/#__#')
f=$TRIVY_CACHE_DIR/$name.json
if [ -f "$f" ]; then cp "$f" "$out"; else echo "FATAL clone $url: authentication required" >&2; exit 1; fi
