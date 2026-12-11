// Rallly(deploy/rallly。ch.doany.io)の「Microsoft でサインイン」に使うアプリ登録「rallly」。
// doany のテナントの人だけ(signInAudience: AzureADMyOrg)。単一テナントなので、Rallly の求める verified email の追加の claim は要らない
// (Rallly の docs「Single Sign-On」)。入れる人はさらに Rallly の ALLOWED_EMAILS で絞る。
// クライアントシークレットは持たない(state に秘密を入れない。entra-smtp.ts と同じ)。画面で作って deploy/rallly/secrets.sops.yaml に入れる。

import * as azuread from "@pulumi/azuread";

// 所有者を apply の資格情報のサービスプリンシパルにする(理由は entra-smtp.ts)
const APPLY_SP_OBJECT_ID = "7d33dc7d-8a60-4f90-86d8-b22405da8972";

// Microsoft Graph と、その委任の権限(どのテナントでも同じ ID)。Rallly(Auth.js の microsoft-entra-id)が求める分だけ
const MS_GRAPH_APP_ID = "00000003-0000-0000-c000-000000000000";
const GRAPH_DELEGATED_SCOPE_IDS = {
  "User.Read": "e1fe6dd8-ba31-4d61-89e7-88639da4683d",
  openid: "37f7f235-527c-4136-accd-4a02d197296e",
  email: "64a6cdd6-aab1-4aaf-94b8-3cc8405e90d0",
  profile: "14dad69e-099b-42c9-810b-d002981feec1",
};

const app = new azuread.Application("rallly", {
  displayName: "rallly",
  description: "deploy/rallly(ch.doany.io)の Microsoft サインイン。入れる人は Rallly の ALLOWED_EMAILS で絞る",
  signInAudience: "AzureADMyOrg",
  owners: [APPLY_SP_OBJECT_ID],
  api: { requestedAccessTokenVersion: 2 },
  web: { redirectUris: ["https://ch.doany.io/api/auth/callback/microsoft-entra-id"] },
  requiredResourceAccesses: [
    {
      resourceAppId: MS_GRAPH_APP_ID,
      resourceAccesses: Object.values(GRAPH_DELEGATED_SCOPE_IDS).map((id) => ({ id, type: "Scope" })),
    },
  ],
});

new azuread.ServicePrincipal("rallly", { clientId: app.clientId, owners: [APPLY_SP_OBJECT_ID] });

// deploy/rallly/rallly.yaml の MICROSOFT_CLIENT_ID に書く
export const ralllyClientId = app.clientId;
