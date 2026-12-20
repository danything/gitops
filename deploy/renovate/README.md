# renovate

Renovate を CronJob で回す(GitHub Actions の schedule は遅れ、飛ばされることもあるため)。
GitHub の `danything` と `5ym`、Forgejo(fj.doany.io)の `doa` の全リポジトリ。
設定は各リポジトリの `renovate.json`(共通は `github>5ym/repo-config`)。

> **移行中 (2026-12-20)**: 定期の回は operator ([application.yaml](application.yaml)・[operator.yaml](operator.yaml)) に移し、
> CronJob `renovate` は止めてある。webhook はまだ下の `renovate-hook`。operator で回るのを確かめたら、CronJob と hook を消し、
> `rv.doany.io` を operator に向ける。operator の Job は `tools/t kubectl -n renovate get renovatejobs,jobs`。

回し方は 2 つ:

- **定期**: CronJob `renovate` が 5 分おき(毎時 2・7・12…分。前の回が終わっていなければ飛ばす)に Job を 1 つ作り、
  その中の 3 つの Pod が同時に回る(Indexed Job。番号 0・1・2 が GitHub の danything・5ym、Forgejo の doa)。取りこぼしの保険と、
  時間で決まるもの(新しい版・schedule)のため
- **webhook**: 受け口 `renovate-hook`([hook.yaml](hook.yaml)、`https://rv.doany.io/github` と `/forgejo`)が、
  既定の枝への push・PR のマージ・Renovate の PR や Dependency Dashboard のチェックボックスを受けて、
  **そのリポジトリだけ**を回す Job(`renovate-hook-<owner>-…`)をすぐ作る。拾うイベントと、まとめ方・同時の数は hook.yaml の冒頭

**Job はいつも成功で終わる**(失敗で CronJob が Degraded になると、ArgoCD が gitops の同期を止めるため。
[renovate.yaml](renovate.yaml) の冒頭)。うまく動いているかはログで見る:

```shell
tools/t kubectl -n renovate get jobs
tools/t kubectl -n renovate logs job/<名前> --all-pods --prefix
# webhook の受け口(来たイベントと、拾ったか・作った Job)
tools/t kubectl -n renovate logs deploy/renovate-hook
# 待たずに 1 回回す
tools/t --admin kubectl -n renovate create job --from=cronjob/renovate renovate-manual
```

## キャッシュ

PVC `renovate-cache` に、受け持ちごとのディレクトリ(`/cache/<owner>` と webhook の `/cache/<owner>-hook`)を置く。
中身は clone(`persistRepoData`。次から `git fetch` で済む)、repository cache(`repositoryCache`。base の枝と設定が同じなら抽出を飛ばす)、
datasource の cache と containerbase の取得物(cacheDir)。同時に走る Pod が同じディレクトリを触らないよう、
webhook の Job は owner ごとに 1 本まで(hook.yaml)。

VolSync では守らない(消えても次の回が作り直すだけ)。おかしくなったら PVC を消せば Argo CD が空で作り直す
(走っている Job が付けている間は消えないので、CronJob を止めてから)。消えたリポジトリの clone は残るので、大きくなったら同じく消す。

## webhook

| 送り元 | 設定の場所 | 秘密 |
| --- | --- | --- |
| GitHub App `doa-renovate` | App の設定の Webhook(URL・secret は API の `PATCH /app/hook/config` でも変えられる。App の JWT が要る)。**Active** と、Permissions & events の **Subscribe to events** の Push・Pull request・Issues | `github-webhook-secret` |
| Forgejo の組織 `doa` | 組織の設定 → Webhooks の Forgejo の webhook(`https://rv.doany.io/forgejo`、POST・JSON、イベントは Push・Pull request・Issues)。組織の owner でないと作れない(ユーザー `renovate` のトークンでは足りない) | `forgejo-webhook-secret` |

- 秘密を変えたら、送り元の設定も同じ値に変える。受け口は Reloader で入れ替わる
- **定期の回と webhook の Job が同じリポジトリを同時に回すことがある。** どちらも同じ枝を作り直すだけで、
  片方が「もう PR がある」などで失敗しても次の回で揃う(Job はいつも成功なので、ログで見る)
- 届いたかは GitHub なら App の設定の Advanced → Recent Deliveries、Forgejo なら webhook の画面の最近の配信。受け口のログにも 1 行ずつ出る

## 回数制限

GitHub の API はインストール(danything・5ym)ごとに 5000/時(REST と GraphQL が別)。
2026-12-04 に 15 分おきの 3〜4 回分で REST 68・GraphQL 499(danything)だったので、1 回あたり REST 約 25・GraphQL 約 170。
5 分おき(12 回/時)で REST 約 300・GraphQL 約 2000。repository cache と datasource の cache でさらに減る。
足りなくなりそうなら、定期の間隔を戻す(webhook があるので遅れは増えない)。今の残りは App の鍵で `/rate_limit` を読む。

## 秘密

[secrets.sops.yaml](secrets.sops.yaml) の `renovate-secrets`(`tools/t sops edit`)。**無いあいだは、それを使う Pod は何もせずに終わる**
(webhook の秘密が無い送り元は、受け口が全部 401 で断る)。

| キー | 中身 | 使う Pod |
| --- | --- | --- |
| `github-app-private-key` | GitHub App `doa-renovate` の秘密鍵(PEM をそのまま)。App の設定画面の Private keys で作る | danything・5ym・trivy |
| `github-app-id` | GitHub App `doa-renovate` の client ID(秘密ではない。operator の GitHubAppInstallationSet が鍵と同じ Secret から読む) | operator |
| `forgejo-token` | Forgejo のユーザー `renovate` のトークン(チーム `bots` = 全リポジトリに書き込み) | forgejo・trivy |
| `github-com-token` | 任意。権限なしの GitHub のトークン。github.com のリリースノートやタグを読むときの回数制限(匿名 60 回/時)よけ | forgejo |
| `github-webhook-secret` | GitHub App の webhook の secret(`openssl rand -hex 32`) | renovate-hook |
| `forgejo-webhook-secret` | Forgejo の組織 `doa` の webhook の secret(`openssl rand -hex 32`) | renovate-hook |
| `trivy-matrix-webhook` | 任意。Trivy の新しい検出を知らせる Matrix の webhook の URL(ルーム `server` で `!hookshot webhook trivy`。[../matrix/README.md](../matrix/README.md)) | trivy |

GitHub のトークンは実行のたびに App の鍵から作る(1 時間で切れる。[renovate.yaml](renovate.yaml) の `github-app-token.mjs`)。

## Trivy

[trivy.yaml](trivy.yaml)。毎日 06:00 JST に全リポジトリを Trivy で調べ、リポジトリごとの issue「脆弱性と設定ミス (Trivy)」に書く
(秘密とキャッシュを Renovate と分け合うのでこの namespace に置く。中身はファイルの冒頭)。

```shell
tools/t --admin kubectl -n renovate create job --from=cronjob/trivy trivy-manual
tools/t kubectl -n renovate logs job/trivy-manual --all-containers
```

## クラスタが落ちているとき

Renovate も止まる。予備は置かない。
クラスタが止まっているときはそれを直すのが先で、ほかの依存を上げる PR を出しても仕方がない(Forgejo はそもそもクラスタの上)。戻れば次の実行で追いつく。
落ちている間の webhook は届かずに捨てられる(GitHub も Forgejo も送り直さない)が、定期の回が拾う。
