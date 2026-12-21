#!/usr/bin/env bash
# The Flex Consumption apps keep the isolation design 1.4 and 5 rely on, checked
# in the compiled template: host and code isolation per app, least privilege,
# private Entra-only host storage and add-only backups.
set -euo pipefail
root=$(cd "$(dirname "$0")/../.." && pwd)
template=${1:-}
fail() { echo "FAIL: $*" >&2; exit 1; }
if [[ -z "$template" ]]; then
  # Standalone (test-all): Infrastructure Required always passes its compiled build.
  command -v az >/dev/null || { echo 'SKIP: Functions template check needs Azure CLI (enforced by Infrastructure Required)'; exit 0; }
  mkdir -p "$root/build-host"
  work=$(mktemp -d "$root/build-host/functions-test.XXXXXX")
  trap 'rm -rf "$work"' EXIT
  template="$work/main.json"
  az bicep build --file "$root/infra/certificates/main.bicep" --outfile "$template" 2>/dev/null
fi
module() { jq -c --arg m "$1" '.resources[$m] // empty' "$template"; }
resources() { jq -c '.properties.template.resources | if type == "object" then [.[]] else . end' <<<"$1"; }
check() { jq -e "$2" <<<"$3" >/dev/null || fail "$1"; }
functions=$(module functions)
network=$(module network)
data=$(module data)
security=$(module security)
[[ -n "$functions" && -n "$network" && -n "$data" && -n "$security" ]] || fail 'functions, network, data or security module missing'
check 'Functions apps are deployed to the compute group' '.resourceGroup | test("variables\\(.concerns.\\)\\[4\\]")' "$functions"
check 'main passes the functions subnet, not the Container Apps subnet' '.properties.parameters.subnet.value == "[reference('"'"'network'"'"').outputs.functionsSubnet.value]"' "$functions"

# One literal app table drives every per-app difference.
apps=$(jq -c '.properties.template.variables.apps' <<<"$functions")
check 'exactly the device API and the worker' 'map(.name) == ["device-api", "worker"]' "$apps"
check 'host IDs distinct and fixed' 'map(.hostId) == ["tempo-device-api", "tempo-worker"]' "$apps"
check 'deployment containers distinct' 'map(.container) == ["deploy-device-api", "deploy-worker"]' "$apps"
check 'max instances 3 on device-api and 1 on worker' 'map(.maxInstances) == [3, 1]' "$apps"
check 'device-api HTTP concurrency 16' '.[0].httpConcurrency == 16' "$apps"
check 'device-api holds only api; worker holds worker and backup' 'map(.identities) == [["api"], ["worker", "backup"]]' "$apps"
check 'each app runs as, and reaches host storage with, its own identity' 'map(.runtime) == ["api", "worker"] and all(.[]; .runtime as $r | .identities | index($r) != null)' "$apps"
check 'no factory, bootstrap or restore identity on a site' '[.[].identities[]] | all(. != "factory" and . != "bootstrap" and . != "restore")' "$apps"
check 'cutover C4: the .NET timers run' '.properties.template.variables.disabledTimers == {"AzureWebJobs.DnsLane.Disabled": "false", "AzureWebJobs.DeviceLane.Disabled": "false", "AzureWebJobs.RegistryBackup.Disabled": "false"}' "$functions"
# The Python Container Apps service is gone (cutover C4 deleted it; C6b removed the delete step):
# Bicep no longer manages it, its image, its registry or its subnet.
[[ -z "$(module compute)" ]] || fail 'the Python compute module is still deployed'
jq -e '(.parameters | has("imageDigest") | not) and (.variables | has("deployCompute") | not)' "$template" >/dev/null || fail 'imageDigest or deployCompute still present'
check 'no container registry or AcrPull grant' '[.properties.template.resources | (if type == "object" then [.[]] else . end)[] | select(.type == "Microsoft.ContainerRegistry/registries" or (.properties.roleDefinitionId? // "" | test("7f951dda-4ed3-4680-a7ca-43fe172d538d")))] | length == 0' "$data"
check 'the device API gets no Key Vault or operator setting' '.properties.template.variables.deviceApiSettings == {}' "$functions"

