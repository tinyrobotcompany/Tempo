// The .NET certificate backend on Flex Consumption (design 2.2): one plan and app each
// for the public device API and the worker, sharing one subnet and one host account.
param location string
param prefix string
@description('Delegated subnet shared by both apps.')
param subnet string
@description('Log Analytics workspace resource ID for FunctionAppLogs.')
param workspaceId string
@description('Blob endpoint of the dedicated host storage account, with its trailing slash.')
param hostBlobEndpoint string
@description('User-assigned identities by role: { api, worker, backup } each with id and client.')
param identities object
param tableEndpoint string
param vaultUrl string
param dnsDomain string
param deviceSuffix string
param acmeEnvironment string
param factoryPrincipal string
param bootstrapPrincipal string
param restorePrincipal string
@description('Custom name devices enroll on (design 2.5). Its CNAME and asuid TXT must exist before deployment.')
param enrollHostName string
@description('issue: bind the enroll name and issue its certificate; serve: only re-apply SNI; off: leave it alone.')
@allowed(['off', 'issue', 'serve'])
param enrollDomain string

// Every per-app difference, literal so the template guard can read it. `runtime` is
// the identity the app runs as and reaches its host storage and package with.
var apps = [
  { name: 'device-api', hostId: 'tempo-device-api', container: 'deploy-device-api', maxInstances: 3, httpConcurrency: 16, identities: ['api'], runtime: 'api' }
  { name: 'worker', hostId: 'tempo-worker', container: 'deploy-worker', maxInstances: 1, httpConcurrency: 4, identities: ['worker', 'backup'], runtime: 'worker' }
]
// Cutover C4a: the worker's timers run (rollback: set them back to 'true').
var disabledTimers = {
  'AzureWebJobs.DnsLane.Disabled': 'false'
  'AzureWebJobs.DeviceLane.Disabled': 'false'
  'AzureWebJobs.RegistryBackup.Disabled': 'false'
}
var deviceApiSettings = {}
var workerSettings = {
  KEY_VAULT_URL: vaultUrl
  DNS_DOMAIN: dnsDomain
  ACME_ENVIRONMENT: acmeEnvironment
  OPERATOR_TENANT_ID: tenant().tenantId
  OPERATOR_REPOSITORY_ID: '1458582269'
  OPERATOR_REPOSITORY_OWNER_ID: '326183923'
  FACTORY_PRINCIPAL_ID: factoryPrincipal
  BOOTSTRAP_PRINCIPAL_ID: bootstrapPrincipal
  RESTORE_PRINCIPAL_ID: restorePrincipal
  BACKUP_CLIENT_ID: identities.backup.client
  BACKUP_BLOB_ENDPOINT: hostBlobEndpoint
}

