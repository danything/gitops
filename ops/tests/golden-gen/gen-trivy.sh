#!/bin/sh
# trivy の golden を作る (oven/bun:1.5 の中で root で)。  gen-trivy.sh <scan.mjs> <image-ignore.mjs>
set -eu
here=$(cd "$(dirname "$0")" && pwd)
mkdir -p /var/run/secrets/kubernetes.io/serviceaccount /tools /scripts /trivy
echo token > /var/run/secrets/kubernetes.io/serviceaccount/token
cp "$here/fake-trivy.sh" /tools/trivy && chmod +x /tools/trivy
echo 'process.stdout.write(`ghs_${process.env.OWNER}`)' > /scripts/github-app-token.mjs
cp "$1" /trivy/scan.mjs && cp "$2" /trivy/image-ignore.mjs
for c in "$here/../Ops.Tests/Golden/trivy"/*/; do
  c=${c%/}
  mkdir -p /cache && rm -rf /cache/trivy && ln -s "$c/trivy" /cache/trivy
  CASE=$c APP_PRIVATE_KEY=key FORGEJO_TOKEN=fjtok MATRIX_WEBHOOK=https://m.doany.io/webhook/trivy \
    bun --preload "$here/mock-routes.mjs" /trivy/scan.mjs
done