per_app='"[length(variables('"'"'apps'"'"'))]"'
fn=$(resources "$functions")
check 'one Flex plan per app' "[.[] | select(.type == \"Microsoft.Web/serverfarms\")] | length == 1 and .[0].copy.count == $per_app and .[0].sku == {\"name\": \"FC1\", \"tier\": \"FlexConsumption\"} and .[0].properties.reserved == true" "$fn"
site=$(jq -c --argjson n "$per_app" '[.[] | select(.type == "Microsoft.Web/sites")] | select(length == 1 and .[0].copy.count == $n and .[0].kind == "functionapp,linux") | .[0]' <<<"$fn")
[[ -n "$site" ]] || fail 'not exactly one Linux Functions site per app'
check 'identities come only from the app table' '.identity == {"type": "UserAssigned", "userAssignedIdentities": "[toObject(variables('"'"'apps'"'"')[copyIndex()].identities, lambda('"'"'role'"'"', parameters('"'"'identities'"'"')[lambdaVariables('"'"'role'"'"')].id), lambda('"'"'role'"'"', createObject()))]"}' "$site"
check 'sites share the functions subnet' '.properties.virtualNetworkSubnetId == "[parameters('"'"'subnet'"'"')]"' "$site"
check 'HTTPS only, TLS 1.2, FTP disabled' '.properties.httpsOnly == true and .properties.siteConfig.minTlsVersion == "1.2" and .properties.siteConfig.ftpsState == "Disabled"' "$site"
config=$(jq -c '.properties.functionAppConfig' <<<"$site")
check 'isolated .NET 10, 512 MB, no always-ready' '.runtime == {"name": "dotnet-isolated", "version": "10.0"} and .scaleAndConcurrency.instanceMemoryMB == 512 and (.scaleAndConcurrency | has("alwaysReady") | not)' "$config"
check 'per-app instance limit and concurrency' '.scaleAndConcurrency.maximumInstanceCount == "[variables('"'"'apps'"'"')[copyIndex()].maxInstances]" and .scaleAndConcurrency.triggers.http.perInstanceConcurrency == "[variables('"'"'apps'"'"')[copyIndex()].httpConcurrency]"' "$config"
check 'own deployment container, read with the app identity' '.deployment.storage.value == "[format('"'"'{0}{1}'"'"', parameters('"'"'hostBlobEndpoint'"'"'), variables('"'"'apps'"'"')[copyIndex()].container)]" and .deployment.storage.authentication == {"type": "UserAssignedIdentity", "userAssignedIdentityResourceId": "[parameters('"'"'identities'"'"')[variables('"'"'apps'"'"')[copyIndex()].runtime].id]"}' "$config"
check 'basic publishing credentials disabled for FTP and SCM' '[.[] | select(.type == "Microsoft.Web/sites/basicPublishingCredentialsPolicies")] | length == 2 and all(.[]; .properties.allow == false) and (map(.name | test("'"'"'(ftp|scm)'"'"'\\)\\]$")) | all)' "$fn"
check 'FunctionAppLogs reach the workspace from each site' "[.[] | select(.type == \"Microsoft.Insights/diagnosticSettings\")] | length == 1 and .[0].copy.count == $per_app and .[0].properties.logs == [{\"category\": \"FunctionAppLogs\", \"enabled\": true}] and .[0].properties.workspaceId == \"[parameters('workspaceId')]\"" "$fn"
settings=$(jq -r '[.[] | select(.type == "Microsoft.Web/sites/config")] | select(length == 1) | .[0].properties' <<<"$fn")
for needle in "'AzureWebJobsStorage__credential', 'managedidentity'" \
  "'AzureWebJobsStorage__clientId', parameters('identities')[variables('apps')[copyIndex()].runtime].client" \
  "'AzureFunctionsWebHost__hostid', variables('apps')[copyIndex()].hostId" \
  "equals(variables('apps')[copyIndex()].name, 'worker'), union(variables('workerSettings'), variables('disabledTimers')" \
  "variables('deviceApiSettings')"; do
  grep -Fq "$needle" <<<"$settings" || fail "app settings lack: $needle"
