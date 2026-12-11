# rallly

日程調整の [Rallly](https://github.com/lukevella/rallly)(`ry.doany.io`、AGPL-3.0)。候補日を出してリンクを送り、相手はアカウント無しで ○△× を付ける。
決まった日は参加者にカレンダーの招待をメールで送る(ICS と Google・Outlook への追加リンク付き)。

## ライセンス

ライセンスキーは入れていない。キー無しは**登録したユーザー 1 人まで**(サーバー全体で数える。ゲストの投票は数えない。
[Licensing](https://support.rallly.co/self-hosting/licensing))。超えても止まらないが、超えない。そのため登録とログインは `ALLOWED_EMAILS`(rallly.yaml)の info@doany.io だけにしてある。

## ログイン

- **メールのワンタイムコード**: 使わない(`EMAIL_LOGIN_ENABLED=false`)。ログインは下の Microsoft だけ。
- **Microsoft**: 共用のアプリ登録(pulumi/entra.ts にリダイレクト URI)。シークレットは deploy/auth と同じ値を secrets.sops.yaml の
  `microsoft-client-secret` に写してある。共用のシークレットを替えたらここも替える。
- **管理者**: 最初に Microsoft(info@doany.io)で入ったあと `/control-panel` で管理者を取る(`INITIAL_ADMIN_EMAIL`)。

## 入れていないもの

- **画像の置き場(S3)**: 無くても動く(プロフィールの画像とロゴを置けないだけ)。
- **Redis(Upstash)**: 無くても動く(セッションは DB、回数制限は Pod のメモリ)。
