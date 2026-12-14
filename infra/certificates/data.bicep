param location string
@minLength(13)
@maxLength(13)
param unique string
@minLength(2)
@maxLength(8)
param project string
param apiPrincipal string
param workerPrincipal string
param factoryPrincipal string
param bootstrapPrincipal string
param backupPrincipal string
param restorePrincipal string
@description('Functions host ID per app, the path prefix each may use in the shared host containers.')
param hostIds object
@description('Lowercase site name per app: where the host keeps its keys (azure-webjobs-secrets/<site>/).')
param siteNames object
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'st${project}${unique}'
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_ZRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    publicNetworkAccess: 'Disabled'
    networkAcls: { defaultAction: 'Deny', bypass: 'None' }
  }
}
resource service 'Microsoft.Storage/storageAccounts/tableServices@2023-05-01' = {
  parent: storage
  name: 'default'
}
resource registry 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = {
  parent: service
  name: 'DeviceRegistry'
}
resource state 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = {
  parent: service
  name: 'DeviceState'
}
var tableReader = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '76199698-9eea-4c19-bc75-cec21354c6b6')
var tableWriter = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3')
resource readRegistry 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principal in [apiPrincipal, workerPrincipal, backupPrincipal]: {
  name: guid(registry.id, principal, 'reader')
  scope: registry
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: tableReader }
}]
resource writeState 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principal in [apiPrincipal, workerPrincipal]: {
  name: guid(state.id, principal, 'writer')
  scope: state
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: tableWriter }
}]
resource manufacture 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, factoryPrincipal, 'writer')
  scope: registry
  properties: { principalId: factoryPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: tableWriter }
}
output storageId string = storage.id
output endpoint string = storage.properties.primaryEndpoints.table
resource containerRegistry 'Microsoft.ContainerRegistry/registries@2025-04-01' = {
  name: 'acr${project}${unique}'
  location: location
  sku: { name: 'Basic' }
  properties: { adminUserEnabled: false, anonymousPullEnabled: false, publicNetworkAccess: 'Enabled' }
}
resource pull 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principal in [apiPrincipal, workerPrincipal, factoryPrincipal, bootstrapPrincipal]: {
  name: guid(containerRegistry.id, principal, 'pull')
  scope: containerRegistry
  properties: {
    principalId: principal
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
  }
}]
output registry string = containerRegistry.properties.loginServer

output storageName string = storage.name

// Functions host storage and code packages (design 2.3, H3-b): a dedicated account, so
// the registry account stays single-purpose and backups live outside it.
resource hostStorage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: take('stfn${project}${unique}', 24)
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    publicNetworkAccess: 'Disabled'
    networkAcls: { defaultAction: 'Deny', bypass: 'None' }
  }
}
resource blobs 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: hostStorage
  name: 'default'
}
var hostContainerNames = ['azure-webjobs-hosts', 'azure-webjobs-secrets']
resource hostContainers 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = [for name in hostContainerNames: {
  parent: blobs
  name: name
}]
resource deployDeviceApi 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: 'deploy-device-api'
}
resource deployWorker 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: 'deploy-worker'
}
resource backups 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobs
  name: 'device-registry-backups'
}
// Section 9: no backup can be changed or deleted for a year; the lifecycle rule touches
// only the backups, never the blobs the Functions host needs.
resource backupRetention 'Microsoft.Storage/storageAccounts/blobServices/containers/immutabilityPolicies@2023-05-01' = {
  parent: backups
  name: 'default'
  properties: { immutabilityPeriodSinceCreationInDays: 365, allowProtectedAppendWrites: false }
}
resource backupExpiry 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: hostStorage
  name: 'default'
  properties: { policy: { rules: [{
    name: 'expire-registry-backups'
    enabled: true
    type: 'Lifecycle'
    definition: {
      filters: { blobTypes: ['blockBlob'], prefixMatch: ['device-registry-backups/'] }
      actions: { baseBlob: { delete: { daysAfterCreationGreaterThan: 366 } } }
    }
  }] } }
}
var blobOwner = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b')
var blobContributor = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
var blobReader = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '2a2b9908-6ea1-4ae2-8e65-a410df84e7d1')
// Shared host containers (design 1.4): an app reaches only blobs under its own host ID,
// so the device API can never read the worker's master or function keys.
var hostCondition = '''
(
 (
  !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read'} AND NOT SubOperationMatches{'Blob.List'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/write'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/add/action'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/delete'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/deleteBlobVersion/action'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/permanentDelete/action'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/tags/read'})
  AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/tags/write'})
 )
 OR
 (
  @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'HOSTID/'
  OR @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'locks/HOSTID/'
  OR @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'timers/HOSTID/'
  OR @Resource[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:path] StringStartsWith 'SITENAME/'
 )
)
AND
(
 (
  !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read'} AND SubOperationMatches{'Blob.List'})
 )
 OR
 (
  @Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'HOSTID/'
  OR @Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'locks/HOSTID/'
  OR @Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'timers/HOSTID/'
  OR @Request[Microsoft.Storage/storageAccounts/blobServices/containers/blobs:prefix] StringStartsWith 'SITENAME/'
 )
)
'''
// The backup identity only adds backups: it can neither read nor delete one, and the
// immutability policy blocks overwrites.
var backupCondition = '''
(
 !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/read'})
 AND !(ActionMatches{'Microsoft.Storage/storageAccounts/blobServices/containers/blobs/delete'})
)
'''
resource apiHost 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (name, i) in hostContainerNames: {
  name: guid(hostContainers[i].id, apiPrincipal, 'host')
  scope: hostContainers[i]
  properties: { principalId: apiPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobOwner, conditionVersion: '2.0', condition: replace(replace(hostCondition, 'HOSTID', hostIds.api), 'SITENAME', siteNames.api) }
}]
resource workerHost 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for (name, i) in hostContainerNames: {
  name: guid(hostContainers[i].id, workerPrincipal, 'host')
  scope: hostContainers[i]
  properties: { principalId: workerPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobOwner, conditionVersion: '2.0', condition: replace(replace(hostCondition, 'HOSTID', hostIds.worker), 'SITENAME', siteNames.worker) }
}]
// Each app reads only its own code package: the device API cannot replace the worker's.
resource apiPackage 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(deployDeviceApi.id, apiPrincipal, 'package')
  scope: deployDeviceApi
  properties: { principalId: apiPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobOwner }
}
resource workerPackage 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(deployWorker.id, workerPrincipal, 'package')
  scope: deployWorker
  properties: { principalId: workerPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobOwner }
}
resource backupWrite 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(backups.id, backupPrincipal, 'add-only')
  scope: backups
  properties: { principalId: backupPrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobContributor, conditionVersion: '2.0', condition: backupCondition }
}
// Restore runs on the operator's caller token only: read backups, add missing registry rows.
resource restoreRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(backups.id, restorePrincipal, 'reader')
  scope: backups
  properties: { principalId: restorePrincipal, principalType: 'ServicePrincipal', roleDefinitionId: blobReader }
}
resource restoreRegistry 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, restorePrincipal, 'writer')
  scope: registry
  properties: { principalId: restorePrincipal, principalType: 'ServicePrincipal', roleDefinitionId: tableWriter }
}
output hostStorageId string = hostStorage.id
output hostBlobEndpoint string = hostStorage.properties.primaryEndpoints.blob