done
# Design 2.5 / cutover C2: devices reach the device API on a stable custom name with the
# free managed certificate. Binding first, then the certificate, then the SNI binding.
jq -e '.variables.enrollHostName == "enroll.tempo.tinyrobotcompany.io"' "$template" >/dev/null || fail 'enroll host name is not enroll.tempo.tinyrobotcompany.io'
check 'main passes the enroll host name to the apps' '.properties.parameters.enrollHostName.value == "[variables('"'"'enrollHostName'"'"')]"' "$functions"
# Cutover C5b: devices enroll on the .NET device API's stable name; RELEASING.md builds firmware from this output.
jq -e '.outputs.enrollmentUrl.value == "[format('"'"'https://{0}/v1/device'"'"', variables('"'"'enrollHostName'"'"'))]" and .outputs.enrollHostName.value == "[variables('"'"'enrollHostName'"'"')]" and .outputs.enrollDomain.value == "[parameters('"'"'enrollDomain'"'"')]"' "$template" >/dev/null || fail 'enrollmentUrl is not the enroll name; enrollHostName and enrollDomain outputs missing'
grep -qx 'CONFIG_TEMPO_ENROLLMENT_URL="https://enroll.tempo.tinyrobotcompany.io/v1/device"' "$root/firmware/sdkconfig.production" || fail 'the production firmware does not enroll on enroll.tempo.tinyrobotcompany.io'
# One switch: issue (bind, issue, SNI), serve (only re-apply SNI with the existing certificate,
# so a redeployment never takes TLS off), off (touch nothing: rollback, or no certificate).
jq -e '.parameters.enrollDomain.type == "string" and .parameters.enrollDomain.allowedValues == ["off", "issue", "serve"] and .parameters.enrollDomain.defaultValue == "serve"' "$template" >/dev/null || fail 'enrollDomain is not off|issue|serve defaulting to serve (the certificate exists since 2026-12-17)'
check 'main passes enrollDomain to the apps' '.properties.parameters.enrollDomain.value == "[parameters('"'"'enrollDomain'"'"')]"' "$functions"
first='[equals(parameters('"'"'enrollDomain'"'"'), '"'"'issue'"'"')]'
binding=$(jq -c '[.[] | select(.type == "Microsoft.Web/sites/hostNameBindings")]' <<<"$fn")
check 'the enroll name is bound without TLS only before its certificate exists, after the site writes' 'length == 1 and .[0].condition == "'"$first"'" and (.[0] | has("copy") | not) and (.[0].name | test("apps.\\)\\[0\\]") and test("parameters\\(.enrollHostName.\\)")) and .[0].properties == {"siteName": .[0].properties.siteName, "hostNameType": "Verified", "sslState": "Disabled"} and (.[0].dependsOn | contains(["settings", "ftp", "scm"]))' "$binding"
# A Flex site scopes its certificates: Azure rejects Microsoft.Web/certificates for its host
# names ("site scoped certificate feature enabled", deployment 2026-12-17), so it is a site child.
cert=$(jq -c '[.[] | select(.type == "Microsoft.Web/sites/certificates")]' <<<"$fn")
check 'one free managed certificate for the enroll name, issued once, on the device API plan, after the binding' 'length == 1 and .[0].condition == "'"$first"'" and (.[0].name | test("apps.\\)\\[0\\]") and test("parameters\\(.enrollHostName.\\)")) and .[0].properties == {"serverFarmId": .[0].properties.serverFarmId, "canonicalName": "[parameters('"'"'enrollHostName'"'"')]"} and (.[0].properties.serverFarmId | test("serverfarms.*apps.\\)\\[0\\]")) and (.[0].dependsOn | map(test("hostNameBindings")) | any)' "$cert"
sni=$(jq -c '[.[] | select(.type == "Microsoft.Resources/deployments")]' <<<"$fn")
check 'the SNI binding reads the certificate thumbprint at deployment time, after its issue and the site writes, unless off' 'length == 1 and .[0].condition == "[not(equals(parameters('"'"'enrollDomain'"'"'), '"'"'off'"'"'))]" and (.[0].properties.parameters.thumbprint.value | test("^\\[reference\\(resourceId\\(.Microsoft.Web/sites/certificates., format\\(.*apps.\\)\\[0\\].*parameters\\(.enrollHostName.\\)\\), .2024-11-01.\\)\\.thumbprint\\]$")) and (.[0].dependsOn | map(test("Microsoft.Web/sites/certificates.*enrollHostName")) | any) and .[0].properties.parameters.hostName.value == "[parameters('"'"'enrollHostName'"'"')]" and (.[0].properties.parameters.siteName.value | test("apps.\\)\\[0\\]")) and (.[0].dependsOn | contains(["settings", "ftp", "scm"]))' "$sni"
check 'the SNI module binds exactly that name with SNI and the thumbprint' '.[0].properties.template.resources | (if type == "object" then [.[]] else . end) | length == 1 and .[0].type == "Microsoft.Web/sites/hostNameBindings" and .[0].properties == {"siteName": "[parameters('"'"'siteName'"'"')]", "hostNameType": "Verified", "sslState": "SniEnabled", "thumbprint": "[parameters('"'"'thumbprint'"'"')]"}' "$sni"
readers=$(jq -c '[.[] | select(.type == "Microsoft.Authorization/roleAssignments")]' <<<"$fn")
check 'operators only read the worker site, to confirm its host before sending a token' 'length == 1 and .[0].copy.count == "[length(createArray(parameters(\u0027factoryPrincipal\u0027), parameters(\u0027bootstrapPrincipal\u0027), parameters(\u0027restorePrincipal\u0027)))]" and (.[0].properties.roleDefinitionId | test("acdd72a7-3385-48ef-bd42-f606fba81ae7")) and (.[0].scope | test("variables\\(.apps.\\)\\[1\\]"))' "$readers"
if grep -Eq "'AzureWebJobsStorage'|FUNCTIONS_WORKER_RUNTIME|FUNCTIONS_EXTENSION_VERSION|AccountKey" <<<"$settings"; then
  fail 'connection string or deprecated Flex setting'
