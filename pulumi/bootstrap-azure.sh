#!/bin/sh
# 中継 VM のサブスクリプションを作る最初の 1 回(../docs/relay.md「1」、README.md「中継 VM」)。
# **持ち主(info@doany.io。Doa の MCA の請求アカウントの所有者)が手元で流す。** CI にはサブスクリプションを作る権限も、
# 自分にロールを付ける権限も無いので、ここだけ持ち主の az のログインで当てる。2 回目からは CI(OIDC)が当てる。
#
# 作るもの(azure.ts の relaySubscription。--target で絞るので Cloudflare・Entra・NetBird には触らない):
#   - サブスクリプションの Alias(doa-relay。billing profile と invoice section「Doa」の下、workload は Production)
#   - そのサブスクリプションの RBAC: apply 用のアプリに VM まわりだけのロール、preview 用のアプリに Reader
# Pulumi の外でするもの:
#   - invoice section の「Azure subscription creator」を apply 用のアプリに(MCA の invoice section の請求のロールは
#     POST の createBillingRoleAssignment だけで、azure-native にリソースが無い。billing の role assignment のリソースは EA 用)
#   - リソースプロバイダー(Microsoft.Compute・Microsoft.Network)の登録
#
# 流し方(ホストには何も入れない。tools/ のコンテナの中で):
#   tools/t.ps1                                 # コンテナのシェルに入る(リポジトリは /repo、HOME は /repo/.home)
#   export CLOUDFLARE_ACCOUNT_ID=… CLOUDFLARE_ZONE_ID=…      # プログラムがこの 2 つを読む(index.ts・dns.ts)
#   export AWS_ACCESS_KEY_ID=… AWS_SECRET_ACCESS_KEY=…       # state の置き場(R2 の doany-pulumi)に書ける鍵
#   export CLOUDFLARE_API_TOKEN=… NB_PAT=…                   # 読み取りのもの(PREVIEW_*)でよい。下の「要検証」
#   sh pulumi/bootstrap-azure.sh <apply 用のクライアント ID> <preview 用のクライアント ID>
#
# 要るもの:
#   - state の backend: s3://doany-pulumi(R2。endpoint は CLOUDFLARE_ACCOUNT_ID から作る)。AWS_* は R2 の S3 API の鍵
#     (README.md「鍵と state」。apply 用の Cloudflare のトークンから作るか、doany-pulumi に Bucket Item Write のある自分のトークン)
#   - secret の復号: スタックの secrets provider はパスフレーズ(Pulumi.prod.yaml の encryptionsalt)。
#     PULUMI_CONFIG_PASSPHRASE_FILE(既定はコンテナの中の ~/.config/doany/pulumi-passphrase = /repo/.home/.config/doany/…)
#   - クライアント ID はリポジトリの Variables の AZURE_CLIENT_ID(Environment pulumi-apply)と PREVIEW_AZURE_CLIENT_ID
#
# 要検証(まだ誰も流していない):
#   - --target でも、触らないリソースの provider(Cloudflare・NetBird・azuread)が設定のために鍵を読むか。読むなら上の読み取りの鍵で足りる
#   - サブスクリプションの無いログイン(--allow-no-subscriptions)で、azure-native の既定の provider が Alias を作れるか
#   - Alias を作った人が新しいサブスクリプションの Owner になり、続けてロールを作れるか
#   - CI(preview の Reader)が週次の refresh で Alias を読めるか
#
# **確かめてから当てる。** pulumi up は確認を聞く(--yes を付けない)。秘密は表示しない。
set -eu

APPLY_CLIENT_ID=${1:?usage: bootstrap-azure.sh <apply のクライアント ID> <preview のクライアント ID>}
PREVIEW_CLIENT_ID=${2:?usage: bootstrap-azure.sh <apply のクライアント ID> <preview のクライアント ID>}
: "${CLOUDFLARE_ACCOUNT_ID:?CLOUDFLARE_ACCOUNT_ID が要る}" "${CLOUDFLARE_ZONE_ID:?CLOUDFLARE_ZONE_ID が要る}"
: "${AWS_ACCESS_KEY_ID:?state の置き場の鍵(AWS_ACCESS_KEY_ID)が要る}" "${AWS_SECRET_ACCESS_KEY:?AWS_SECRET_ACCESS_KEY が要る}"
export PULUMI_CONFIG_PASSPHRASE_FILE="${PULUMI_CONFIG_PASSPHRASE_FILE:-$HOME/.config/doany/pulumi-passphrase}"
[ -r "$PULUMI_CONFIG_PASSPHRASE_FILE" ] || { echo "パスフレーズのファイルが無い: $PULUMI_CONFIG_PASSPHRASE_FILE" >&2; exit 1; }
export PULUMI_BACKEND_URL="${PULUMI_BACKEND_URL:-s3://doany-pulumi?endpoint=https://$CLOUDFLARE_ACCOUNT_ID.r2.cloudflarestorage.com&region=auto}"
export DO_NOT_TRACK=1 PULUMI_SKIP_UPDATE_CHECK=true

# CI 用の OIDC の設定が残っていると azure-native / azuread がそちらで入ろうとする。az のログインを使わせる
unset ARM_USE_OIDC ARM_CLIENT_ID ARM_CLIENT_SECRET ARM_OIDC_TOKEN ARM_SUBSCRIPTION_ID

