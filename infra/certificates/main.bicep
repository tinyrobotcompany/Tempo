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
@description('Reviewed image digest from the image-build workflow; empty deploys the foundation only.')
param imageDigest string = '30bdf6688868aad851b0387ba015eb1ea89de00fd9d04e647a9c764fca10d628'
var deployCompute = !empty(imageDigest)
@description('Run ID of the promoted backend package build (design 6.3); empty deploys no package.')
param backendBuildRunId string = '50051580480'
@description('SHA-256 of the SHA256SUMS of the promoted package, which pins both app zips.')
param backendPackageSha256 string = '57b1260578a30e5e81914e1b9bf0999e461f8dd2f442edb7d0e4ad3c60433f97'
@allowed(['staging', 'production'])
param acmeEnvironment string = 'staging'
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
@description('Enroll name (design 2.5): issue until its certificate exists, then serve, so a deployment never re-binds it without TLS; off to roll back.')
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
    bootstrapPrincipal: security.outputs.bootstrapPrincipal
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
module compute 'compute.bicep' = if (deployCompute) {
  name: '${prefix}-compute'
  scope: groups[4]
  params: {
    location: location
    prefix: prefix
    image: '${data.outputs.registry}/tempo-certificates@sha256:${imageDigest}'
    registry: data.outputs.registry
    subnet: network.outputs.computeSubnet
    logWorkspaceId: ops.outputs.workspaceId
    logWorkspaceKey: ops.outputs.sharedKey
    apiIdentity: security.outputs.apiIdentity
    apiClient: security.outputs.apiClient
    workerIdentity: security.outputs.workerIdentity
    workerClient: security.outputs.workerClient
    factoryIdentity: security.outputs.factoryIdentity
    factoryClient: security.outputs.factoryClient
    bootstrapIdentity: security.outputs.bootstrapIdentity
    bootstrapClient: security.outputs.bootstrapClient
    tableEndpoint: data.outputs.endpoint
    vaultUrl: security.outputs.vaultUrl
    dnsDomain: dnsDomain
    deviceSuffix: deviceSuffix
    environment: acmeEnvironment
    bootstrapContactEmail: ''
    bootstrapTermsUrl: ''
    bootstrapDnsCredentials: ''
  }
  // Cutover C4: the Python worker scales to zero only after the .NET timers are deployed.
  dependsOn: [endpoints, functions]
}
output enrollmentUrl string = deployCompute ? 'https://${compute!.outputs.hostname}/v1/device' : ''
output enrollHostName string = enrollHostName
output enrollDomain string = enrollDomain
output keyVaultName string = security.outputs.vaultName
output factoryJob string = deployCompute ? compute!.outputs.factoryJob : ''
output computeResourceGroup string = groups[4].name
output containerRegistry string = data.outputs.registry

output resourceGroups array = [for concern in concerns: 'rg-${project}-${location}-${concern}']
output storageAccountName string = data.outputs.storageName
output apiName string = deployCompute ? '${prefix}-api' : ''
output workerName string = deployCompute ? '${prefix}-worker' : ''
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
