# renovate

Renovate を **mogenius/renovate-operator** で回す(選んだ理由は [../../docs/decisions.md](../../docs/decisions.md)「Renovate を renovate-operator に替える」)。
GitHub の `danything` と `5ym`、Forgejo(fj.doany.io)の `doa` の全リポジトリ。
設定は各リポジトリの `renovate.json`(共通は `github>5ym/repo-config`)。

- [application.yaml](application.yaml): operator(chart)。policy を入れている
- [operator.yaml](operator.yaml): 回すもの。RenovateJobTemplate `renovate`(イメージ・間隔・資源・キャッシュ・全体の設定)、
  GitHubAppInstallationSet `github`(App doa-renovate のインストールごとに RenovateJob `github-<owner>` を作り、トークンも作り直す)、
  RenovateJob `doa`(Forgejo)、PVC、webhook の HTTPRoute

回し方は 2 つ。どちらも operator がリポジトリごとに Job を作り、RenovateJob ごとに同時に 1 本(`parallelism: 1`):

- **定期**: 15 分おき(`H/15`。分は RenovateJob の名前で決まる)。まず discovery の Job がリポジトリを並べ、順に回す
- **webhook**: 既定の枝への push・PR のマージや閉じる・Renovate の PR や Dependency Dashboard のチェックボックスで、そのリポジトリをすぐ回す

```shell
tools/t kubectl -n renovate get renovatejobs,githubappinstallationsets,jobs
tools/t kubectl -n renovate logs job/<名前>
tools/t kubectl -n renovate logs deploy/renovate-operator
# 待たずに回す(書き込みなので --admin)
tools/t --admin kubectl -n renovate annotate renovatejob <名前> renovate-operator.mogenius.com/schedule-all=true
tools/t --admin kubectl -n renovate annotate renovatejob <名前> renovate-operator.mogenius.com/schedule=<owner>/<repo>
# UI(外に出していない)
tools/t kubectl -n renovate port-forward svc/renovate-operator 8081
```

## キャッシュ

