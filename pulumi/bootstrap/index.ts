// main の Pulumi(../)が CI で動くための土台。CI の鍵では作れない・直せないものだけを持つ(../README.md「土台」)。
// **持ち主が手元で、自分のログイン(cf・gh・az)で流す。** CI は流さない。
//
//   - R2 の state の置き場 doany-pulumi
//   - CI の Cloudflare の API トークン 2 つと、それを入れる GitHub の secret
//   - UptimeFlare のデプロイのトークン・ステータスページのパスワードと、その secret(Environment uptimeflare)
//   - Azure のサブスクリプション doa(Alias)と、CI のアプリ登録への RBAC

import { createHash } from "node:crypto";
import * as authorization from "@pulumi/azure-native/authorization";
import { Provider as AzureProvider } from "@pulumi/azure-native/provider";
import * as subscription from "@pulumi/azure-native/subscription";
import * as cloudflare from "@pulumi/cloudflare";
import * as github from "@pulumi/github";
import * as pulumi from "@pulumi/pulumi";
import * as random from "@pulumi/random";

// 今あるものは import で取り込む。失くして作り直すときは `pulumi config set adopt false` にして `pulumi up --refresh`
const adopt = new pulumi.Config().getBoolean("adopt") ?? true;
const imp = (id: string) => (adopt ? { import: id } : {});

// ---- Cloudflare

const accountId = process.env.CLOUDFLARE_ACCOUNT_ID;
if (!accountId) throw new Error("CLOUDFLARE_ACCOUNT_ID が要る");

// main の state の置き場。protect を外さないこと(消すと main の state が丸ごと無くなる)
const STATE_BUCKET = "doany-pulumi";
new cloudflare.R2Bucket(
  STATE_BUCKET,
  { accountId, name: STATE_BUCKET, location: "apac", storageClass: "Standard" },
  { protect: true, ...imp(`${accountId}/${STATE_BUCKET}/default`) },
);

const zone = cloudflare.getZoneOutput({ filter: { name: "doany.io" } });

// 権限の ID は名前から引く(ID は Cloudflare が決める)
const groups = cloudflare.getAccountApiTokenPermissionGroupsListOutput({ accountId });
const group = (name: string) =>
  groups.results.apply((rs) => {
    const g = rs.find((r) => r.name === name);
    if (!g) throw new Error(`権限 ${name} が見つからない`);
    return { id: g.id };
  });

const account = { [`com.cloudflare.api.account.${accountId}`]: "*" };
// state のロックに要る。doany-pulumi だけ
const stateBucket = { [`com.cloudflare.edge.r2.bucket.${accountId}_default_${STATE_BUCKET}`]: "*" };
const zoneResources = zone.zoneId.apply((id) => JSON.stringify({ [`com.cloudflare.api.account.zone.${id}`]: "*" }));

// PR(preview)は読むだけ、main(apply)は書く。state のバケットはどちらも書く
const tokens = {
  preview: new cloudflare.AccountToken("preview", {
    accountId,
    name: "gitops pulumi preview (R2 read + state)",
    policies: [
      {
        effect: "allow",
        resources: JSON.stringify(account),
        permissionGroups: [
          group("Workers R2 Storage Metadata Read"),
          group("Notifications Read"),
          // dns.ts の Cloudflare から送るメール(送り元のドメインと確認済みの宛先)
          group("Email Sending Read"),
          group("Email Routing Addresses Read"),
          // トンネル doany を消したら外す(dns.ts が持っていた名残り)
          group("Cloudflare Tunnel Read"),
          // dns.ts の Ruleset
          group("Account Rulesets Read"),
        ],
      },
      { effect: "allow", resources: JSON.stringify(stateBucket), permissionGroups: [group("Workers R2 Storage Bucket Item Write")] },
      { effect: "allow", resources: zoneResources, permissionGroups: ["Zone Read", "DNS Read", "Zone Settings Read", "Zone Transform Rules Read", "Cache Settings Read"].map(group) },
    ],
  }),
  apply: new cloudflare.AccountToken("apply", {
    accountId,
    name: "gitops pulumi apply (R2 write + state)",
    policies: [
      {
        effect: "allow",
        resources: JSON.stringify(account),
        permissionGroups: [
          group("Workers R2 Storage Write"),
          group("Notifications Write"),
          group("Email Sending Write"),
          group("Email Routing Addresses Write"),
          // トンネル doany を消してから外す(消すのにこの権限が要る)
          group("Cloudflare Tunnel Write"),
          group("Account Rulesets Read"),
        ],
      },
      { effect: "allow", resources: JSON.stringify(stateBucket), permissionGroups: [group("Workers R2 Storage Bucket Item Write")] },
      { effect: "allow", resources: zoneResources, permissionGroups: ["Zone Read", "DNS Write", "Zone Settings Write", "Zone Transform Rules Write", "Cache Settings Write"].map(group) },
    ],
  }),
};

