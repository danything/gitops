#!/bin/sh
# ops trivy の試験の `trivy fs` の代わり (golden の JS の後に足したもの)。調べる先 (最後の引数) の _fake/trivy.json を --output に写す。
# 無いとき、.trivyignore.yaml があるのに --ignorefile が無いとき、tarball の外に出るものやシンボリックリンクが展開されていたときは 1
set -eu
out= ign= dir=
while [ $# -gt 0 ]; do
  case $1 in --output) out=$2; shift ;; --ignorefile) ign=$2; shift ;; *) dir=$1 ;; esac
  shift
done
[ -f "$dir/.trivyignore.yaml" ] && [ "$ign" != "$dir/.trivyignore.yaml" ] && { echo "FATAL --ignorefile が無い" >&2; exit 1; }
[ -e "$dir/../escape" ] || [ -L "$dir/evil-link" ] && { echo "FATAL tarball の外に書いた" >&2; exit 1; }
[ -f "$dir/_fake/trivy.json" ] || { echo "FATAL fs $dir: no result" >&2; exit 1; }
cp "$dir/_fake/trivy.json" "$out"
