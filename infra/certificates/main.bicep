targetScope = 'subscription'

// CI previews this template using what-if --no-pretty-print for machine-readable JSON.

// One Azure environment. ACME test/live selection does not create another stack.
@minLength(2)
@maxLength(8)
@description('Lowercase alphanumeric project name, used to derive resource names.')
param project string = 'tempo'
@allowed(['westeurope'])
param location string = 'westeurope'
@description('Stable name generation. Change only for an intentional fresh rebuild, never on each deployment.')
param generation string = '1'
@description('Run ID of the promoted backend package build (design 6.3); empty deploys no package.')
param backendBuildRunId string = '50782542523'
@description('SHA-256 of the SHA256SUMS of the promoted package, which pins both app zips.')
param backendPackageSha256 string = 'fc6bb1366d5972cf85303d8340f9acb5ad3836ed783df6cb78df68417766cf9a'
@allowed(['staging', 'production'])
param acmeEnvironment string = 'production'
param dnsDomain string = 'tinyrobotcompany.io'
param deviceSuffix string = 'tempo.tinyrobotcompany.io'
@secure()
@minLength(6)
@description('Alert email recipient. The deployment workflow supplies it from the ALERT_EMAIL repository secret.')
param alertEmail string
var prefix = '${project}-${location}'
var unique = uniqueString(subscription().id, project, location, generation)
var concerns = ['network', 'data', 'security', 'ops', 'compute']
// Functions host IDs, the path prefixes each app may use in the shared host containers.
var hostIds = { api: 'tempo-device-api', worker: 'tempo-worker' }
// The Functions host keeps its keys under the lowercase site name (functions.bicep names the sites).
var siteNames = { api: toLower('${prefix}-device-api'), worker: toLower('${prefix}-worker') }
// Design 2.5: the stable enrollment name, a CNAME to the device API (Simon keeps it in Spaceship).
var enrollHostName = 'enroll.tempo.tinyrobotcompany.io'
@description('Enroll name (design 2.5): issue until its certificate exists, then serve, so a deployment never re-binds it without TLS; off touches nothing. Since cutover C4 devices enroll only on this name: off is no rollback.')
@allowed(['off', 'issue', 'serve'])
param enrollDomain string = 'serve'
// Groups and GitHub federation are established once by bootstrap.bicep.
resource groups 'Microsoft.Resources/resourceGroups@2024-03-01' existing = [for concern in concerns: {
  name: 'rg-${project}-${location}-${concern}'
}]
module network 'network.bicep' = {
  name: '${prefix}-network'
  scope: groups[0]
  params: { location: location, prefix: prefix }
}
module security 'security.bicep' = {
  name: '${prefix}-security'
  scope: groups[2]
  params: { location: location, unique: unique, prefix: prefix, project: project }
}
module data 'data.bicep' = {
  name: '${prefix}-data'
  scope: groups[1]
  params: {
    location: location
    unique: unique
    project: project
    apiPrincipal: security.outputs.apiPrincipal
    workerPrincipal: security.outputs.workerPrincipal
    factoryPrincipal: security.outputs.factoryPrincipal
    backupPrincipal: security.outputs.backupPrincipal
    restorePrincipal: security.outputs.restorePrincipal
    hostIds: hostIds
    siteNames: siteNames
  }
}
module endpoints 'endpoints.bicep' = {
  name: '${prefix}-private-endpoints'
  scope: groups[2]
  params: {
    location: location
    prefix: prefix
    subnet: network.outputs.privateSubnet
    tableZone: network.outputs.tableZone
    vaultZone: network.outputs.vaultZone
    storageId: data.outputs.storageId
    vaultId: security.outputs.vaultId
    hostStorageId: data.outputs.hostStorageId
    blobZone: network.outputs.blobZone
  }
}
module ops 'ops.bicep' = {
  name: '${prefix}-ops'
  scope: groups[3]
  params: { location: location, prefix: prefix, alertEmail: alertEmail }
}
output enrollmentUrl string = 'https://${enrollHostName}/v1/device'
output enrollHostName string = enrollHostName
output enrollDomain string = enrollDomain
output keyVaultName string = security.outputs.vaultName
output computeResourceGroup string = groups[4].name

output resourceGroups array = [for concern in concerns: 'rg-${project}-${location}-${concern}']
output storageAccountName string = data.outputs.storageName
module functions 'functions.bicep' = {
  name: '${prefix}-functions'
  scope: groups[4]
  params: {
    location: location
    prefix: prefix
    subnet: network.outputs.functionsSubnet
    workspaceId: ops.outputs.workspaceResourceId
    hostBlobEndpoint: data.outputs.hostBlobEndpoint
    identities: {
      api: { id: security.outputs.apiIdentity, client: security.outputs.apiClient }
      worker: { id: security.outputs.workerIdentity, client: security.outputs.workerClient }
      backup: { id: security.outputs.backupIdentity, client: security.outputs.backupClient }
    }
    tableEndpoint: data.outputs.endpoint
    vaultUrl: security.outputs.vaultUrl
    dnsDomain: dnsDomain
    deviceSuffix: deviceSuffix
    acmeEnvironment: acmeEnvironment
    factoryPrincipal: security.outputs.factoryPrincipal
    bootstrapPrincipal: security.outputs.bootstrapPrincipal
    restorePrincipal: security.outputs.restorePrincipal
    enrollHostName: enrollHostName
    enrollDomain: enrollDomain
  }
  // Host storage and the vault are reached only through their private endpoints.
  dependsOn: [endpoints]
}
// Read by scripts/infrastructure/deploy-backend.sh after this deployment.
output backendBuildRunId string = backendBuildRunId
output backendPackageSha256 string = backendPackageSha256
output functionsResourceGroup string = groups[4].name
output deviceApiName string = functions.outputs.deviceApiName
output workerAppName string = functions.outputs.workerAppName
output deviceApiHostName string = functions.outputs.deviceApiHostName
output customDomainVerificationId string = functions.outputs.customDomainVerificationId
