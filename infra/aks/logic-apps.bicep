// Logic Apps for the human-facing flows (PLAN.md section 18): Error Notification and Escalation.
// Deployed from main.bicep when its logicApps parameter is set. Workflows live in ../logicapps/*.workflow.json.
//
// Service Bus is read with the Logic Apps' own managed identity (no keys). Teams is reached through a Teams "Workflows" webhook URL
// (a secret); email goes through the Office 365 connector, which needs ONE manual step after deployment: authorize the
// connection in the portal (API Connections > office365-... > Edit API connection > Authorize), see infra/README.md.

targetScope = 'resourceGroup'

param location string
param namePrefix string
param environment string
param serviceBusName string

@description('Teams Workflows webhook URL for the operations channel. Treat as a secret (pass it from Key Vault).')
@secure()
@minLength(1)
param teamsWebhookUrl string

@description('Recipient of failure notifications (a team mailbox or distribution list).')
@minLength(3)
param notificationEmail string

@description('Recipient of escalations (the operations on-call mailbox).')
@minLength(3)
param escalationEmail string

// Verify with: az role definition list --name "Azure Service Bus Data Receiver" --query [0].name
var serviceBusDataReceiverRole = '4f6d3b9b-027b-4f4b-9227-6f0f6c4b3b6d'

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusName
}

resource failuresTopic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' existing = {
  parent: serviceBus
  name: 'integration-failures'
}

resource errorSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' existing = {
  parent: failuresTopic
  name: 'error-notification'
}

resource escalationSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' existing = {
  parent: failuresTopic
  name: 'escalation'
}

resource serviceBusConnection 'Microsoft.Web/connections@2016-06-01' = {
  name: 'servicebus-${namePrefix}-${environment}'
  location: location
  properties: {
    displayName: 'Service Bus (managed identity)'
    api: {
      id: subscriptionResourceId('Microsoft.Web/locations/managedApis', location, 'servicebus')
    }
    // Documented ARM property for managed-identity connections; the published Bicep type definitions do not list it yet.
    #disable-next-line BCP089
    parameterValueSet: {
      name: 'managedIdentityAuth'
      values: {
        namespaceEndpoint: {
          value: 'sb://${serviceBusName}.servicebus.windows.net'
        }
      }
    }
  }
}

// Interactive OAuth: created unauthorized; a person authorizes it once in the portal.
resource officeConnection 'Microsoft.Web/connections@2016-06-01' = {
  name: 'office365-${namePrefix}-${environment}'
  location: location
  properties: {
    displayName: 'Office 365 Outlook (operations mailbox)'
    api: {
      id: subscriptionResourceId('Microsoft.Web/locations/managedApis', location, 'office365')
    }
  }
}

var connections = {
  servicebus: {
    connectionId: serviceBusConnection.id
    connectionName: 'servicebus'
    id: subscriptionResourceId('Microsoft.Web/locations/managedApis', location, 'servicebus')
    connectionProperties: {
      authentication: {
        type: 'ManagedServiceIdentity'
      }
    }
  }
  office365: {
    connectionId: officeConnection.id
    connectionName: 'office365'
    id: subscriptionResourceId('Microsoft.Web/locations/managedApis', location, 'office365')
  }
}

resource errorNotification 'Microsoft.Logic/workflows@2019-05-01' = {
  name: 'logic-${namePrefix}-${environment}-error-notification'
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    state: 'Enabled'
    definition: loadJsonContent('../logicapps/error-notification.workflow.json')
    parameters: {
      '$connections': {
        value: connections
      }
      teamsWebhookUrl: {
        value: teamsWebhookUrl
      }
      notificationEmail: {
        value: notificationEmail
      }
    }
  }
}

resource escalation 'Microsoft.Logic/workflows@2019-05-01' = {
  name: 'logic-${namePrefix}-${environment}-escalation'
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    state: 'Enabled'
    definition: loadJsonContent('../logicapps/escalation.workflow.json')
    parameters: {
      '$connections': {
        value: connections
      }
      teamsWebhookUrl: {
        value: teamsWebhookUrl
      }
      escalationEmail: {
        value: escalationEmail
      }
    }
  }
}

// Least privilege: each workflow may only receive from its own subscription.
resource errorNotificationReceiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(errorSubscription.id, errorNotification.name, serviceBusDataReceiverRole)
  scope: errorSubscription
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataReceiverRole)
    principalId: errorNotification.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource escalationReceiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(escalationSubscription.id, escalation.name, serviceBusDataReceiverRole)
  scope: escalationSubscription
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataReceiverRole)
    principalId: escalation.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output errorNotificationName string = errorNotification.name
output escalationName string = escalation.name
output officeConnectionName string = officeConnection.name
