# backup

PVC のバックアップは VolSync([../volsync/application.yaml](../volsync/application.yaml)。PVC ごとにスナップショットから restic で R2 へ)。
ここに置くのはその見張りと、PVC ではない etcd のスナップショット。2026-11 に k8up の後を継いだ(経緯は ROADMAP.md)。

| | 何 | 時刻(UTC) |
| --- | --- | --- |
| 各アプリの `deploy/volsync.yaml`(VolSync 本体は [../volsync/](../volsync/)) | PVC ごとの ReplicationSource。保持は日次 7・週次 4・月次 6(録画だけ 1 世代) | 18:00〜20:00(5 分おきに 1 本、録画は最後。割り当ては [../volsync/application.yaml](../volsync/application.yaml)) |
| [etcd-snapshot.yaml](etcd-snapshot.yaml) | etcd のスナップショット(`<bucket>/etcd`)。保持は日次 7・週次 4 | 17:30 |
| [notify.yaml](notify.yaml) | 全部の ReplicationSource と etcd-snapshot が 26 時間以内に成功したかを、日次で通知の部屋に 1 行 | 21:00 |
| [restore-check.yaml](restore-check.yaml) | 毎月 1 日、全部の PVC の最新を実際に取り出して開けるかを確かめる | 06:00(1 日) |

戻し方は [../../recovery/README.md](../../recovery/README.md) の 6(populator で PVC を作ると埋まる)。

## 秘密

**Secret `backup` は [secrets.sops.yaml](secrets.sops.yaml)**(SOPS。`tools/t sops edit` で直す)。
キーは `endpoint` / `bucket` / `accessKeyId` / `secretAccessKey` / `repoPassword` / `mattermostWebhook` の 6 つ。
VolSync の Secret(`volsync-<pvc>`。各 namespace の secrets.sops.yaml)も同じ R2 の資格情報とパスワード(変えるときは全部)。
値は `recovery/env.age` にもある。

`mattermostWebhook` は名前は据え置きで、中身は Matrix の部屋 `server` の webhook([../matrix/README.md](../matrix/README.md)「通知のルーム」)。

## PVC を足すとき・やめるとき

**取る定義はアプリと一緒に置く**(そのアプリのリポジトリの `deploy/volsync.yaml`。gitops の中のアプリは `../<アプリ>/volsync.yaml`)。
アプリを消せば定義も消えるので、gitops を直す必要は無い。戻すときは各 PVC の `dataSourceRef`(volsync.yaml の `<pvc>-dst`)で、PVC を作ると `<pvc>-dst` が最後に戻した中身で埋まる(入れ直したクラスタなら R2 の最新。今あるクラスタでは先に戻し直させる。../../recovery/README.md の 6)。

- **足す**: アプリの secrets.sops.yaml に `volsync-<pvc>` の secretTemplate(ほかの PVC のものを写してリポジトリだけ変える)、`volsync.yaml` に ReplicationSource・ReplicationDestination(`<pvc>-dst`。
  capacity は PVC と同じ)を 1 組足し、PVC に `dataSourceRef` で `<pvc>-dst` を書く(ほかのアプリの volsync.yaml と pvc.yaml を写す。時刻は [../volsync/application.yaml](../volsync/application.yaml) の一覧の空きを使い、一覧にも足す)。
  `<pvc>-dst` は `copyMethod: Snapshot`・`cleanupTempPVC: false`・`enableFileDeletion: true`・`cleanupCachePVC: true` にする
  (**`cleanupTempPVC: true` にしない。** 作業用の PVC を消すと PV が消えずに残り、スナップショットを消すと populator が埋められなくなる。理由は application.yaml の先頭)。
  `trigger.manual` は何かの値を入れておく(変えると戻し直す)。
  **dataSourceRef は PVC を作るときにしか書けない**(今ある PVC に足しても効かない。Argo CD は差分を見ない設定)。新しいアプリなら secrets.sops.yaml ごと作る。
  その namespace に `volsync.backube/privileged-movers: "true"` の注釈があるかを見る(無いと mover が root で動けず、読めないファイルで落ちる)。
  大きくて開いて見るものが無い PVC(録画など)は、ReplicationSource に注釈 `backup.doany.io/restore-check: check-only` を付けると、
  月次の [restore-check](restore-check.yaml) が取り出さずに `restic check` の 1% だけにする。
  毎日でない PVC(録画は週 1 回)は注釈 `backup.doany.io/max-age-hours` に時間を書くと、[notify](notify.yaml) が 26 時間の代わりにその時間で見る
- **やめる**: 定義を消す(アプリごと消すなら何もしない)。**PVC を残したまま取るのだけやめるなら、R2 のリポジトリも消す**(残すと、あとで同じ名前の PVC を作ったときに古い中身で埋まる)。
  アプリごとやめたときもリポジトリ `<bucket>/volsync/<namespace>/<pvc>` は R2 に残る。要らなければ `rclone purge` か R2 の画面で消す

## バケットの中

`<bucket>/volsync/<namespace>/<pvc>`(PVC ごと)と `<bucket>/etcd` だけ。
k8up の頃のリポジトリ(バケットの根。host が namespace)は 2026-11-01 に消した(VolSync からの全件の取り出し確認が通ったあと)。
それより前のものは戻せない。
