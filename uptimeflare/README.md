# uptimeflare

家の外から公開のホストを 1 分ごとに見る外形監視。[UptimeFlare](https://github.com/lyc8503/UptimeFlare)(Apache-2.0)を
Cloudflare(Workers の cron・D1・Pages)で動かす。家が丸ごと落ちても外から気づけるように、クラスタの外に置く。

- **ここに置くのは設定 [uptime.config.ts](uptime.config.ts)、上流の worker を包む入口 [worker.ts](worker.ts)(通知)、上流の deploy.tf への上書き [deploy_override.tf](deploy_override.tf)(メールの binding)だけ。** [../.github/workflows/uptimeflare.yml](../.github/workflows/uptimeflare.yml) が
  上流をコミットで固定して取り、設定を置き換えて、上流の deploy.yml と同じ手順(上流の `deploy/init_d1.py`・`deploy.tf`)で出す。
  上流の版は Renovate が上げる(自動マージしない。上流の wiki の Synchronize-updates-from-upstream の BREAKING CHANGES を見る)
- **監視先を足す:** アプリの HTTPRoute を足したら `monitors` にも足す。ヘルスの URL があればそれ。SSO(oauth2-proxy)の後ろは
  Workers の fetch がリダイレクトを追うので、oauth2-proxy の `/ping` を見る
- **通知:** メール(info@doany.io。家が落ちても届く)と Matrix の部屋 alerts(hookshot。[../deploy/matrix/hookshot.yaml](../deploy/matrix/hookshot.yaml))。
  落ちてから 3 分続いたら知らせ、戻ったら知らせる。メールは Cloudflare Email Service の `send_email` の binding で、
  送り元は `uptime@cf.doany.io`(送り元のドメインと確認済みの宛先は [../pulumi/dns.ts](../pulumi/dns.ts))
- **通知はまとめる:** cron の 1 回で知らせるものは 1 通(件名に件数、本文に一覧)。監視先は全部家にあるので、全部落ちたら
  「家が落ちた」の 1 通にし、戻ったものは全部戻るか最初に戻ってから 10 分まで溜めて 1 通にする。上流は監視先ごとに通知し、
  回の終わりの hook も無いので、上流の通知 (`notification`) は使わず、`callbacks` でその回の分を集めて [worker.ts](worker.ts) が
  上流の `scheduled` の後に送る(上流の webhook の 3 分の判定を写している)。家が落ちている間の状態は上流の D1 の表に別の鍵で置く
- **ステータスページ:** Pages の `*.pages.dev`(独自ドメインは付けない。付けると家の DNS と同じゾーンに頼る)。Basic 認証(ユーザー名 `status`)

## 秘密

公開のリポジトリなので、設定と worker.ts には `__MATRIX_HOOK__` などの目印だけを書き、ワークフローがビルドの前に secret で埋める。
ページの配られるファイルに秘密が入っていないかもワークフローが確かめる。

| secret | どこ | 作るもの | 見方 |
| --- | --- | --- | --- |
| `UPTIMEFLARE_CLOUDFLARE_API_TOKEN` | Environment `uptimeflare`(main だけ) | [../pulumi/bootstrap/index.ts](../pulumi/bootstrap/index.ts)(Workers Scripts・D1・Pages の Edit) | — |
| `UPTIMEFLARE_STATUS_PASSWORD` | 同上 | 同上(乱数) | bootstrap で `pulumi stack output uptimeflareStatusPassword --show-secrets` |
| `UPTIMEFLARE_MATRIX_HOOK` | Actions secrets | hookshot の stateKey。[../deploy/matrix/secrets.sops.yaml](../deploy/matrix/secrets.sops.yaml) の `hook-uptimeflare` と同じ値 | `tools/t sops -d --extract '["spec"]["secretTemplates"][0]["stringData"]["hook-uptimeflare"]' deploy/matrix/secrets.sops.yaml` |
| `CLOUDFLARE_ACCOUNT_ID` | Actions secrets | 手(pulumi/ と共用) | — |

secret が揃うまでは、main でもビルドだけで通る。

## 承知していること

- **Email Service は公開ベータ。** Workers の無料プランなので送れるのは確認済みの宛先(info@)だけ。確認済みの宛先へのメールは
  1 日の上限に数えない。上流が `callbacks` を呼ぶのは状態が変わったときと落ちている間だけなので、試しに送る口は無い
- Workers の cron は無料プランで足りる。D1 への書き込みは状態が変わったときと 3 分おき(上流の既定)
- **上流を上げるときは worker.ts も見る。** 上流の `worker/src/index.ts` の既定の export(`scheduled`)・`store.ts` の
  `getFromStore`/`setToStore`・callbacks の呼び方(`onIncident` は落ちている間の毎回、`env` は受けたものをそのまま渡す。
  入口は集める先を `Object.create(env)` で足すので、上流が `env` を写すようになると集められない)に頼っている。型が変わればビルドで止まる
- 何か落ちている間は、毎分 D1 を 1 回読む(まとめの状態)。書くのは家が丸ごと落ちてから戻るまでの間で、状態が変わったときだけ
