param location string
param prefix string
@secure()
@minLength(6)
@description('Alert recipient from the ALERT_EMAIL repository secret; never a literal in this repository.')
param alertEmail string
resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${prefix}-logs'
  location: location
  properties: { sku: { name: 'PerGB2018' }, retentionInDays: 30, workspaceCapping: { dailyQuotaGb: 1 } }
}
output workspaceId string = workspace.properties.customerId
output workspaceResourceId string = workspace.id
@secure()
output sharedKey string = workspace.listKeys().primarySharedKey

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: '${prefix}-alerts'
  location: 'global'
  properties: {
    groupShortName: 'tempoalerts'
    enabled: true
    emailReceivers: [{ name: 'operator', emailAddress: alertEmail, useCommonAlertSchema: true }]
  }
}
// Alerts match service log events by NAME, whatever emits them: Container Apps
// console output (ContainerAppConsoleLogs_CL), workspace-based Application
// Insights traces (AppTraces), or Function App logs (FunctionAppLogs) sent to
// this workspace by a diagnostic setting (the .NET Functions backend). Contract:
// the log message contains the exact snake_case event name (see
// docs/DEVICE_CERTIFICATE_SERVICE.md). The rules are scoped to the Log Analytics
// WORKSPACE, where traces live in `AppTraces`; `traces` exists only in a classic
// Application Insights resource query. isfuzzy tolerates missing tables, and the
// empty datatable leg keeps the query valid in a fresh workspace with none of them.
// https://learn.microsoft.com/azure/azure-monitor/reference/tables/apptraces
// https://learn.microsoft.com/azure/azure-monitor/reference/tables/functionapplogs
var logs = 'union isfuzzy=true (datatable(TimeGenerated:datetime, Message:string)[]), (ContainerAppConsoleLogs_CL | project TimeGenerated, Message = Log_s), (AppTraces | project TimeGenerated, Message), (FunctionAppLogs | project TimeGenerated, Message)'
// Five rules, grouped by what the owner must do. Each event has its own minimum
// count within the rule's window; the rule fires when ANY event reaches its
// minimum. Every rule is stateful: one email when it fires, one when it resolves.
var alerts = [
  { name: 'worker-failing', severity: 1, window: 'PT30M', every: 'PT15M'
    events: [{ name: 'worker_cycle_failed', minimum: 1 }]
    text: 'Background worker is failing (store, Key Vault or DNS credentials unavailable). Events: worker_cycle_failed (1 or more in 30 minutes).' }
  { name: 'certificates-at-risk', severity: 1, window: 'PT2H', every: 'PT15M'
    events: [{ name: 'certificate_expiring_soon', minimum: 1 }, { name: 'certificate_expiry_check_failed', minimum: 1 }, { name: 'ca_rate_limited', minimum: 1 }]
    text: 'Device certificates are at risk: renewal stuck, expiry unknown or the CA is rate limiting. Events: certificate_expiring_soon, certificate_expiry_check_failed, ca_rate_limited (any, 1 or more in 2 hours).' }
  { name: 'device-requests-failing', severity: 2, window: 'PT1H', every: 'PT15M'
    events: [{ name: 'device_job_invalid', minimum: 1 }, { name: 'device_job_failed', minimum: 3 }]
    text: 'Device certificate/DNS requests are failing. Events: device_job_invalid (1 or more) or device_job_failed (3 or more), in 1 hour.' }
  { name: 'housekeeping', severity: 2, window: 'PT30M', every: 'PT15M'
    events: [{ name: 'nonce_cleanup_failed', minimum: 1 }, { name: 'nonce_cleanup_budget_reached', minimum: 1 }]
    text: 'Replay-nonce housekeeping is failing or backlogged; API admission may be denied. Events: nonce_cleanup_failed, nonce_cleanup_budget_reached (any, 1 or more in 30 minutes).' }
  // The backup runs once a day: a one-day window keeps a failing backup firing until one succeeds.
  { name: 'registry-backup', severity: 2, window: 'P1D', every: 'PT1H'
    events: [{ name: 'registry_backup_failed', minimum: 1 }]
    text: 'The daily device registry backup failed (missing settings included). Events: registry_backup_failed (1 or more in 1 day).' }
]
resource rules 'Microsoft.Insights/scheduledQueryRules@2023-12-01' = [for alert in alerts: {
  name: '${prefix}-${alert.name}'
  location: location
  properties: {
    displayName: '${prefix} ${alert.name}'
    description: alert.text
    severity: alert.severity
    enabled: true
    scopes: [workspace.id]
    evaluationFrequency: alert.every
    windowSize: alert.window
    autoMitigate: true
    criteria: { allOf: [{
      // One row only when some event reached its own minimum; Count of rows >= 1 fires.
      query: '${logs} | where ${join(map(alert.events, e => 'Message contains_cs \'${e.name}\''), ' or ')} | summarize ${join(map(alert.events, e => '${e.name} = countif(Message contains_cs \'${e.name}\')'), ', ')} | where ${join(map(alert.events, e => '${e.name} >= ${e.minimum}'), ' or ')}'
      timeAggregation: 'Count'
      operator: 'GreaterThanOrEqual'
      threshold: 1
      failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
    }] }
    actions: { actionGroups: [actionGroup.id] }
  }
}]
