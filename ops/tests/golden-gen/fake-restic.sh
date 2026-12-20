#!/bin/sh
# restore-check の試験の restic の代わり。RESTIC_REPOSITORY の末尾 (<bucket>/ の後) を $FAKE_RESTIC_DIR/<repo>/ に読み替える:
#   snapshots.json (無ければ snapshots.err を標準エラーに出して 1)・data/ (restore で写す)・check.err (あれば check が 1)
set -eu
[ "$1" = --no-lock ] && shift
repo=${RESTIC_REPOSITORY#"s3:$ENDPOINT/$BUCKET/"}
d=$FAKE_RESTIC_DIR/$repo
case $1 in
  snapshots)
    if [ -f "$d/snapshots.json" ]; then cat "$d/snapshots.json"; else cat "$d/snapshots.err" >&2; exit 1; fi ;;
  restore)
    mkdir -p "$4"
    if [ -d "$d/data" ]; then cp -R "$d/data/." "$4/"; fi ;;
  check)
    if [ -f "$d/check.err" ]; then cat "$d/check.err" >&2; exit 1; fi ;;
  *) echo "知らない: $*" >&2; exit 2 ;;
esac
