# ops

クラスタの中で動く運用の道具。.NET の Native AOT の実行ファイル `ops` 1 つで、マニフェストがサブコマンドで呼ぶ。
イメージは `ghcr.io/danything/gitops-ops`(main に入ると [ops.yml](../.github/workflows/ops.yml) が置く。マニフェストは `latest@sha256:…` で固定し Renovate が digest を上げる)。

| サブコマンド | 呼ぶところ | すること |
| --- | --- | --- |
| `notify` | [deploy/backup/notify.yaml](../deploy/backup/notify.yaml) | バックアップの状態を毎日 Matrix に 1 通 |
| `restore-check` | [deploy/backup/restore-check.yaml](../deploy/backup/restore-check.yaml) | 最新のバックアップを月 1 回取り出して開く(restic は initContainer が `/tools` に置く) |
| `trivy` | [deploy/renovate/trivy.yaml](../deploy/renovate/trivy.yaml) | 全リポジトリ(脆弱性・設定ミス・秘密の値・コードの脆弱性)と動いているイメージの脆弱性を毎日 issue に書く(trivy は initContainer が `/tools` に置く。opengrep とルールはイメージの `/opt`、自前のルールは `rules/`。外すものは `src/Ops/ImageIgnore.cs`) |
| `static-leases` | [deploy/adguardhome/deployment.yaml](../deploy/adguardhome/deployment.yaml) | AdGuard の initContainer。DHCP の固定の割り当てを leases.json に書く |

中身の説明は各ファイル(`src/Ops/<名前>.cs`)の冒頭。

```shell
# ビルドとテスト(コンテナで。手元に SDK は入れない)
dotnet build Ops.slnx && dotnet run --project tests/Ops.Tests
docker build -t ops .   # rules/ の Opengrep のルールの試験 (opengrep test) もここで流れる
```

## 作り

- **依存は足さない**のが基本。HTTP は `HttpClient`、JSON は System.Text.Json(送る形は source generator、k8s のオブジェクトは形が決まらないので `JsonNode`)
- **Kubernetes は API を直接**(`Kube.cs`。ServiceAccount のトークンと CA)。使うのは一覧・GET・Job の作成だけ
- GitHub App のトークンも自前(`GitHubApp.cs`。JWT の RS256 は `System.Security.Cryptography`)
- 移す前の JS と同じ入力で同じ出力になることを golden で固定する(下)

### 足した依存と比べたもの(2026-12-20)

**SQLite**(restore-check の `PRAGMA integrity_check`)→ `SQLitePCLRaw.bundle_e_sqlite3`(生の API だけ使う)

| 候補 | スター | 最終リリース | ライセンス | 大きさ (nupkg) | AOT | 見送った理由 |
| --- | --- | --- | --- | --- | --- | --- |
| **SQLitePCLRaw.bundle_e_sqlite3** 3.0.5 | 625 | 2026-07 | Apache-2.0 | 15 KiB + core 57 KiB + SQLite の native(全 RID 26 MiB、イメージには linux-x64 の 1.4 MiB だけ) | ○ | — |
| Microsoft.Data.Sqlite 11.0.1 | 14.8k (efcore) | 2026-12 | MIT | 116 KiB + 左 | ○ | ADO.NET の層は要らない(1 文を流すだけ) |
| sqlite-net-pcl 1.11.285 | 4.5k | 2026-07 | MIT | 257 KiB + 左 | △(ORM は反射) | ORM は要らない |
| System.Data.SQLite 2.0.5 | — | 2026-12 | Public Domain | 434 KiB | △ | Linux の native の配り方が別 |
| 自作 (P/Invoke + OS の libsqlite3) | — | — | — | 0 | ○ | chiseled に libsqlite3 が無く、写す手間が増える |

**Kubernetes のクライアント** → 自作(`Kube.cs`、約 80 行)

| 候補 | スター | 最終リリース | ライセンス | 大きさ (nupkg) | AOT | 見送った理由 |
| --- | --- | --- | --- | --- | --- | --- |
| KubernetesClient 21.0.41 | 1.2k | 2026-11 | Apache-2.0 | 28 MiB | × | 反射の JSON |
| KubernetesClient.Aot 21.0.41 | 同上 | 2026-11 | Apache-2.0 | 27 MiB | ○ | CRD(ReplicationSource・VulnerabilityReport)は型を自分で書いて登録する。使うのは 5 つの呼び出しだけ |
| KubeOps.KubernetesClient 15.1.0-prerelease.8 | 377 | 2026-12 | Apache-2.0 | 104 KiB + KubernetesClient | × | 上の KubernetesClient を包むもの |
| KubeClient 3.1.1 | 196 | 2025-11 | MIT | 2.4 MiB | × | 保守がゆっくり、反射 |
| **自作**(HttpClient) | — | — | — | 0 | ○ | — |

## golden

`tests/Ops.Tests/Golden/<サブコマンド>/<場合>/` に入力(k8s の一覧・restic の答え)と `expected*`(移す前の JS が webhook・GitHub・Forgejo に送ったもの、ログ)を置き、
C# の結果と比べる。`expected.txt` は移す前のマニフェストの ConfigMap から JS を取り出し、[tests/golden-gen/gen.sh](tests/golden-gen/gen.sh) ・gen-trivy.sh・gen-static-leases.sh で
`oven/bun:1.5` (static-leases は busybox) の中で動かして作った(fetch と時刻を差し替える preload は同じ場所の mock*.mjs、restic と trivy の偽物は fake-*.sh で C# の試験も使う)。JS を消した後は作り直さない。
trivy は JS を消した後に、tarball・秘密の値・Opengrep・公開リポジトリの伏せ方を routes.json と expected* に手で足した(偽物は fake-trivy-fs.sh・fake-opengrep.sh。fake-trivy.sh は gen-trivy.sh のためだけに残している)。
