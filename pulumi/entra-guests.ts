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

// UPN の @ の前に使える文字(Entra の UPN の決まりのうち、メールの @ の前でふつう使うもの)。. で始まる・終わるのは不可
const UPN_PART = /^[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]+)*$/;

// エラーにメールアドレスを書かない(CI のログは公開)。key だけで指す
if (!Array.isArray(guests)) throw new Error("guests は配列");
const keys = new Set<string>();
const upns = new Set<string>();
for (const [i, guest] of guests.entries()) {
  if (typeof guest !== "object" || guest === null) throw new Error(`guests[${i}] がオブジェクトでない`);
  // 形の合わない key は値を出さない(メールアドレスを入れ間違えていることがある)
  if (typeof guest.key !== "string" || !/^[a-z0-9-]+$/.test(guest.key)) {
    throw new Error(`guests[${i}] の key は英小文字・数字・- の文字列`);
  }
  if (keys.has(guest.key)) throw new Error(`guests の key が重なっている: ${guest.key}`);
  keys.add(guest.key);
  if (typeof guest.email !== "string") throw new Error(`guests の ${guest.key} に email が無い`);
  if (guest.idp !== undefined && typeof guest.idp !== "string") throw new Error(`guests の ${guest.key} の idp は文字列`);
  if (
    guest.objectId !== undefined &&
    !(typeof guest.objectId === "string" && /^[0-9a-f]{8}-([0-9a-f]{4}-){3}[0-9a-f]{12}$/i.test(guest.objectId))
  ) {
    throw new Error(`guests の ${guest.key} の objectId が GUID の形でない`);
  }

  const email = guest.email.trim();
  const at = email.lastIndexOf("@");
  if (at <= 0 || at === email.length - 1) throw new Error(`guests の ${guest.key} の email に @ の前か後が無い`);
  const local = email.slice(0, at);
  if (!UPN_PART.test(local)) throw new Error(`guests の ${guest.key} の email の @ の前が UPN に使えない`);
  const idp = guest.idp ?? email.slice(at + 1).split(".")[0].toLowerCase();
  if (!idp || !/^[a-z0-9-]+$/.test(idp)) throw new Error(`guests の ${guest.key} の idp は英小文字・数字・- だけ`);
  const upnPlain = `guest.${idp}.${local}@${DOMAIN}`;
  // UPN は大文字と小文字を区別しない
  if (upns.has(upnPlain.toLowerCase())) throw new Error(`guests の ${guest.key} の UPN がほかの人と重なっている`);
  upns.add(upnPlain.toLowerCase());
  const upn = pulumi.secret(upnPlain);

  const userId: pulumi.Input<string> =
    guest.objectId ??
    new azuread.Invitation(
      `guest-${guest.key}`,
      { userEmailAddress: pulumi.secret(email), redirectUrl: "https://myapps.microsoft.com" },
      { retainOnDelete: true },
    ).userId;

  new msgraph.UpdateResource(`guest-${guest.key}-upn`, {
    // objectId も PR の preview のコメント(公開)に出さない
    url: pulumi.secret(pulumi.interpolate`users/${userId}`),
    body: { userPrincipalName: upn },
  });
}
