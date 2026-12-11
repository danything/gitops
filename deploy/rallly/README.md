# rallly

日程調整の [Rallly](https://github.com/lukevella/rallly)(`ch.doany.io`、AGPL-3.0)。候補日を出してリンクを送り、相手はアカウント無しで ○△× を付ける。
決まった日は参加者にカレンダーの招待をメールで送る(ICS と Google・Outlook への追加リンク付き)。

## ライセンス

ライセンスキーは入れていない。キー無しは**登録したユーザー 1 人まで**(サーバー全体で数える。ゲストの投票は数えない。
[Licensing](https://support.rallly.co/self-hosting/licensing))。超えても止まらないが、超えない。そのため登録とログインは `ALLOWED_EMAILS`(rallly.yaml)の info@doany.io だけにしてある。

## ログイン

- **メールのワンタイムコード**: info@doany.io に届く(送るのは ../smtp-relay)。
- **Microsoft**: アプリ登録 rallly(pulumi/entra-rallly.ts。doany のテナントだけ)。クライアントシークレットは Pulumi が持たないので、
  Entra の画面でアプリ登録 rallly に作り、secrets.sops.yaml の `rallly` に `microsoft-client-secret` として入れ、rallly.yaml に
  `MICROSOFT_TENANT_ID`・`MICROSOFT_CLIENT_ID`(Pulumi の出力 `ralllyClientId`)・`MICROSOFT_CLIENT_SECRET` を足す。期限は pulumi.yml の expiry が知らせる。
- **管理者**: 最初に info@doany.io で入ったあと `/control-panel` で管理者を取る(`INITIAL_ADMIN_EMAIL`)。

## 入れていないもの

- **画像の置き場(S3)**: 無くても動く(プロフィールの画像とロゴを置けないだけ)。
- **Redis(Upstash)**: 無くても動く(セッションは DB、回数制限は Pod のメモリ)。
