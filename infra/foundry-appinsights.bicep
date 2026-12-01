// Connects Application Insights to the Foundry project for agent tracing with Entra-only ingestion.
// See https://learn.microsoft.com/azure/foundry/observability/how-to/trace-ingestion-entra-authentication
// Foundry allows one AppInsights connection; the agent identity's publisher role is granted in monitoring.bicep.
param foundryAccountName string
param projectName string = 'teams-support'
param appInsightsName string

var monitoringMetricsPublisherRoleId = '3913510d-42f4-4e42-8a64-420c390055eb'

resource foundry 'Microsoft.CognitiveServices/accounts@2025-06-01' existing = {
  name: foundryAccountName
}

resource project 'Microsoft.CognitiveServices/accounts/projects@2025-06-01' existing = {
  parent: foundry
  name: projectName
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' existing = {
  name: appInsightsName
}

// Foundry Agent Service emits server-side traces as the project managed identity.
resource projectPublisher 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appInsights.id, project.id, monitoringMetricsPublisherRoleId)
  scope: appInsights
  properties: {
    principalId: project.identity.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringMetricsPublisherRoleId)
  }
}

resource connection 'Microsoft.CognitiveServices/accounts/projects/connections@2025-06-01' = {
  parent: project
  name: appInsightsName
  properties: {
    category: 'AppInsights'
    target: appInsights.id
    #disable-next-line BCP036 // Documented auth type for AppInsights connections; not yet in the type definitions.
    authType: 'ProjectManagedIdentity'
    isSharedToAll: false
    metadata: {
      ApiType: 'Azure'
      ResourceId: appInsights.id
      ApplicationInsightsConnectionString: appInsights.properties.ConnectionString
    }
  }
  dependsOn: [ projectPublisher ]
}
