targetScope = 'subscription'

param location string
param resourceGroupName string
param principalId string
param environmentName string = 'teams-support-demo'

resource group 'Microsoft.Resources/resourceGroups@2021-04-01' = {
  name: resourceGroupName
  location: location
}

module resources 'foundation-resources.bicep' = {
  name: 'teams-support-foundation'
  scope: group
  params: {
    location: location
    principalId: principalId
    environmentName: environmentName
  }
}

output SERVICE_BROKER_RESOURCE_NAME string = resources.outputs.webAppName
output FOUNDRY_ACCOUNT_NAME string = resources.outputs.foundryAccountName
output FOUNDRY_PROJECT_ENDPOINT string = resources.outputs.projectEndpoint
output AZURE_AI_PROJECT_ID string = resources.outputs.projectId
output MODEL_ENDPOINT string = resources.outputs.modelEndpoint
output BROKER_URL string = resources.outputs.publicUrl
output PUBLIC_URL string = resources.outputs.publicUrl