fi

# The shared, delegated subnet is not the Container Apps subnet, which is gone (C6b).
check 'the VNet has only the private and functions subnets' '[.. | objects | select(.type? == "Microsoft.Network/virtualNetworks")][0].properties.subnets | map(.name) == ["private", "functions"]' "$network"
subnet=$(jq -c '[.. | objects | select(.type? == "Microsoft.Network/virtualNetworks")][0].properties.subnets | map(select(.name == "functions"))' <<<"$network")
check 'functions subnet 10.62.3.0/26 delegated to Microsoft.App/environments, no endpoints' 'length == 1 and .[0].properties == {"addressPrefix": "10.62.3.0/26", "delegations": [{"name": "flex-consumption", "properties": {"serviceName": "Microsoft.App/environments"}}]}' "$subnet"

# Host storage: dedicated (H3-b), private, Entra-only.
dr=$(resources "$data")
check 'dedicated host storage Standard_LRS, private, Entra-only' '[.[] | select(.type == "Microsoft.Storage/storageAccounts" and (.name | test("stfn")))] | length == 1 and (.[0] | .sku.name == "Standard_LRS" and .properties.allowSharedKeyAccess == false and .properties.publicNetworkAccess == "Disabled" and .properties.allowBlobPublicAccess == false and .properties.networkAcls == {"defaultAction": "Deny", "bypass": "None"} and .properties.minimumTlsVersion == "TLS1_2")' "$dr"
containers=$(jq -c --argjson loop "$(jq -c '.properties.template.variables.hostContainerNames' <<<"$data")" \
  '[.[] | select(.type == "Microsoft.Storage/storageAccounts/blobServices/containers") | .name | if test("hostContainerNames") then $loop[] else capture("'"'"'(?<n>[a-z-]+)'"'"'\\)\\]$").n end] | sort' <<<"$dr")
