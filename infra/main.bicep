targetScope = 'resourceGroup'

param location string = resourceGroup().location
param webAppName string
param foundryAccountName string
param apiClientId string = ''
param screenSpecialistUrl string = ''
param environmentName string = ''
param screenSpecialistPrincipalId string = ''
param apiResourceUri string = ''
@description('Managed identity principal of the AI Gateway that forwards specialist MCP calls to the broker.')
param aiGatewayPrincipalId string = ''
@description('Comma-separated Entra user object IDs allowed to call /internal from a developer CLI. Leave empty in production.')
param devServiceUserIds string = ''

var suffix = uniqueString(resourceGroup().id, 'teams-support')

resource webApp 'Microsoft.Web/sites@2023-12-01' existing = {
  name: webAppName
}

resource webAppRuntime 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: webApp
  name: 'web'
  properties: {
    linuxFxVersion: 'DOTNETCORE|10.0'
    appCommandLine: 'dotnet SupportWeb.dll'
    alwaysOn: true
    http20Enabled: true
    minTlsVersion: '1.2'
  }
}

// Easy Auth authenticates every route except the health probe: browser users by session cookie
// (XHR sending X-Requested-With gets 401 instead of a redirect), the orchestrator and AI Gateway by
// bearer token. The broker authorizes callers from X-MS-CLIENT-PRINCIPAL (users on /api, the
// allow-listed service principals on /internal).
resource webAppAuth 'Microsoft.Web/sites/config@2023-12-01' = if (!empty(apiClientId)) {
  parent: webApp
  name: 'authsettingsV2'
  properties: {
    platform: { enabled: true }
    globalValidation: {
      requireAuthentication: true
      unauthenticatedClientAction: 'RedirectToLoginPage'
      redirectToProvider: 'azureactivedirectory'
      excludedPaths: [ '/healthz' ]
    }
    identityProviders: {
      azureActiveDirectory: {
        enabled: true
        registration: {
          clientId: apiClientId
          openIdIssuer: '${environment().authentication.loginEndpoint}${tenant().tenantId}/v2.0'
        }
        validation: {
          allowedAudiences: filter([ apiClientId, 'api://${apiClientId}', apiResourceUri ], audience => !empty(audience))
        }
      }
    }
    login: {
      preserveUrlFragmentsForLogins: true
      tokenStore: { enabled: false }
    }
    httpSettings: { requireHttps: true }
  }
}

resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'tssupport${suffix}'
  location: location
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  tags: {
    SecurityControl: 'Ignore'
  }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    allowSharedKeyAccess: false
    // Reached only through pe-storage-table/pe-storage-blob from the VNet-integrated broker.
    publicNetworkAccess: 'Disabled'
    supportsHttpsTrafficOnly: true
  }
}

resource tableService 'Microsoft.Storage/storageAccounts/tableServices@2023-05-01' existing = {
  parent: storage
  name: 'default'
}

resource supportSessions 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = {
  parent: tableService
  name: 'SupportSessions'
  properties: {}
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'teams-support-broker'
  location: location
}

resource tableAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, identity.id, 'table-data')
  scope: storage
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3')
  }
}

// Screenshots, overviews and page text are relayed through the private support-screenshots container.
resource blobAccess 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storage.id, identity.id, 'blob-data')
  scope: storage
  properties: {
    principalId: identity.properties.principalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'ba92f5b4-2d11-453d-a403-e96b0029c9fe')
  }
}

var publicUrl = 'https://${webApp.properties.defaultHostName}'

output BROKER_CLIENT_ID string = identity.properties.clientId
output BROKER_IDENTITY_RESOURCE_ID string = identity.id
output BROKER_URL string = publicUrl
output PUBLIC_URL string = publicUrl
output STORAGE_ACCOUNT_URL string = 'https://${storage.name}.table.${environment().suffixes.storage}'
output SERVICE_BROKER_RESOURCE_NAME string = webApp.name

module monitoring 'monitoring.bicep' = {
  name: 'monitoring'
  params: {
    location: location
    publisherPrincipalIds: [ identity.properties.principalId, screenSpecialistPrincipalId ]
  }
}

module foundryAppInsights 'foundry-appinsights.bicep' = {
  name: 'foundry-appinsights'
  params: {
    foundryAccountName: foundryAccountName
    appInsightsName: monitoring.outputs.APPLICATIONINSIGHTS_NAME
  }
}

output APPLICATIONINSIGHTS_CONNECTION_STRING string = monitoring.outputs.APPLICATIONINSIGHTS_CONNECTION_STRING
output APPLICATIONINSIGHTS_RESOURCE_ID string = monitoring.outputs.APPLICATIONINSIGHTS_RESOURCE_ID

module orchestrator 'orchestrator.bicep' = if (!empty(apiClientId) && !empty(screenSpecialistUrl)) {
  name: 'orchestrator'
  params: {
    location: location
    foundryAccountName: foundryAccountName
    apiClientId: apiClientId
    brokerUrl: publicUrl
    publicUrl: publicUrl
    screenSpecialistUrl: screenSpecialistUrl
    environmentName: environmentName
    appInsightsName: monitoring.outputs.APPLICATIONINSIGHTS_NAME
  }
}

// The broker reads all configuration from these settings; this resource replaces the full set on each provision.
resource webAppSettings 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: webApp
  name: 'appsettings'
  properties: {
    TENANT_ID: tenant().tenantId
    API_CLIENT_ID: apiClientId
    API_RESOURCE_URI: apiResourceUri
    // The orchestrator is the broker's primary service caller; the AI Gateway forwards specialist MCP calls.
    AGENT_PRINCIPAL_ID: orchestrator.?outputs.ORCHESTRATOR_PRINCIPAL_ID ?? ''
    AGENT_CLIENT_ID: orchestrator.?outputs.ORCHESTRATOR_CLIENT_ID ?? ''
    ADDITIONAL_SERVICE_PRINCIPAL_IDS: aiGatewayPrincipalId
    DEV_SERVICE_USER_IDS: devServiceUserIds
    STORAGE_ACCOUNT_URL: 'https://${storage.name}.table.${environment().suffixes.storage}'
    Screenshots__ServiceUri: 'https://${storage.name}.blob.${environment().suffixes.storage}'
    PUBLIC_URL: publicUrl
    AZURE_CLIENT_ID: identity.properties.clientId
    APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.APPLICATIONINSIGHTS_CONNECTION_STRING
    ASPNETCORE_URLS: 'http://0.0.0.0:8080'
    SUPPORT_LOCAL: '0'
    SCM_DO_BUILD_DURING_DEPLOYMENT: 'false'
    ENABLE_ORYX_BUILD: 'false'
    WEBSITE_HTTPLOGGING_RETENTION_DAYS: '3'
  }
}

output ORCHESTRATOR_CLIENT_ID string = orchestrator.?outputs.ORCHESTRATOR_CLIENT_ID ?? ''
output ORCHESTRATOR_PRINCIPAL_ID string = orchestrator.?outputs.ORCHESTRATOR_PRINCIPAL_ID ?? ''
output ORCHESTRATOR_URL string = orchestrator.?outputs.ORCHESTRATOR_URL ?? ''
output SERVICE_SUPPORT_AGENT_RESOURCE_NAME string = orchestrator.?outputs.SERVICE_SUPPORT_AGENT_RESOURCE_NAME ?? ''
