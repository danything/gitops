# Entra ID のアプリロールと、oauth2-proxy のセッション

## いまの決まり

**認可はアプリロールで決める。テナントに認可用のグループは無い**。
共用のアプリ登録 `Main`(client id `b0fa498f-7e6a-4fe1-a1c6-16fbbb6f397e`)にロール `Admins`(値 `admin`)があり、
各アプリはトークンの `roles` に `admin` があれば管理者にする。ロールとリダイレクト URI は Pulumi が持つ([../pulumi/entra.ts](../pulumi/entra.ts))。

- **ロールはユーザーに直接割り当てる。** テナントに Entra ID P1/P2 が無く、グループ単位の割り当てができない。管理者が増えたらその人にも割り当てる
- **`appRoleAssignmentRequired` は `false` のまま**(本人)。`はい` にすると、ロールの無い人が `Main` の後ろのアプリ全部から締め出され、
  人を足すたびに割り当てが要る。誰が入れるかはテナントに居るかどうか、何ができるかは各アプリ側で絞る
- ロールにした理由: 設定が読める(`g, admin, role:admin`)、ロール名は他の IdP にも移せる、トークンがテナントのグループの数に左右されない

| どこ | 何を見るか |
| --- | --- |
| oauth2-proxy(`auth` / `auth-sub`) | `OAUTH2_PROXY_OIDC_GROUPS_CLAIM=roles`、`ALLOWED_GROUPS=admin`(ロールも `groups` として扱う) |
| Argo CD | `scopes: '[roles, email]'`、`policy.csv` に `g, admin, role:admin` |
| denpa | `roles`(`src/lib/server/oidc.ts`) |
| ブログのコメント(danything/site) | `roles`(`OIDC_ADMIN_GROUPS=admin`。`src/Doany/Comments/Oidc.cs`) |

## 共用のシークレットを替える

`Main` のクライアントシークレットは期限つき(2026-12-16 に一度切れた)。SOPS にあるもの(`deploy/auth` の `oidc-client-secret` など)のほかに、
**NetBird の外部 IdP はシークレットを NetBird のストアに持つ**ので、別に替える。

1. 新しい値を Environment `pulumi-apply` の secret `NEW_ENTRA_CLIENT_SECRET` に入れる(表示させずに `sops -d --extract … | gh secret set … --env pulumi-apply`)
2. Actions の `netbird idp secret` を main で流す(先に Entra で新しい値を確かめ、通ったら `PUT /api/identity-providers/{id}`)
3. `NEW_ENTRA_CLIENT_SECRET` を消す

## ゲストを足したときに使えるもの

方針は「**使うものは全部使える、管理は `admin` のロールを持つ人(info@)だけ**」(本人)。
ゲストを Entra に招くだけで、割り当てなどは要らない。

**ゲストの招待と UPN は Pulumi が持つ**([../pulumi/entra-guests.ts](../pulumi/entra-guests.ts)。足し方は [../pulumi/README.md](../pulumi/README.md)「ゲスト」)。

- 一覧は stack の secret の config `guests`(メールアドレスを公開のリポジトリに書かない)。持ち主が手元で `pulumi config set --secret --path …` で入れる
- **UPN は `guest.<IdP>.<名前>@doany.io`**(Gmail の `someone@gmail.com` なら `guest.gmail.someone@doany.io`)。Twenty は UPN をメールアドレスとして使い、
  許可したドメイン `doany.io` の人を入れる([../deploy/twenty/README.md](../deploy/twenty/README.md)「誰が入れるか」)。招いたままの UPN(`…#EXT#@…`)では入れない
- Graph の権限は Pulumi の外で付けて管理者の同意を済ませてある(preview は `User.Read.All`、apply は `User.Invite.All` と `User.ReadUpdate.All`)。
  **消す権限は無い。** 一覧から外しても user は消えない。消すときは画面で

| 種類 | ゲスト | 決めているところ |
| --- | --- | --- |
| Matrix・Element、Forgejo(チーム members)、denpa・ashi・ブログのコメントなど | 入れる・使える | 割り当て必須が `false`。初回のログインでアカウントが自動で作られる |
| NetBird(VPN) | 入れる・家の LAN に届く | 方針が All の組(pulumi/netbird.ts) |
| Argo CD・Kubernetes(Headlamp)・Hubble | 見るだけ | Argo CD は `policy.default: role:readonly`、Kubernetes は `entra:viewer`、Hubble は前段でロールを見ない |
| AdGuard Home・Prometheus・Alertmanager・ennichi・`*.s.doany.io` | 入れない | 前段(oauth2-proxy)やアプリが `admin` のロールを求める |

Matrix の ID はメールの @ の前から作るので、前半が同じ人が 2 人居ると 2 人目は入れない(deploy/matrix/README.md)。
Forgejo の members から外したいときは [../deploy/forgejo/README.md](../deploy/forgejo/README.md)「誰が何をできるか」。

## oauth2-proxy のセッションは Cookie だけ(redis なし)

セッションを大きくしていたのは **ID・アクセス・リフレッシュの 3 つのトークンそのもの**(合わせて 4 KB 超)。
**`OAUTH2_PROXY_SESSION_COOKIE_MINIMAL=true`** でそれを落とし、Email と User だけを Cookie に持つ。
`--pass-authorization-header` / `--set-authorization-header` / `--pass-access-token` / `--cookie-refresh` とは併用できない(使っていない)。
redis に戻すなら `SESSION_STORE_TYPE=redis` と `REDIS_CONNECTION_URL` を足して入れ直す(セッションは消える)。

効いたかは oauth2-proxy のログで見る。`groups:[admin]` ならロールで通り、`refresh_token:false` ならトークンが落ちている。

```shell
kubectl logs -n auth deploy/auth --since=10m | grep AuthSuccess
```

**`OIDC_GROUPS_CLAIM` を generic な `oidc` プロバイダで使うと `groups` スコープを勝手に要求し、Entra に AADSTS650053 で断られる**
(`deploy/auth/deployment.yaml` のコメント)。いまは `entra-id` プロバイダで `OAUTH2_PROXY_SCOPE` も明示している。
