# syntax=docker/dockerfile:1
# 運用の道具 (ops/README.md)。Native AOT の実行ファイル 1 つ (と restore-check の SQLite の libe_sqlite3.so)。
#   docker build -t ops ops

# 土台のイメージは digest で固定する (Renovate が上げる)
ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot@sha256:dcff5b9a2df3503e29e1c906b9ae75644083efc2d4ee723070320a59c7d153f9
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:35afbb04b2c3bef1648e794eec329de7124c1bc492fcfd3e600dbd704e5e8f90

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
# restic と trivy は initContainer が /tools に写す (マニフェスト)
FROM ${RUNTIME_IMAGE}
COPY --from=build /out/app /app
COPY --from=build /out/licenses /app/licenses
USER 65532:65532
ENTRYPOINT ["/app/ops"]
