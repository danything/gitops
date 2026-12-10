#!/bin/sh
# 中継 VM のサブスクリプションと CI の権限を作る最初の 1 回(../docs/relay.md「1」、README.md「中継 VM」)。
# **持ち主(info@doany.io。Doa の MCA の請求アカウントの所有者)が az のログインで流す。** Pulumi は使わない。
# 2026-12-10 にこの手順で作った(サブスクリプション da9443de-…)。作ったあとは azure.ts が RBAC を import して持つ。
#
# 作るもの(どれも名前を決めて PUT するので、もう一度流しても同じものになる):
#   - サブスクリプション doa(汎用。Alias の名前は doa-relay。作ったときの名前で、Alias は改名できない。Doa の billing profile と invoice section の下、workload は Production)。
#     作った人(持ち主)が Owner になる。**Alias を消してもサブスクリプションは消えない**(解約はポータルから)
#   - その中のロール「gitops pulumi relay」(azure.ts の RELAY_ROLE。VM まわりだけ)を apply 用のアプリに、Reader を preview 用のアプリに
#   - リソースプロバイダー(Microsoft.Compute・Microsoft.Network)の登録(CI のロールには register が無い)
# CI に「Azure subscription creator」(請求のロール)は付けない。サブスクリプションを作るのはここだけ
#
# 流し方(ホストには何も入れない。tools/ のコンテナの中で):
#   tools/t sh pulumi/bootstrap-azure.sh <apply 用のクライアント ID> <preview 用のクライアント ID>
#   クライアント ID はリポジトリの Variables の AZURE_CLIENT_ID(Environment pulumi-apply)と PREVIEW_AZURE_CLIENT_ID
# 終わったら、出てきた ID を Pulumi.prod.yaml(azureSubscriptionId・relayApplyPrincipalId・relayPreviewPrincipalId)に入れて PR。
# az のログインは .home/.azure に残るので、終わったら `tools/t az logout`
set -eu

APPLY_CLIENT_ID=${1:?usage: bootstrap-azure.sh <apply のクライアント ID> <preview のクライアント ID>}
PREVIEW_CLIENT_ID=${2:?usage: bootstrap-azure.sh <apply のクライアント ID> <preview のクライアント ID>}

# Doa の MCA の請求アカウント
BA=17a9c70f-396d-5e6c-623a-bab6e90a47cf:ceb4ed9b-8ed3-4169-803a-75df8c52fcee_2019-05-31
ARM=https://management.azure.com
API=$ARM/providers/Microsoft.Billing/billingAccounts/$BA
V=api-version=2024-04-01
ALIAS=doa-relay
NAME=doa
# azure.ts と同じ GUID(ロールと割り当ての名前)
RELAY_ROLE=fc9904f6-4950-48fc-813f-c23cafb3454c
APPLY_ASSIGNMENT=534cdcf1-6fdd-4cac-b19d-a1421d51221e
PREVIEW_ASSIGNMENT=e5998c2f-a0d5-4426-a581-fa511907ac55
READER=acdd72a7-3385-48ef-bd42-f606fba81ae7

# 1. サインイン。コードは持ち主がブラウザで入れる(wslc はホストのネットワークを使えないので、戻ってくる方式は使えない)。
#    確認の画面(「Microsoft Azure CLI にサインインしようとしていますか?」)は「続行」。いいえを押すと AADSTS700171 で終わる
if ! az account show --query user.name -o tsv 2>/dev/null; then
	echo "== az login(info@doany.io で)"
	az login --use-device-code --allow-no-subscriptions --output none
fi

# 2. billing profile と invoice section(表示名はどちらも「Doa」)
BP=$(az rest --method get --url "$API/billingProfiles?$V" --query "value[?properties.displayName=='Doa'].name | [0]" -o tsv)
[ -n "$BP" ] || { echo "billing profile「Doa」が見つからない" >&2; exit 1; }
IS=$(az rest --method get --url "$API/billingProfiles/$BP/invoiceSections?$V" --query "value[?properties.displayName=='Doa'].name | [0]" -o tsv)
[ -n "$IS" ] || { echo "invoice section「Doa」が見つからない" >&2; exit 1; }
echo "billing profile: $BP / invoice section: $IS"

