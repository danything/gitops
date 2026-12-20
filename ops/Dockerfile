# syntax=docker/dockerfile:1
# 運用の道具 (ops/README.md)。Native AOT の実行ファイル 1 つ (と restore-check の SQLite の libe_sqlite3.so)。
# trivy が使う Opengrep とそのルールも入れる (/opt/opengrep・/opt/rules)。
#   docker build -t ops ops

# 土台のイメージは digest で固定する (Renovate が上げる)
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:dcff5b9a2df3503e29e1c906b9ae75644083efc2d4ee723070320a59c7d153f9
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90
# Opengrep の署名を確かめるためだけに使う
ARG COSIGN_IMAGE=ghcr.io/sigstore/cosign/cosign:v3.1.7@sha256:14c59b6bf8c81a92558aef3628978860e0ca4997797cff8d1bb363d61266134d

FROM ${COSIGN_IMAGE} AS cosign

# Opengrep (LGPL-2.1。コードの検査、deploy/renovate/trivy.yaml)。公式のイメージが無いので、リリースのバイナリ (静的リンク) を入れる。
# チェックサムの代わりにリリースの cosign の署名 (GitHub Actions の keyless) と照らすので、版を上げるのは Renovate の PR の ARG だけで済む
FROM ${SDK_IMAGE} AS opengrep
# renovate: datasource=github-releases depName=opengrep/opengrep
ARG OPENGREP_VERSION=v2.2.0
ARG TARGETARCH
COPY --from=cosign /ko-app/cosign /usr/local/bin/cosign
SHELL ["/bin/bash", "-euo", "pipefail", "-c"]
RUN case "$TARGETARCH" in amd64|"") a=x86 ;; arm64) a=aarch64 ;; *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; esac; \
    u="https://github.com/opengrep/opengrep/releases/download/$OPENGREP_VERSION/opengrep_linux_$a"; \
    cd /tmp; \
    curl -fsSLo opengrep "$u"; curl -fsSLo opengrep.sig "$u.sig"; curl -fsSLo opengrep.cert "$u.cert"; \
    cosign verify-blob --certificate opengrep.cert --signature opengrep.sig \
      --certificate-identity-regexp '^https://github\.com/opengrep/opengrep/\.github/workflows/[^@]+@refs/(heads/main|tags/v[^@]+)$' \
      --certificate-oidc-issuer https://token.actions.githubusercontent.com opengrep; \
    install -D -m 755 opengrep /out/opengrep/opengrep; \
    mkdir -p /out/licenses/opengrep; \
    curl -fsSLo /out/licenses/opengrep/LICENSE "https://raw.githubusercontent.com/opengrep/opengrep/$OPENGREP_VERSION/LICENSE"; \
    echo "手を入れていない Opengrep $OPENGREP_VERSION のリリースのバイナリ。ソース: https://github.com/opengrep/opengrep/tree/$OPENGREP_VERSION" > /out/licenses/opengrep/SOURCE

