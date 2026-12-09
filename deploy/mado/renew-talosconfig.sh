#!/bin/sh
# mado の Talos の talosconfig(役割 os:operator、90 日)を作り直して secrets.sops.yaml に入れる。README.md「talosconfig を作り直す」
#   tools/t --admin sh deploy/mado/renew-talosconfig.sh
# 管理者の talosconfig(tools/creds.sh が SOPS の Talos の CA からコンテナの中に作る)で Talos API に作らせる(クラスタは変えない)。
# 平文はコンテナの /dev/shm にだけ置いてすぐ消し、画面には期限だけ出す。入れたら commit して push する(Reloader が mado を入れ替える)
set -eu
f=deploy/mado/secrets.sops.yaml
d=$(mktemp -d /dev/shm/mado.XXXXXX)
trap 'rm -rf "$d"' EXIT
talosctl config new "$d/talosconfig" --roles os:operator --crt-ttl 2160h >/dev/null
sops set "$f" '["spec"]["secretTemplates"][0]["data"]["talosconfig"]' "\"$(base64 -w0 "$d/talosconfig")\""
# 期限(クライアント証明書の notAfter)
sed -n 's/^ *crt: *//p' "$d/talosconfig" | head -n 1 | base64 -d | openssl x509 -noout -enddate