// ---- GitHub の secret(danything/gitops)。値は上のトークンから作る

const gh = new github.Provider("danything", { owner: "danything" });
const repository = "gitops";

// R2 の S3 API の鍵は、トークンの ID がアクセスキー、値の sha256 がシークレット
const secrets = (token: cloudflare.AccountToken) => ({
  CLOUDFLARE_API_TOKEN: token.value,
  AWS_ACCESS_KEY_ID: token.id,
  AWS_SECRET_ACCESS_KEY: token.value.apply((v) => createHash("sha256").update(v).digest("hex")),
});

for (const [name, value] of Object.entries(secrets(tokens.preview))) {
  new github.ActionsSecret(
    `PREVIEW_${name}`,
    { repository, secretName: `PREVIEW_${name}`, plaintextValue: pulumi.secret(value) },
    { provider: gh },
  );
}
for (const [name, value] of Object.entries(secrets(tokens.apply))) {
  new github.ActionsEnvironmentSecret(
    name,
    { repository, environment: "pulumi-apply", secretName: name, plaintextValue: pulumi.secret(value) },
    { provider: gh },
  );
}

// ---- UptimeFlare(外形監視。../../uptimeflare/ と .github/workflows/uptimeflare.yml)
// デプロイの鍵は上流の wiki(Quickstart)の「Edit Cloudflare Workers」+ D1 Edit から要るものだけ。
// Workers Scripts はスクリプト単位に絞れないので、Environment `uptimeflare`(main だけ)に置く

const uptimeflareToken = new cloudflare.AccountToken("uptimeflare", {
  accountId,
  name: "gitops uptimeflare deploy",
  policies: [
    {
      effect: "allow",
      resources: JSON.stringify(account),
      permissionGroups: [group("Workers Scripts Write"), group("D1 Write"), group("Pages Write")],
    },
  ],
});

const environment = "uptimeflare";
const uptimeflareEnv = new github.RepositoryEnvironment(
  environment,
  { repository, environment, deploymentBranchPolicy: { protectedBranches: false, customBranchPolicies: true } },
  { provider: gh },
);
new github.RepositoryEnvironmentDeploymentPolicy(
  environment,
  { repository, environment: uptimeflareEnv.environment, branchPattern: "main" },
  { provider: gh },
);

// 値はここ(state)にしかない。見るのは `pulumi stack output uptimeflareStatusPassword --show-secrets`
const statusPassword = new random.RandomPassword("uptimeflare-status-password", { length: 32, special: false });

for (const [secretName, value] of Object.entries({
  UPTIMEFLARE_CLOUDFLARE_API_TOKEN: uptimeflareToken.value,
  UPTIMEFLARE_STATUS_PASSWORD: statusPassword.result,
})) {
  new github.ActionsEnvironmentSecret(
    secretName,
    { repository, environment: uptimeflareEnv.environment, secretName, plaintextValue: pulumi.secret(value) },
    { provider: gh },
  );
}
export const uptimeflareStatusPassword = statusPassword.result;

// この stack 自身の state を R2 に置くときの鍵(apply のものを使う。README.md「土台」)
const applySecrets = secrets(tokens.apply);
export const stateAccessKeyId = pulumi.secret(applySecrets.AWS_ACCESS_KEY_ID);
export const stateSecretAccessKey = pulumi.secret(applySecrets.AWS_SECRET_ACCESS_KEY);

// ---- Azure

// サブスクリプション doa(汎用。Alias の名前は作ったときの doa-relay のまま。Alias は改名できない)。
// 作った人がサブスクリプションの Owner になる。**Alias を消してもサブスクリプションは消えない**(解約はポータルから)
const SUBSCRIPTION_ID = "da9443de-6e7b-4e18-861c-404f083451f6";

// Doa の MCA の請求アカウント。billing profile と invoice section は表示名「Doa」で引く(作るときだけ。import のときは引かない)
const BILLING_ACCOUNT = "17a9c70f-396d-5e6c-623a-bab6e90a47cf:ceb4ed9b-8ed3-4169-803a-75df8c52fcee_2019-05-31";
const lookupBillingScope = () => authorization.getClientTokenOutput().token.apply(async (token) => {
  const base = `/providers/Microsoft.Billing/billingAccounts/${BILLING_ACCOUNT}`;
  const doa = async (path: string) => {
    const res = await fetch(`https://management.azure.com${path}?api-version=2024-04-01`, {
      headers: { Authorization: `Bearer ${token}` },
    });
    if (!res.ok) throw new Error(`${path}: ${res.status}`);
    const { value } = (await res.json()) as { value: { id: string; properties: { displayName: string } }[] };
    const found = value.find((v) => v.properties.displayName === "Doa");
    if (!found) throw new Error(`${path} に「Doa」が無い`);
    return found.id;
  };
  const profile = await doa(`${base}/billingProfiles`);
  return doa(`${profile}/invoiceSections`);
});