# GitLab の sast-rules (Semgrep の書き方のルール)。MIT の言語のディレクトリだけを入れる
# (rules/ の下は GitLab EE・LGPL・Commons Clause なので入れない)。タグと commit を Renovate が上げ、clone した commit と照らす
FROM ${SDK_IMAGE} AS sast-rules
# renovate: datasource=gitlab-tags depName=gitlab-org/security-products/sast-rules
ARG SAST_RULES_VERSION=v2.10.3 SAST_RULES_COMMIT=0b2d308160562fa28e2c6326f44bf03d3995c6e7
SHELL ["/bin/bash", "-euo", "pipefail", "-c"]
RUN apt-get update && apt-get install -y --no-install-recommends git && rm -rf /var/lib/apt/lists/*
RUN git clone -q --depth 1 --branch "$SAST_RULES_VERSION" https://gitlab.com/gitlab-org/security-products/sast-rules.git /r; \
    got=$(git -C /r rev-parse HEAD); \
    [ "$got" = "$SAST_RULES_COMMIT" ] || { echo "sast-rules $SAST_RULES_VERSION は $got (SAST_RULES_COMMIT と違う)" >&2; exit 1; }; \
    mkdir -p /out/rules/sast-rules /out/licenses/sast-rules; cd /r; \
    for l in c csharp go java javascript python scala; do find "$l" -name '*.yml' -exec cp --parents -t /out/rules/sast-rules {} +; done; \
    echo "$SAST_RULES_COMMIT" > /out/rules/sast-rules/COMMIT; \
    cp LICENSE /out/licenses/sast-rules/

# 入れるルールを確かめる (落ちるとビルドが落ちる。Renovate の PR も)。自前のルール (rules/) の opengrep test と、
# ルール全部を ops trivy と同じ引数で読み、.github・.forgejo のワークフローと action.yml に自前のルールが当たること
FROM ${SDK_IMAGE} AS rules
COPY --from=opengrep /out/opengrep/opengrep /usr/local/bin/opengrep
COPY --from=sast-rules /out/rules /out/rules
COPY rules/ /src/
SHELL ["/bin/bash", "-euo", "pipefail", "-c"]
RUN export HOME=/tmp; \
    opengrep test /src; \
    mkdir -p /out/rules/gitops; \
    find /src -maxdepth 1 -name '*.yml' ! -name '*.test.yml' -exec cp -t /out/rules/gitops {} +; \
    t=/tmp/repo; mkdir -p "$t/.github/workflows" "$t/.forgejo/workflows"; \
    printf 'on: issues\njobs:\n  a:\n    runs-on: x\n    steps:\n      - run: echo "${{ github.event.issue.title }}"\n' > "$t/.github/workflows/a.yml"; \
    printf 'on:\n  pull_request_target:\npermissions:\n  contents: read\njobs:\n  a:\n    runs-on: x\n    steps:\n      - uses: actions/checkout@v6\n        with:\n          ref: ${{ github.event.pull_request.head.sha }}\n' > "$t/.forgejo/workflows/b.yml"; \
    printf 'runs:\n  using: composite\n  steps:\n    - run: echo ${{ github.head_ref }}\n      shell: bash\n' > "$t/action.yml"; \
    cd "$t"; \
    opengrep scan --config /out/rules --severity ERROR --no-rewrite-rule-ids --json --output /tmp/o.json --quiet --jobs 1 --timeout 30 .; \
    got=$(grep -o '"check_id":"[^"]*","path":"[^"]*"' /tmp/o.json | sort | tr '\n' ' '); \
    want='"check_id":"actions-permissions-missing","path":".github/workflows/a.yml" "check_id":"actions-pull-request-target-checkout","path":".forgejo/workflows/b.yml" "check_id":"actions-script-injection","path":".github/workflows/a.yml" "check_id":"actions-script-injection","path":"action.yml" '; \
    [ "$got" = "$want" ] || { echo "ルールの当たり方が違う: $got" >&2; exit 1; }

# AOT は動かす CPU と同じ CPU で組む。CI は amd64 だけ
FROM ${SDK_IMAGE} AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/Ops/Ops.csproj src/Ops/
# RID を付けないと e_sqlite3 が全 RID 分入る
ARG TARGETARCH
RUN case "$TARGETARCH" in \
      amd64|"") echo linux-x64 ;; \
      arm64) echo linux-arm64 ;; \
      *) echo "対応していない TARGETARCH: $TARGETARCH" >&2; exit 1 ;; \
    esac > /rid \
 && dotnet restore src/Ops/Ops.csproj -r "$(cat /rid)"
COPY src/ src/
RUN dotnet publish src/Ops/Ops.csproj -c Release --no-restore -r "$(cat /rid)" -p:CopyOutputSymbolsToPublishDirectory=false -o /out/app
# 実行ファイルに入る NuGet のパッケージと libe_sqlite3.so の表示 (licenses/<パッケージ>/)。文を同梱しないものは上流のタグから取る
RUN cd /root/.nuget/packages && for d in */*/; do \
      p="/out/licenses/${d%%/*}" && mkdir -p "$p" && cp "$d"*.nuspec "$p/" \
      && find "$d" -maxdepth 1 -type f \( -iname 'license*' -o -iname '*notice*' \) -exec cp -t "$p/" {} + || exit 1; \
    done
ADD --chmod=644 --checksum=sha256:cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/LICENSE.TXT /out/licenses/sqlitepclraw/
ADD --chmod=644 --checksum=sha256:5a1ab2f670f86dd2f8d42e40a8459cc278ca6d5225a7e2a5fa3ea0184396a6d9 https://raw.githubusercontent.com/ericsink/SQLitePCL.raw/v3.0.5/NOTICE.TXT /out/licenses/sqlitepclraw/

# シェルもパッケージマネージャも無い chiseled。AOT なので .NET の実行環境の要らない runtime-deps。
# restic と trivy は initContainer が /tools に写す (マニフェスト)。Opengrep は大きく (約 160 MB) 変わりにくいので、ノードのキャッシュに残るよう先の層に置く
FROM ${RUNTIME_IMAGE}
COPY --from=opengrep /out/opengrep /opt/opengrep
COPY --from=rules /out/rules /opt/rules
COPY --from=build /out/app /app
COPY --from=build /out/licenses /app/licenses
COPY --from=opengrep /out/licenses /app/licenses
COPY --from=sast-rules /out/licenses /app/licenses
USER 65532:65532
ENTRYPOINT ["/app/ops"]
