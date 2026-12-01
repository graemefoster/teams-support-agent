// MAF Magentic orchestrator: the Teams bot, hosted as a second web app on the
// broker's App Service plan. Only the Screen Specialist runs in Foundry.
targetScope = 'resourceGroup'

param location string = resourceGroup().location
param planName string = 'teams-support-plan'
param foundryAccountName string
param projectName string = 'teams-support'
param tenantId string = tenant().tenantId
param apiClientId string
param brokerUrl string
param publicUrl string
param screenSpecialistUrl string
param modelDeployment string = 'gpt-5.4'
param environmentName string = ''
param appInsightsName string

var suffix = uniqueString(resourceGroup().id, 'teams-support')

resource plan 'Microsoft.Web/serverfarms@2023-12-01' existing = {
  name: planName
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'teams-support-orchestrator'
  location: location
}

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

resource webApp 'Microsoft.Web/sites@2023-12-01' = {
  name: 'teams-support-orch-${suffix}'
  location: location
  tags: empty(environmentName) ? { 'azd-service-name': 'support-agent' } : {
    'azd-env-name': environmentName
    'azd-service-name': 'support-agent'
  }
  kind: 'app,linux'
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identity.id}': {}
    }
  }
  properties: {
    serverFarmId: plan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      appCommandLine: 'dotnet SupportAgent.dll'
      alwaysOn: true
      http20Enabled: true
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      healthCheckPath: '/readiness'
      appSettings: [
        // App Service code apps probe 8080; this overrides appsettings Urls (8088).
        { name: 'URLS', value: 'http://0.0.0.0:8080' }
        { name: 'SUPPORT_LOCAL', value: '0' }
        { name: 'TENANT_ID', value: tenantId }
        { name: 'API_CLIENT_ID', value: apiClientId }
        { name: 'BROKER_URL', value: brokerUrl }
        { name: 'PUBLIC_URL', value: publicUrl }
        { name: 'MODEL_ENDPOINT', value: 'https://${foundry.name}.openai.azure.com/openai/v1/' }
        { name: 'MODEL_DEPLOYMENT', value: modelDeployment }
        { name: 'SCREEN_SPECIALIST_URL', value: screenSpecialistUrl }
        { name: 'AZURE_CLIENT_ID', value: identity.properties.clientId }
        { name: 'Connections__ServiceConnection__Settings__AuthType', value: 'UserManagedIdentity' }
        { name: 'Connections__ServiceConnection__Settings__ClientId', value: identity.properties.clientId }
        { name: 'Connections__ServiceConnection__Settings__AuthorityEndpoint', value: '${environment().authentication.loginEndpoint}${tenantId}' }
        { name: 'APPLICATIONINSIGHTS_CONNECTION_STRING', value: appInsights.properties.ConnectionString }
        { name: 'SCM_DO_BUILD_DURING_DEPLOYMENT', value: 'false' }
        { name: 'ENABLE_ORYX_BUILD', value: 'false' }
      ]
    }
  }
}

var openAiUserRoleId = '5e0bd9bd-7b93-4f28-af87-19fc36ad61bd'
var azureAiUserRoleId = '53ca6127-db72-4b80-b1b0-d745d6d5456d'

resource modelAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(foundry.id, identity.id, openAiUserRoleId)
  scope: foundry
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', openAiUserRoleId)
  }
}

// Lets the orchestrator call the hosted Screen Specialist's Responses endpoint.
resource specialistAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(project.id, identity.id, azureAiUserRoleId)
  scope: project
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', azureAiUserRoleId)
  }
}

var monitoringMetricsPublisherRoleId = '3913510d-42f4-4e42-8a64-420c390055eb'

resource telemetryPublisher 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(appInsights.id, identity.id, monitoringMetricsPublisherRoleId)
  scope: appInsights
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringMetricsPublisherRoleId)
  }
}

resource bot 'Microsoft.BotService/botServices@2022-09-15' = {
  name: 'teams-support-orchestrator-${suffix}'
  location: 'global'
  kind: 'azurebot'
  sku: { name: 'F0' }
  properties: {
    displayName: 'Teams Support'
    endpoint: 'https://${webApp.properties.defaultHostName}/api/messages'
    msaAppType: 'UserAssignedMSI'
    msaAppId: identity.properties.clientId
    msaAppTenantId: tenantId
    msaAppMSIResourceId: identity.id
    disableLocalAuth: true
  }
}

resource teams 'Microsoft.BotService/botServices/channels@2022-09-15' = {
  parent: bot
  name: 'MsTeamsChannel'
  location: 'global'
  properties: {
    channelName: 'MsTeamsChannel'
    properties: {
      isEnabled: true
    }
  }
}

output ORCHESTRATOR_CLIENT_ID string = identity.properties.clientId
output ORCHESTRATOR_PRINCIPAL_ID string = identity.properties.principalId
output ORCHESTRATOR_URL string = 'https://${webApp.properties.defaultHostName}'
output ORCHESTRATOR_BOT_NAME string = bot.name
output SERVICE_SUPPORT_AGENT_RESOURCE_NAME string = webApp.name