# Doa の MCA の請求アカウント(azure.ts の BILLING_ACCOUNT と同じ)
BA=17a9c70f-396d-5e6c-623a-bab6e90a47cf:ceb4ed9b-8ed3-4169-803a-75df8c52fcee_2019-05-31
API=https://management.azure.com/providers/Microsoft.Billing/billingAccounts/$BA
V=api-version=2024-04-01
STACK=prod
P=urn:pulumi:$STACK::doany-cloudflare

cd "$(dirname -- "$0")"

# 1. サインイン。コードは持ち主がブラウザで入れる(wslc はホストのネットワークを使えないので、戻ってくる方式は使えない)
echo "== az login(info@doany.io で)"
az login --use-device-code --allow-no-subscriptions --output none
TENANT=$(az account show --query tenantId -o tsv)

# 2. billing profile と invoice section の ID(表示名はどちらも「Doa」)
echo "== billing profile と invoice section を引く"
BP=$(az rest --method get --url "$API/billingProfiles?$V" --query "value[?properties.displayName=='Doa'].name | [0]" -o tsv)
[ -n "$BP" ] || { echo "billing profile「Doa」が見つからない" >&2; exit 1; }
IS=$(az rest --method get --url "$API/billingProfiles/$BP/invoiceSections?$V" --query "value[?properties.displayName=='Doa'].name | [0]" -o tsv)
[ -n "$IS" ] || { echo "invoice section「Doa」が見つからない" >&2; exit 1; }
echo "billing profile: $BP / invoice section: $IS"

# 3. CI のアプリ登録の service principal のオブジェクト ID(エンタープライズ アプリケーションのほう。アプリ登録のオブジェクト ID ではない)
APPLY_SP=$(az ad sp show --id "$APPLY_CLIENT_ID" --query id -o tsv)
PREVIEW_SP=$(az ad sp show --id "$PREVIEW_CLIENT_ID" --query id -o tsv)
echo "service principal: apply $APPLY_SP / preview $PREVIEW_SP"

# 4. invoice section の「Azure subscription creator」を apply 用のアプリに(Pulumi のリソースが無いので az rest)。
#    **これがあると CI(main の up)が Doa の請求でサブスクリプションを増やせる。** Alias を作り直すときに要る。
#    要らないと決めたら SKIP_SUBSCRIPTION_CREATOR=1 で飛ばす
if [ "${SKIP_SUBSCRIPTION_CREATOR:-}" != 1 ]; then
	echo "== invoice section の Azure subscription creator を apply 用のアプリに"
	ROLE=$(az rest --method get --url "$API/billingProfiles/$BP/invoiceSections/$IS/billingRoleDefinitions?$V" \
		--query "value[?properties.roleName=='Azure subscription creator'].id | [0]" -o tsv)
	[ -n "$ROLE" ] || { echo "ロール「Azure subscription creator」が見つからない" >&2; exit 1; }
	az rest --method post --url "$API/billingProfiles/$BP/invoiceSections/$IS/createBillingRoleAssignment?$V" \
		--body "{\"principalId\":\"$APPLY_SP\",\"principalTenantId\":\"$TENANT\",\"roleDefinitionId\":\"$ROLE\"}" --output none
fi

# 5. Pulumi の config(Pulumi.prod.yaml が書き換わる。あとで PR にしてマージする)
echo "== pulumi の config"
pulumi login --non-interactive "$PULUMI_BACKEND_URL" >/dev/null
pulumi install --no-plugins >/dev/null
pulumi config set --stack "$STACK" relaySubscription true
pulumi config set --stack "$STACK" relayBillingProfile "$BP"
pulumi config set --stack "$STACK" relayInvoiceSection "$IS"
pulumi config set --stack "$STACK" relayApplyPrincipalId "$APPLY_SP"
pulumi config set --stack "$STACK" relayPreviewPrincipalId "$PREVIEW_SP"

# 6. サブスクリプションと RBAC だけを当てる。ほかのリソース(Cloudflare・Entra・NetBird・R2)は対象にしない
TARGETS="
$P::azure-native:subscription:Alias::relay
$P::pulumi:providers:azure-native::relay
$P::azure-native:authorization:RoleDefinition::relay-apply
$P::azure-native:authorization:RoleAssignment::relay-apply
$P::azure-native:authorization:RoleAssignment::relay-preview
"
set --
for t in $TARGETS; do set -- "$@" --target "$t"; done
echo "== pulumi up(対象は Alias・provider・ロール・割り当ての 5 つだけ。差分を見て yes)"
pulumi up --stack "$STACK" --diff "$@"

# 7. 新しいサブスクリプションでリソースプロバイダーを登録する(CI のロールには register が無い)
SUB=$(pulumi stack output --stack "$STACK" relaySubscriptionId)
echo "== subscription: $SUB。リソースプロバイダーを登録する"
for ns in Microsoft.Compute Microsoft.Network; do az provider register --namespace "$ns" --subscription "$SUB" --wait; done

cat <<EOF

終わり。次にすること:
  1. az logout(持ち主のログインを .home/.azure に残さない)
  2. Pulumi.prod.yaml の変更(relaySubscription と ID)を PR にしてマージする。preview で差分が無いのを確かめる
  3. 鍵と relay: true は README.md「鍵と config を入れる」、docs/relay.md「3」
EOF