const alias = new subscription.Alias(
  "doa",
  { aliasName: "doa-relay", properties: { displayName: "doa", workload: "Production", billingScope: adopt ? undefined : lookupBillingScope() } },
  // properties は作るときにしか使われない(読み返すと形が違う)
  { protect: true, ignoreChanges: ["properties"], ...imp("/providers/Microsoft.Subscription/aliases/doa-relay") },
);
export const azureSubscriptionId = alias.properties.subscriptionId;

// CI のアプリ登録(../entra-ci.ts の 2 つ)の service principal のオブジェクト ID。アプリを作り直したら直す
const APPLY_PRINCIPAL = "7d33dc7d-8a60-4f90-86d8-b22405da8972";
const PREVIEW_PRINCIPAL = "287c5bd9-d713-4221-b359-0f9e5d5d4202";
// 組み込みの Reader と、ロール・割り当ての名前(GUID。決めておくと import できる)
const READER = "acdd72a7-3385-48ef-bd42-f606fba81ae7";
const RELAY_ROLE = "fc9904f6-4950-48fc-813f-c23cafb3454c";
const APPLY_ASSIGNMENT = "534cdcf1-6fdd-4cac-b19d-a1421d51221e";
const PREVIEW_ASSIGNMENT = "e5998c2f-a0d5-4426-a581-fa511907ac55";

const scope = pulumi.interpolate`/subscriptions/${azureSubscriptionId}`;
const authz = (kind: string, name: string) => imp(`/subscriptions/${SUBSCRIPTION_ID}/providers/Microsoft.Authorization/${kind}/${name}`);
const opts = { provider: new AzureProvider("doa", { subscriptionId: azureSubscriptionId }) };

// apply: 中継 VM(../azure.ts)を作るのに要るものだけ(Contributor を VM の種類に絞ったもの)。
// ロールと割り当ては読むだけ(Microsoft.Authorization/*/read)なので、CI は自分の権限を広げられない
const role = new authorization.RoleDefinition(
  "relay-apply",
  {
    roleDefinitionId: RELAY_ROLE,
    scope,
    roleName: "gitops pulumi relay",
    description: "danything/gitops の Pulumi(pulumi/azure.ts)が中継 VM を作るのに要る権限だけ",
    roleType: "CustomRole",
    assignableScopes: [scope],
    permissions: [
      {
        actions: [
          "Microsoft.Authorization/*/read",
          "Microsoft.Resources/subscriptions/read",
          "Microsoft.Resources/subscriptions/resourceGroups/*",
          "Microsoft.Network/virtualNetworks/*",
          "Microsoft.Network/networkSecurityGroups/*",
          "Microsoft.Network/publicIPAddresses/*",
          "Microsoft.Network/networkInterfaces/*",
          "Microsoft.Compute/virtualMachines/*",
          "Microsoft.Compute/disks/*",
        ],
        notActions: [],
        // Azure が返す形に揃える(無いと import のあとに差分が出る)
        dataActions: [],
        notDataActions: [],
      },
    ],
  },
  // import で permissions の形の差が出ると取り込めないので見ない。中身を変えるときは外して流す
  { ...opts, ...authz("roleDefinitions", RELAY_ROLE), ignoreChanges: ["permissions"] },
);
new authorization.RoleAssignment(
  "relay-apply",
  { roleAssignmentName: APPLY_ASSIGNMENT, scope, roleDefinitionId: role.id, principalId: APPLY_PRINCIPAL, principalType: "ServicePrincipal" },
  { ...opts, ...authz("roleAssignments", APPLY_ASSIGNMENT) },
);
// preview: 読むだけ
new authorization.RoleAssignment(
  "relay-preview",
  {
    roleAssignmentName: PREVIEW_ASSIGNMENT,
    scope,
    roleDefinitionId: pulumi.interpolate`${scope}/providers/Microsoft.Authorization/roleDefinitions/${READER}`,
    principalId: PREVIEW_PRINCIPAL,
    principalType: "ServicePrincipal",
  },
  { ...opts, ...authz("roleAssignments", PREVIEW_ASSIGNMENT) },
);
// リソースプロバイダー(Microsoft.Compute・Microsoft.Network)の登録は azure-native に無いので az で(../README.md「土台」)