resource plans 'Microsoft.Web/serverfarms@2024-04-01' = [for app in apps: {
  name: '${prefix}-${app.name}-plan'
  location: location
  kind: 'functionapp'
  sku: { name: 'FC1', tier: 'FlexConsumption' }
  properties: { reserved: true }
}]
resource sites 'Microsoft.Web/sites@2024-04-01' = [for (app, i) in apps: {
  name: '${prefix}-${app.name}'
  location: location
  kind: 'functionapp,linux'
  identity: { type: 'UserAssigned', userAssignedIdentities: toObject(app.identities, role => identities[role].id, role => {}) }
  properties: {
    serverFarmId: plans[i].id
    httpsOnly: true
    virtualNetworkSubnetId: subnet
    siteConfig: { minTlsVersion: '1.2', ftpsState: 'Disabled', http20Enabled: true }
    functionAppConfig: {
      deployment: { storage: {
        type: 'blobContainer'
        value: '${hostBlobEndpoint}${app.container}'
        authentication: { type: 'UserAssignedIdentity', userAssignedIdentityResourceId: identities[app.runtime].id }
      } }
      scaleAndConcurrency: {
        maximumInstanceCount: app.maxInstances
        instanceMemoryMB: 512
        triggers: { http: { perInstanceConcurrency: app.httpConcurrency } }
      }
      runtime: { name: 'dotnet-isolated', version: '10.0' }
    }
  }
}]
resource settings 'Microsoft.Web/sites/config@2024-04-01' = [for (app, i) in apps: {
  parent: sites[i]
  name: 'appsettings'
  properties: union({
    AzureWebJobsStorage__blobServiceUri: hostBlobEndpoint
    AzureWebJobsStorage__credential: 'managedidentity'
    AzureWebJobsStorage__clientId: identities[app.runtime].client
    AzureFunctionsWebHost__hostid: app.hostId
    AZURE_CLIENT_ID: identities[app.runtime].client
    TABLE_ENDPOINT: replace(tableEndpoint, '.net/', '.net')
    DEVICE_SUFFIX: deviceSuffix
  }, app.name == 'worker' ? union(workerSettings, disabledTimers, { OPERATOR_HOST: sites[i].properties.defaultHostName }) : deviceApiSettings)
}]
resource ftp 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = [for (app, i) in apps: {
  parent: sites[i]
  name: 'ftp'
  properties: { allow: false }
}]
resource scm 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = [for (app, i) in apps: {
  parent: sites[i]
  name: 'scm'
  properties: { allow: false }
}]
resource logs 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = [for (app, i) in apps: {
  name: 'function-app-logs'
  scope: sites[i]
  properties: { workspaceId: workspaceId, logs: [{ category: 'FunctionAppLogs', enabled: true }] }
}]
// The operator workflows confirm the worker host belongs to this deployment before they send
// it a data-plane token, so a lost or reassigned host name can never receive one.
resource operatorRead 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principal in [factoryPrincipal, bootstrapPrincipal, restorePrincipal]: {
  name: guid(sites[1].id, principal, 'reader')
  scope: sites[1]
  properties: { principalId: principal, principalType: 'ServicePrincipal', roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'acdd72a7-3385-48ef-bd42-f606fba81ae7') }
}]
// Design 2.5: bind the enroll name, issue the free managed certificate for it, then serve it
// over SNI. The binding without TLS and the issue run only in mode issue: in mode serve a
// deployment only re-applies SNI with the certificate's current (auto-renewed) thumbprint,
// so a failed or cancelled run never leaves devices on the default certificate. The site
// writes go first: App Service rejects overlapping writes to one site (409).
// Mode off (rollback) touches nothing, so the binding can be removed by hand.
resource enrollBinding 'Microsoft.Web/sites/hostNameBindings@2024-04-01' = if (enrollDomain == 'issue') {
  parent: sites[0]
  name: enrollHostName
  properties: { siteName: sites[0].name, hostNameType: 'Verified', sslState: 'Disabled' }
  dependsOn: [settings, ftp, scm]
}
// Flex scopes certificates to the site: Microsoft.Web/certificates is refused for its host names.
resource enrollCertificate 'Microsoft.Web/sites/certificates@2024-11-01' = if (enrollDomain == 'issue') {
  parent: sites[0]
  name: enrollHostName
  location: location
  properties: { serverFarmId: plans[0].id, canonicalName: enrollHostName }
  dependsOn: [enrollBinding]
}
resource issuedCertificate 'Microsoft.Web/sites/certificates@2024-11-01' existing = {
  parent: sites[0]
  name: enrollHostName
}
module enrollSni 'enroll-binding.bicep' = if (enrollDomain != 'off') {
  name: '${prefix}-enroll-sni'
  params: { siteName: sites[0].name, hostName: enrollHostName, thumbprint: issuedCertificate.properties.thumbprint }
  dependsOn: [enrollCertificate, settings, ftp, scm]
}
output deviceApiName string = sites[0].name
output workerAppName string = sites[1].name
output deviceApiHostName string = sites[0].properties.defaultHostName
output customDomainVerificationId string = sites[0].properties.customDomainVerificationId