PVC `renovate-cache` の `/cache/operator/<RenovateJob>`(`RENOVATE_CACHE_DIR`。datasource の cache・repository cache・containerbase の取得物)。
clone と discovery の作業場所(baseDir)は Pod の `/tmp`(emptyDir)で、毎回 clone する
(baseDir を PVC にすると、discovery のシェルが Renovate より先に `$RENOVATE_BASE_DIR/logs.json` へ書いて落ちる。#1337)。

VolSync では守らない(消えても次の回が作り直すだけ)。おかしくなったら PVC を消せば Argo CD が空で作り直す。
2026-12-20 より前の CronJob のディレクトリ(`/cache/danything`・`5ym`・`doa` と `*-hook`)は使っていない。PVC を作り直すときに消える。

## webhook

受け口は operator(`/webhook/v1/github`・`/webhook/v1/forgejo`)。外の URL は前のまま `https://rv.doany.io/github` と `/forgejo` で、
HTTPRoute が書き換えて渡す。署名(`X-Hub-Signature-256` の HMAC-SHA256。Forgejo も同じヘッダーを付ける)は operator が secret で確かめ、合わないものは断る。

| 送り元 | 設定の場所 | 秘密 |
| --- | --- | --- |
| GitHub App `doa-renovate` | App の設定の Webhook(URL・secret は API の `PATCH /app/hook/config` でも変えられる。App の JWT が要る)。**Active** と、Permissions & events の **Subscribe to events** の Push・Pull request・Issues | `github-webhook-secret` |
| Forgejo の組織 `doa` | 組織の設定 → Webhooks の Forgejo の webhook(`https://rv.doany.io/forgejo`、POST・JSON、イベントは Push・Pull request・Issues)。組織の owner でないと作れない(ユーザー `renovate` のトークンでは足りない) | `forgejo-webhook-secret` |

- 秘密を変えたら、送り元の設定も同じ値に変える(operator は毎回 Secret を読む)
- 届いたかは GitHub なら App の設定の Advanced → Recent Deliveries、Forgejo なら webhook の画面の最近の配信。operator のログにも出る

## 回数制限

GitHub の API はインストール(danything・5ym)ごとに 5000/時(REST と GraphQL が別)。
2026-12-04 に 15 分おきの 3〜4 回分で REST 68・GraphQL 499(danything)だったので、1 回あたり REST 約 25・GraphQL 約 170。
今は 15 分おき(4 回/時)なので REST 約 100・GraphQL 約 700 に webhook の分が足される。repository cache と datasource の cache でさらに減る。
足りなくなりそうなら、定期の間隔(operator.yaml の schedule)を延ばす(webhook があるので遅れは増えない)。今の残りは App の鍵で `/rate_limit` を読む。

## 秘密

[secrets.sops.yaml](secrets.sops.yaml) の `renovate-secrets`(`tools/t sops edit`)。operator の policy が参照を許すよう、
ラベル `renovate-operator.mogenius.com/allow-ref: "true"` を付けている。

| キー | 中身 | 使うもの |
| --- | --- | --- |
| `github-app-private-key` | GitHub App `doa-renovate` の秘密鍵(PEM をそのまま)。App の設定画面の Private keys で作る | operator(GitHub)・trivy |
| `github-app-id` | GitHub App `doa-renovate` の client ID(秘密ではない。JWT の iss) | operator(GitHub) |
| `forgejo-token` | Forgejo のユーザー `renovate` のトークン(チーム `bots` = 全リポジトリに書き込み) | doa・trivy |
| `github-com-token` | 任意。権限なしの GitHub のトークン。github.com のリリースノートやタグを読むときの回数制限(匿名 60 回/時)よけ | doa |
| `github-webhook-secret` | GitHub App の webhook の secret(`openssl rand -hex 32`) | operator |
| `forgejo-webhook-secret` | Forgejo の組織 `doa` の webhook の secret(`openssl rand -hex 32`) | operator |
| `trivy-matrix-webhook` | 任意。Trivy・Opengrep の新しい検出を知らせる Matrix の webhook の URL。公開リポジトリのコードの脆弱性・秘密の値の規則名(場所は無い)もここに送るので、メンテナだけがいるルームにする(ルーム `server` で `!hookshot webhook trivy`。[../matrix/README.md](../matrix/README.md)) | trivy |

## Trivy

[trivy.yaml](trivy.yaml)。毎日 06:00 JST に全リポジトリを Trivy と Opengrep で調べ、リポジトリごとの issue「脆弱性と設定ミス (Trivy・Opengrep)」に書く
(秘密とキャッシュを Renovate と分け合うのでこの namespace に置く。中身はファイルの冒頭)。
公開リポジトリは、コードの脆弱性と秘密の値の件数だけを issue に書き、場所はどこにも書かない(Matrix のルーム `server` には件数と規則名だけを知らせる)。
非公開のリポジトリを公開にするときは、先にこの issue を消す(issue の編集の履歴に、場所の表が残っているため)。

Opengrep とルール(GitLab の sast-rules の MIT の分と、Actions のワークフローの自前のルール [ops/rules/](../../ops/rules/))は ops のイメージに入っている。
版は ops/Dockerfile の `# renovate:` の次の ARG を Renovate が上げる(Opengrep はビルドで cosign の署名と照らし、sast-rules はタグの commit と照らす)。

```shell
tools/t --admin kubectl -n renovate create job --from=cronjob/trivy trivy-manual
tools/t kubectl -n renovate logs job/trivy-manual --all-containers
```

## クラスタが落ちているとき

Renovate も止まる。予備は置かない。
クラスタが止まっているときはそれを直すのが先で、ほかの依存を上げる PR を出しても仕方がない(Forgejo はそもそもクラスタの上)。戻れば次の実行で追いつく。
落ちている間の webhook は届かずに捨てられる(GitHub も Forgejo も送り直さない)が、定期の回が拾う。
