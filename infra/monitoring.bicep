// Application Insights for the broker, orchestrator and Screen Specialist.
// Local auth is disabled: each service ingests with its own Entra identity.
targetScope = 'resourceGroup'

param location string = resourceGroup().location
@description('Principal ids allowed to send telemetry (Monitoring Metrics Publisher on the component).')
param publisherPrincipalIds array
@description('Daily ingestion cap in GB for both the workspace and the component.')
param dailyCapGb string = '0.5'

var suffix = uniqueString(resourceGroup().id, 'teams-support')
var monitoringMetricsPublisherRoleId = '3913510d-42f4-4e42-8a64-420c390055eb'

resource workspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: 'log-teams-support-${suffix}'
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
    workspaceCapping: { dailyQuotaGb: json(dailyCapGb) }
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-teams-support-${suffix}'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: workspace.id
    DisableLocalAuth: true
    RetentionInDays: 30
  }
}

resource cap 'Microsoft.Insights/components/pricingPlans@2017-10-01' = {
  parent: appInsights
  name: 'current'
  properties: {
    planType: 'Basic'
    cap: json(dailyCapGb)
    stopSendNotificationWhenHitCap: false
  }
}

resource publishers 'Microsoft.Authorization/roleAssignments@2022-04-01' = [for principalId in publisherPrincipalIds: if (!empty(principalId)) {
  name: guid(appInsights.id, principalId, monitoringMetricsPublisherRoleId)
  scope: appInsights
  properties: {
    principalId: principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringMetricsPublisherRoleId)
  }
}]

output APPLICATIONINSIGHTS_CONNECTION_STRING string = appInsights.properties.ConnectionString
output APPLICATIONINSIGHTS_NAME string = appInsights.name
output APPLICATIONINSIGHTS_RESOURCE_ID string = appInsights.id
output LOG_ANALYTICS_WORKSPACE_ID string = workspace.id