check 'host, deployment and backup containers only' '. == ["azure-webjobs-hosts", "azure-webjobs-secrets", "deploy-device-api", "deploy-worker", "device-registry-backups"]' "$containers"
check 'backups immutable for exactly 365 days' '[.[] | select(.type == "Microsoft.Storage/storageAccounts/blobServices/containers/immutabilityPolicies")] | length == 1 and .[0].properties == {"immutabilityPeriodSinceCreationInDays": 365, "allowProtectedAppendWrites": false}' "$dr"
check 'lifecycle deletes only backups, at 366 days' '[.[] | select(.type == "Microsoft.Storage/storageAccounts/managementPolicies")] | length == 1 and (.[0].properties.policy.rules | length == 1 and .[0].definition.filters.prefixMatch == ["device-registry-backups/"] and .[0].definition.actions.baseBlob.delete.daysAfterCreationGreaterThan == 366)' "$dr"

# Role assignments: container scope, conditioned host paths, add-only backups.
grants=$(jq -c '[.[] | select(.type == "Microsoft.Authorization/roleAssignments")]' <<<"$dr")
role() {
  # A role ID is written inline or through a variable holding it.
  jq -c --arg r "$1" --argjson vars "$(jq -c '.properties.template.variables' <<<"$data")" \
    '[$vars | to_entries[] | select(.value | type == "string" and test($r)) | "variables('"'"'\(.key)'"'"')"] as $names
    | [.[] | select(.properties.roleDefinitionId as $id | ($id | test($r)) or any($names[]; . as $n | $id | contains($n)))]' <<<"$grants"
}
owners=$(role b7e6dc6d-f1e8-4753-8033-0f276bb0955b)
check 'Blob Data Owner: four grants, each on one named container' 'length == 4 and all(.[]; .scope | test("blobServices/containers"))' "$owners"
check 'host-container grants carry the own host ID path condition' '[.[] | select(.scope | test("hostContainerNames"))] | length == 2 and all(.[]; .properties.conditionVersion == "2.0" and .copy.count == "[length(variables('"'"'hostContainerNames'"'"'))]" and ((.properties.principalId == "[parameters('"'"'apiPrincipal'"'"')]" and .properties.condition == "[replace(replace(variables('"'"'hostCondition'"'"'), '"'"'HOSTID'"'"', parameters('"'"'hostIds'"'"').api), '"'"'SITENAME'"'"', parameters('"'"'siteNames'"'"').api)]") or (.properties.principalId == "[parameters('"'"'workerPrincipal'"'"')]" and .properties.condition == "[replace(replace(variables('"'"'hostCondition'"'"'), '"'"'HOSTID'"'"', parameters('"'"'hostIds'"'"').worker), '"'"'SITENAME'"'"', parameters('"'"'siteNames'"'"').worker)]")))' "$owners"
check 'each app holds only its own package container' '[.[] | select(.scope | test("deploy-"))] | length == 2 and all(.[]; (.properties.principalId == "[parameters('"'"'apiPrincipal'"'"')]" and (.scope | test("deploy-device-api"))) or (.properties.principalId == "[parameters('"'"'workerPrincipal'"'"')]" and (.scope | test("deploy-worker"))))' "$owners"
# The host keeps its keys under the lowercase site name (azure-functions-host
# DefaultSecretManagerProvider: GetAzureWebsiteUniqueSlotName ?? host ID); locks and
# timers use the host ID. Live on 2026-12-14 listKeys failed while only host-ID paths were allowed.
check 'main passes each app'"'"'s lowercase site name, as functions.bicep names the sites' '.properties.parameters.siteNames.value == "[variables('"'"'siteNames'"'"')]"' "$data"
jq -e '.variables.siteNames == {"api": "[toLower(format('"'"'{0}-device-api'"'"', variables('"'"'prefix'"'"')))]", "worker": "[toLower(format('"'"'{0}-worker'"'"', variables('"'"'prefix'"'"')))]"}' "$template" >/dev/null || fail 'site names are not the lowercase prefix-app names'
check 'sites are named prefix-app' '[.properties.template.resources[] | select(.type == "Microsoft.Web/sites") | .name] == ["[format('"'"'{0}-{1}'"'"', parameters('"'"'prefix'"'"'), variables('"'"'apps'"'"')[copyIndex()].name)]"]' "$functions"
check 'main passes the same prefix to the apps' '.properties.parameters.prefix.value == "[variables('"'"'prefix'"'"')]"' "$functions"
condition=$(jq -r '.properties.template.variables.hostCondition' <<<"$data")
for needle in "@Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'HOSTID/'" \
  "StringStartsWith 'locks/HOSTID/'" "StringStartsWith 'timers/HOSTID/'" "SubOperationMatches{'Blob.List'}" \
  "@Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'HOSTID/'" \
  "@Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'SITENAME/'" \
  "@Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'SITENAME/'"; do
  grep -Fq "$needle" <<<"$condition" || fail "host path condition lacks: $needle"
