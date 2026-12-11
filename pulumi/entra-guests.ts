// Entra の B2B ゲスト(Gmail などの外の人を doany のテナントに招いた人)。docs/entra.md「ゲスト」。
//
// **一覧は stack の secret の config `guests` に持つ**(メールアドレスをこの公開リポジトリに書かない)。未設定なら空の一覧で、
// 何も作らない。入れ方は README.md「Entra」。リソースの名前には `key`(g1 など)だけを使う。
//
// - **全員の UPN を `guest.<IdP>.<メールの @ より前>@doany.io` にする**(Graph の PATCH /users/{id})。招いたままの UPN は
//   `<メール>#EXT#@<テナント>.onmicrosoft.com` で、Twenty は UPN をメールアドレスとして使い、許可したドメイン(doany.io)で
//   入れる人を決める(deploy/twenty/README.md「誰が入れるか」)。azuread には既存の user の UPN を変えるリソースが無いので、
//   Terraform の microsoft/msgraph の update_resource を使う
// - **objectId が無い人だけ招く**(azuread.Invitation)。もう居る人(画面で招いた人)は objectId を書いて招待を作らない
// - **消さない。** 一覧から外しても user は残る(招待は retainOnDelete、update_resource は消しても何もしない)。apply の鍵に
//   user を消す権限も無い。消すときは画面で
//
// Graph の権限(アプリケーション)は Pulumi の外で付けて管理者の同意を済ませてある: preview は User.Read.All、
// apply は User.Invite.All と User.ReadUpdate.All(README.md「Entra」)。

import * as pulumi from "@pulumi/pulumi";
import * as azuread from "@pulumi/azuread";
import * as msgraph from "@pulumi/msgraph";

type Guest = {
  // リソースの名前(g1 など)。一度決めたら変えない(変えると作り直しになる)
  key: string;
  // もう居る人の user のオブジェクト ID。無ければ招く
  objectId?: string;
  email: string;
  // UPN の <IdP>。無ければメールのドメインの最初の段(gmail.com なら gmail)
  idp?: string;
};

const DOMAIN = "doany.io";

// getSecretObject は Output を返し、人ごとのリソースを作るのに中身を同期で読めない。そこで形(key と objectId)は
// getObject で読み、メールアドレスとそこから作る UPN は pulumi.secret で包んで state に平文で残さない
// (secret の config を getObject で読んでも、値は暗号化されたまま Pulumi.prod.yaml に残る)
const guests = new pulumi.Config().getObject<Guest[]>("guests") ?? [];

const keys = new Set<string>();
for (const guest of guests) {
  if (!/^[a-z0-9-]+$/.test(guest.key)) throw new Error(`guests の key は英小文字・数字・- だけ: ${guest.key}`);
  if (keys.has(guest.key)) throw new Error(`guests の key が重なっている: ${guest.key}`);
  keys.add(guest.key);

  const at = guest.email.lastIndexOf("@");
  if (at <= 0) throw new Error(`guests の ${guest.key} の email が正しくない`);
  const local = guest.email.slice(0, at);
  const idp = guest.idp ?? guest.email.slice(at + 1).split(".")[0];
  const upn = pulumi.secret(`guest.${idp}.${local}@${DOMAIN}`);

  const userId: pulumi.Input<string> =
    guest.objectId ??
    new azuread.Invitation(
      `guest-${guest.key}`,
      { userEmailAddress: pulumi.secret(guest.email), redirectUrl: "https://myapps.microsoft.com" },
      { retainOnDelete: true },
    ).userId;

  new msgraph.UpdateResource(`guest-${guest.key}-upn`, {
    // objectId も PR の preview のコメント(公開)に出さない
    url: pulumi.secret(pulumi.interpolate`users/${userId}`),
    body: { userPrincipalName: upn },
  });
}