# 3. CI のアプリ登録の service principal のオブジェクト ID(エンタープライズ アプリケーションのほう)
APPLY_SP=$(az ad sp show --id "$APPLY_CLIENT_ID" --query id -o tsv)
PREVIEW_SP=$(az ad sp show --id "$PREVIEW_CLIENT_ID" --query id -o tsv)

# 4. サブスクリプション(Alias)。できるまで待つ
echo "== サブスクリプション(Alias $ALIAS)"
az rest --method put --url "$ARM/providers/Microsoft.Subscription/aliases/$ALIAS?api-version=2021-10-01" \
	--body "{\"properties\":{\"displayName\":\"$NAME\",\"workload\":\"Production\",\"billingScope\":\"/providers/Microsoft.Billing/billingAccounts/$BA/billingProfiles/$BP/invoiceSections/$IS\"}}" \
	--output none
until [ "$(az rest --method get --url "$ARM/providers/Microsoft.Subscription/aliases/$ALIAS?api-version=2021-10-01" --query properties.provisioningState -o tsv)" = Succeeded ]; do sleep 15; done
SUB=$(az rest --method get --url "$ARM/providers/Microsoft.Subscription/aliases/$ALIAS?api-version=2021-10-01" --query properties.subscriptionId -o tsv)
S=/subscriptions/$SUB
# 作った直後は一覧に出るまで 1 分ほどかかる
until [ "$(az rest --method get --url "$ARM/subscriptions?api-version=2022-12-01" --query "length(value[?subscriptionId=='$SUB'])" -o tsv)" = 1 ]; do sleep 30; done
# 表示名(Alias を作った後に変えた分も揃える。2026-12-10 に doa-relay から doa へ)
az rest --method post --url "$ARM$S/providers/Microsoft.Subscription/rename?api-version=2021-10-01" --body "{\"subscriptionName\":\"$NAME\"}" --output none

# 5. CI の権限(azure.ts の relay-apply・relay-preview と同じ中身。違うと import が通らない)
echo "== CI の権限"
az rest --method put --url "$ARM$S/providers/Microsoft.Authorization/roleDefinitions/$RELAY_ROLE?api-version=2022-04-01" --output none --body "{\"properties\":{
\"roleName\":\"gitops pulumi relay\",\"description\":\"danything/gitops の Pulumi(pulumi/azure.ts)が中継 VM を作るのに要る権限だけ\",
\"type\":\"CustomRole\",\"assignableScopes\":[\"$S\"],\"permissions\":[{\"actions\":[
\"Microsoft.Authorization/*/read\",\"Microsoft.Resources/subscriptions/read\",\"Microsoft.Resources/subscriptions/resourceGroups/*\",
\"Microsoft.Network/virtualNetworks/*\",\"Microsoft.Network/networkSecurityGroups/*\",\"Microsoft.Network/publicIPAddresses/*\",
\"Microsoft.Network/networkInterfaces/*\",\"Microsoft.Compute/virtualMachines/*\",\"Microsoft.Compute/disks/*\"],\"notActions\":[]}]}}"
sleep 20 # ロールが割り当てに使えるようになるまで
az rest --method put --url "$ARM$S/providers/Microsoft.Authorization/roleAssignments/$APPLY_ASSIGNMENT?api-version=2022-04-01" --output none \
	--body "{\"properties\":{\"roleDefinitionId\":\"$S/providers/Microsoft.Authorization/roleDefinitions/$RELAY_ROLE\",\"principalId\":\"$APPLY_SP\",\"principalType\":\"ServicePrincipal\"}}"
az rest --method put --url "$ARM$S/providers/Microsoft.Authorization/roleAssignments/$PREVIEW_ASSIGNMENT?api-version=2022-04-01" --output none \
	--body "{\"properties\":{\"roleDefinitionId\":\"$S/providers/Microsoft.Authorization/roleDefinitions/$READER\",\"principalId\":\"$PREVIEW_SP\",\"principalType\":\"ServicePrincipal\"}}"

# 6. リソースプロバイダー
for ns in Microsoft.Compute Microsoft.Network; do az provider register --namespace "$ns" --subscription "$SUB" --wait; done

cat <<EOF

終わり。Pulumi.prod.yaml に入れるもの:
  relaySubscription: "true"
  azureSubscriptionId: $SUB
  relayApplyPrincipalId: $APPLY_SP
  relayPreviewPrincipalId: $PREVIEW_SP
次: tools/t az logout。鍵と relay: true は README.md「鍵と config を入れる」、docs/relay.md「3」
EOF