done
for action in write add/action delete deleteBlobVersion/action permanentDelete/action tags/read tags/write; do
  grep -Fq "!(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/$action'})" <<<"$condition" || fail "host path condition does not cover $action"
done
check 'backup adds blobs only' 'length == 1 and .[0].properties.principalId == "[parameters('"'"'backupPrincipal'"'"')]" and (.[0].scope | test("device-registry-backups")) and .[0].properties.conditionVersion == "2.0" and .[0].properties.condition == "[variables('"'"'backupCondition'"'"')]"' "$(role ba92f5b4-2d11-453d-a403-e96b0029c9fe)"
backup=$(jq -r '.properties.template.variables.backupCondition' <<<"$data")
for action in read delete; do
  grep -Fq "!(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/$action'})" <<<"$backup" || fail "backup condition does not deny $action"
done
# Azure rejects a condition naming an action its role lacks (InvalidRoleAssignmentCondition,
# deployment 2026-12-14). Storage Blob Data Contributor data actions, read with az role definition list:
contributor=" delete read write move/action add/action "
while read -r action; do
  [[ "$contributor" == *" $action "* ]] || fail "backup condition names $action, which Storage Blob Data Contributor does not grant"
done < <(grep -o "containers/blobs/[A-Za-z/]*'" <<<"$backup" | sed "s|containers/blobs/||; s|'\$||")
check 'restore alone reads backups' 'length == 1 and .[0].properties.principalId == "[parameters('"'"'restorePrincipal'"'"')]" and (.[0].scope | test("device-registry-backups"))' "$(role 2a2b9908-6ea1-4ae2-8e65-a410df84e7d1)"
check 'only factory and restore write DeviceRegistry' '[.[] | select(.scope | test("DeviceRegistry")) | .properties.principalId] | sort == ["[parameters('"'"'factoryPrincipal'"'"')]", "[parameters('"'"'restorePrincipal'"'"')]"]' "$(role 0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3)"

# Key Vault: the worker reads, the bootstrap writes; the device API has no role.
sr=$(resources "$security")
check 'Key Vault roles only for worker (roles[1]) and bootstrap (roles[3])' '[.[] | select(.type == "Microsoft.Authorization/roleAssignments") | .properties.principalId | capture("variables\\(.roles.\\)\\[(?<i>[0-9])\\]").i] | sort == ["1", "3"]' "$sr"
check 'identity order is append-only' '.properties.template.variables.roles == ["api", "worker", "factory", "bootstrap", "backup", "restore"]' "$security"
check 'operators federate only from their own GitHub environments' '.properties.template.variables.operators == [{"role": "factory", "environment": "tempo-factory"}, {"role": "bootstrap", "environment": "tempo-ca-bootstrap"}, {"role": "restore", "environment": "tempo-restore"}]' "$security"
check 'one federated credential per operator, bound to the repository IDs' '[.[] | select(.type == "Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials")] | length == 1 and (.[0].properties.subject | test("repo:tinyrobotcompany@326183923/Tempo@1458582269:environment:"))' "$sr"
echo 'PASS: Flex apps isolated per host ID and container, least-privilege roles, private host storage, add-only backups'
