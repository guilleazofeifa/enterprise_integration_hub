// Enterprise Integration Hub: AKS platform (ADR-002).
// Resource-group scope:  az deployment group create -g <rg> -f main.bicep -p main.dev.bicepparam
//
// Creates: Log Analytics, ACR, AKS (OIDC + Workload ID + app routing + Key Vault CSI + Container Insights),
// Key Vault (RBAC), Cosmos DB (serverless, keys disabled) with the plan's containers, and one user-assigned
// managed identity per service, federated to its Kubernetes service account and granted least-privilege access.

targetScope = 'resourceGroup'

type logicAppsSettings = {
  @description('Teams Workflows webhook URL for the operations channel (a secret: pass it from Key Vault with getSecret).')
  @secure()
  @minLength(1)
  teamsWebhookUrl: string

  @description('Recipient of failure notifications (a team mailbox or distribution list).')
  @minLength(3)
  notificationEmail: string

  @description('Recipient of escalations (the operations on-call mailbox).')
  @minLength(3)
  escalationEmail: string
}

type monitoringSettings = {
  @description('Mailbox that receives the Azure Monitor alerts.')
  @minLength(3)
  alertEmail: string

  @description('Also create an Azure Managed Grafana instance (billed hourly).')
  deployGrafana: bool?
}

var deployLogicApps = logicApps != null

@description('Short environment name, used in resource names.')
@allowed(['dev', 'qa', 'staging', 'prod'])
param environment string = 'dev'

param location string = resourceGroup().location

@description('Prefix for resource names.')
@minLength(2)
@maxLength(10)
param namePrefix string = 'hub'

@description('Kubernetes namespace the services are deployed to.')
param kubernetesNamespace string = 'hub'

@description('Cosmos DB database name (must match global.cosmosDatabase in the Helm values).')
param cosmosDatabase string = 'hub'

param nodeVmSize string = 'Standard_D2ds_v5'

@minValue(1)
param nodeMinCount int = 1

@minValue(1)
param nodeMaxCount int = 3

@description('Entra object id granted "Azure Kubernetes Service RBAC Cluster Admin" (local accounts are disabled). Empty to skip.')
param clusterAdminPrincipalId string = ''

@description('Settings for the Error Notification and Escalation Logic Apps. Leave unset to not deploy them (and not create the integration-failures topic); when set, every value is required and validated before anything is deployed.')
param logicApps logicAppsSettings?

@description('Azure Monitor alerts, platform diagnostics and (optionally) Managed Grafana. Leave unset to deploy none of them.')
param monitoring monitoringSettings?


var suffix = uniqueString(resourceGroup().id)
var acrName = take('acr${namePrefix}${environment}${suffix}', 50)
var aksName = 'aks-${namePrefix}-${environment}'
var keyVaultName = take('kv-${namePrefix}-${environment}-${suffix}', 24)
var cosmosName = take('cosmos-${namePrefix}-${environment}-${suffix}', 44)
var lawName = 'law-${namePrefix}-${environment}'
var serviceBusName = take('sb-${namePrefix}-${environment}-${suffix}', 50)

// Built-in role definition ids.
var acrPullRole = '7f951dda-4ed3-4680-a7ca-43fe172d538d'
var keyVaultSecretsUserRole = '4633458b-17de-4789-ae69-9d1a8e7a4ba2'
var aksRbacClusterAdminRole = 'b1ff04bb-8a4e-4dc4-8eb5-8693973ce19b'
var monitoringMetricsPublisherRole = '3913510d-42f4-4e42-8a64-420c390055eb'
var cosmosDataReaderRole = '00000000-0000-0000-0000-000000000001'
var cosmosDataContributorRole = '00000000-0000-0000-0000-000000000002'
// Verify with: az role definition list --name "Azure Service Bus Data Sender" --query [0].name
var serviceBusDataSenderRole = '69a216fc-b8fb-44d8-bc22-1f3c2cd27a39'
var serviceBusDataReceiverRole = '4f6d3b9b-027b-4f4b-9227-6f0f6c4b3b6d'

// PLAN.md section 10.
var cosmosContainers = [
  { name: 'Orders', partitionKey: '/customerId', ttlEnabled: false }
  { name: 'Customers', partitionKey: '/id', ttlEnabled: false }
  { name: 'AuditLogs', partitionKey: '/serviceName', ttlEnabled: false }
  // Sprint 9 deviation from PLAN.md: there is no OutboxMessages container. Pending events live inside the
  // entity's own document so they commit atomically with it (ADR-005).
  { name: 'ProcessedMessages', partitionKey: '/messageId', ttlEnabled: true }
]

// One identity per service (least privilege). Service account name == Helm release name.
var serviceNames = [
  'order-service'
  'customer-service'
  'query-service'
  'integration-service'
]

// Data-plane grants. Entra data-plane roles cannot create databases/containers, which is why they are
// provisioned here and the services run with Cosmos__CreateResources=false.
var cosmosGrants = [
  { service: 'order-service', role: cosmosDataContributorRole, scope: '/dbs/${cosmosDatabase}/colls/Orders' }
  { service: 'customer-service', role: cosmosDataContributorRole, scope: '/dbs/${cosmosDatabase}/colls/Customers' }
  { service: 'query-service', role: cosmosDataReaderRole, scope: '/dbs/${cosmosDatabase}' }
  { service: 'integration-service', role: cosmosDataContributorRole, scope: '/dbs/${cosmosDatabase}/colls/ProcessedMessages' }
]

// Services that read secrets (ERP/CRM credentials) from Key Vault.
var keyVaultReaders = [
  'integration-service'
]

resource law 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: lawName
  location: location
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}


// Application Insights (Sprint 13), workspace-based so traces, requests, dependencies and exceptions land in the same Log Analytics
// workspace as Container Insights. Local (key) authentication is off: services send telemetry with their workload identity.
resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: 'appi-${namePrefix}-${environment}'
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    WorkspaceResourceId: law.id
    DisableLocalAuth: true
    RetentionInDays: 30
  }
}

resource telemetryPublishers 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for name in serviceNames: {
    name: guid(appInsights.id, name, monitoringMetricsPublisherRole)
    scope: appInsights
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringMetricsPublisherRole)
      principalId: identity[indexOf(serviceNames, name)].properties.principalId
      principalType: 'ServicePrincipal'
    }
  }
]

resource acr 'Microsoft.ContainerRegistry/registries@2023-07-01' = {
  name: acrName
  location: location
  sku: { name: 'Standard' }
  properties: {
    adminUserEnabled: false
  }
}

resource aks 'Microsoft.ContainerService/managedClusters@2024-09-01' = {
  name: aksName
  location: location
  identity: { type: 'SystemAssigned' }
  sku: {
    name: 'Base'
    tier: 'Free'
  }
  properties: {
    dnsPrefix: aksName
    disableLocalAccounts: true
    aadProfile: {
      managed: true
      enableAzureRBAC: true
      tenantID: tenant().tenantId
    }
    agentPoolProfiles: [
      {
        name: 'system'
        mode: 'System'
        vmSize: nodeVmSize
        osType: 'Linux'
        count: nodeMinCount
        minCount: nodeMinCount
        maxCount: nodeMaxCount
        enableAutoScaling: true
        type: 'VirtualMachineScaleSets'
      }
    ]
    networkProfile: {
      networkPlugin: 'azure'
      networkPluginMode: 'overlay'
      networkPolicy: 'azure'
    }
    oidcIssuerProfile: { enabled: true }
    securityProfile: {
      workloadIdentity: { enabled: true }
    }
    ingressProfile: {
      webAppRouting: { enabled: true }
    }
    addonProfiles: {
      azureKeyvaultSecretsProvider: {
        enabled: true
        config: { enableSecretRotation: 'true' }
      }
      omsagent: {
        enabled: true
        config: { logAnalyticsWorkspaceResourceID: law.id }
      }
    }
  }
}

// AKS pulls images with its kubelet identity: no image pull secrets.
resource acrPull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(acr.id, aks.id, acrPullRole)
  scope: acr
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', acrPullRole)
    principalId: aks.properties.identityProfile.kubeletidentity.objectId
    principalType: 'ServicePrincipal'
  }
}

resource clusterAdmin 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(clusterAdminPrincipalId)) {
  name: guid(aks.id, clusterAdminPrincipalId, aksRbacClusterAdminRole)
  scope: aks
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', aksRbacClusterAdminRole)
    principalId: clusterAdminPrincipalId
  }
}

resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  properties: {
    tenantId: tenant().tenantId
    sku: { family: 'A', name: 'standard' }
    enableRbacAuthorization: true
    enableSoftDelete: true
    enablePurgeProtection: true
    softDeleteRetentionInDays: 30
  }
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' = {
  name: cosmosName
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    capabilities: [{ name: 'EnableServerless' }]
    locations: [
      {
        locationName: location
        failoverPriority: 0
        isZoneRedundant: false
      }
    ]
    consistencyPolicy: { defaultConsistencyLevel: 'Session' }
    // Entra only: account keys are disabled, so no key can leak.
    disableLocalAuth: true
    minimalTlsVersion: 'Tls12'
  }
}

resource cosmosDb 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-05-15' = {
  parent: cosmos
  name: cosmosDatabase
  properties: {
    resource: { id: cosmosDatabase }
  }
}

resource cosmosContainer 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-05-15' = [
  for container in cosmosContainers: {
    parent: cosmosDb
    name: container.name
    properties: {
      resource: {
        id: container.name
        partitionKey: {
          paths: [container.partitionKey]
          kind: 'Hash'
        }
        // -1 = items expire only when they carry their own ttl (ProcessedMessages entries, 15 days).
        defaultTtl: container.ttlEnabled ? -1 : null
      }
    }
  }
]

// Service Bus (PLAN.md section 12). Standard tier: topics are not available on Basic.
// Local (SAS) auth is disabled: services authenticate with their Workload ID.
resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: serviceBusName
  location: location
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true
    minimumTlsVersion: '1.2'
  }
}

resource ordersTopic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' = {
  parent: serviceBus
  name: 'orders-topic'
  properties: {
    defaultMessageTimeToLive: 'P14D'
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
  }
}

resource customersTopic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' = {
  parent: serviceBus
  name: 'customers-topic'
  properties: {
    defaultMessageTimeToLive: 'P14D'
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'
  }
}

// Queue Pattern: the main work queue. After maxDeliveryCount failed attempts a message moves to its
// dead-letter sub-queue (integration-queue/$deadletterqueue, "integration-dlq" in the plan).
resource integrationQueue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: serviceBus
  name: 'integration-queue'
  properties: {
    maxDeliveryCount: 5
    // Longer than the workflow's delivery retries (about 3 minutes), so the lock is still held when the message is completed.
    lockDuration: 'PT5M'
    deadLetteringOnMessageExpiration: true
    defaultMessageTimeToLive: 'P14D'
  }
}

// Target of the Triggered Retry pattern (Sprint 8/10).
resource retryQueue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: serviceBus
  name: 'retry-queue'
  properties: {
    maxDeliveryCount: 5
    // Longer than the workflow's delivery retries (about 3 minutes), so the lock is still held when the message is completed.
    lockDuration: 'PT5M'
    deadLetteringOnMessageExpiration: true
    defaultMessageTimeToLive: 'P14D'
  }
}

// Domain events flow topic -> subscription -> integration-queue (auto-forward), so the Integration Service
// reads one queue and each topic can still gain more subscribers (the projection function, Sprint 6+).
resource ordersToIntegration 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' = {
  parent: ordersTopic
  name: 'integration'
  properties: {
    forwardTo: integrationQueue.name
    maxDeliveryCount: 5
  }
}

resource customersToIntegration 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' = {
  parent: customersTopic
  name: 'integration'
  properties: {
    forwardTo: integrationQueue.name
    maxDeliveryCount: 5
  }
}

// Failure notifications (Sprint 12), only when logicApps is set: the Integration Service publishes IntegrationFailed (a message ended in the dead-letter queue)
// and IntegrationEscalated (failures keep happening). Each Logic App reads its own subscription, selected by the eventType property.
resource integrationFailuresTopic 'Microsoft.ServiceBus/namespaces/topics@2024-01-01' = if (deployLogicApps) {
  parent: serviceBus
  name: 'integration-failures'
  properties: {
    defaultMessageTimeToLive: 'P7D'
    requiresDuplicateDetection: false
  }
}

resource errorNotificationSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' = if (deployLogicApps) {
  parent: integrationFailuresTopic
  name: 'error-notification'
  properties: {
    maxDeliveryCount: 10
    // Longer than the workflow's delivery retries (about 3 minutes), so the lock is still held when the message is completed.
    lockDuration: 'PT5M'
    deadLetteringOnMessageExpiration: true
  }
}

resource errorNotificationFilter 'Microsoft.ServiceBus/namespaces/topics/subscriptions/rules@2024-01-01' = if (deployLogicApps) {
  parent: errorNotificationSubscription
  name: '$Default'
  properties: {
    filterType: 'SqlFilter'
    sqlFilter: {
      sqlExpression: 'eventType = \'IntegrationFailed\''
    }
  }
}

resource escalationSubscription 'Microsoft.ServiceBus/namespaces/topics/subscriptions@2024-01-01' = if (deployLogicApps) {
  parent: integrationFailuresTopic
  name: 'escalation'
  properties: {
    maxDeliveryCount: 10
    // Longer than the workflow's delivery retries (about 3 minutes), so the lock is still held when the message is completed.
    lockDuration: 'PT5M'
    deadLetteringOnMessageExpiration: true
  }
}

resource escalationFilter 'Microsoft.ServiceBus/namespaces/topics/subscriptions/rules@2024-01-01' = if (deployLogicApps) {
  parent: escalationSubscription
  name: '$Default'
  properties: {
    filterType: 'SqlFilter'
    sqlFilter: {
      sqlExpression: 'eventType = \'IntegrationEscalated\''
    }
  }
}

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = [
  for name in serviceNames: {
    name: 'id-${namePrefix}-${environment}-${name}'
    location: location
  }
]

// Federates each identity with its service account: system:serviceaccount:<namespace>:<name>.
resource federation 'Microsoft.ManagedIdentity/userAssignedIdentities/federatedIdentityCredentials@2023-01-31' = [
  for (name, i) in serviceNames: {
    parent: identity[i]
    name: name
    properties: {
      issuer: aks.properties.oidcIssuerProfile.issuerURL
      subject: 'system:serviceaccount:${kubernetesNamespace}:${name}'
      audiences: ['api://AzureADTokenExchange']
    }
  }
]

resource cosmosRoleAssignment 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-05-15' = [
  for grant in cosmosGrants: {
    parent: cosmos
    name: guid(cosmos.id, grant.service, grant.role, grant.scope)
    properties: {
      roleDefinitionId: '${cosmos.id}/sqlRoleDefinitions/${grant.role}'
      principalId: identity[indexOf(serviceNames, grant.service)].properties.principalId
      scope: '${cosmos.id}${grant.scope}'
    }
    dependsOn: [cosmosContainer]
  }
]

resource keyVaultSecretsUser 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for name in keyVaultReaders: {
    name: guid(keyVault.id, name, keyVaultSecretsUserRole)
    scope: keyVault
    properties: {
      roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', keyVaultSecretsUserRole)
      principalId: identity[indexOf(serviceNames, name)].properties.principalId
      principalType: 'ServicePrincipal'
    }
  }
]

// Least privilege: publishers may only send to their own topic; the consumer only receives from its queue.
resource ordersSender 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(ordersTopic.id, 'order-service', serviceBusDataSenderRole)
  scope: ordersTopic
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataSenderRole)
    principalId: identity[indexOf(serviceNames, 'order-service')].properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource customersSender 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(customersTopic.id, 'customer-service', serviceBusDataSenderRole)
  scope: customersTopic
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataSenderRole)
    principalId: identity[indexOf(serviceNames, 'customer-service')].properties.principalId
    principalType: 'ServicePrincipal'
  }
}

resource integrationReceiver 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(integrationQueue.id, 'integration-service', serviceBusDataReceiverRole)
  scope: integrationQueue
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataReceiverRole)
    principalId: identity[indexOf(serviceNames, 'integration-service')].properties.principalId
    principalType: 'ServicePrincipal'
  }
}

// The Integration Service announces failures; it may only send to this topic.
resource integrationFailuresSender 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployLogicApps) {
  name: guid(integrationFailuresTopic.id, 'integration-service', serviceBusDataSenderRole)
  scope: integrationFailuresTopic
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataSenderRole)
    principalId: identity[indexOf(serviceNames, 'integration-service')].properties.principalId
    principalType: 'ServicePrincipal'
  }
}

module logicAppsModule 'logic-apps.bicep' = if (deployLogicApps) {
  name: 'logic-apps'
  dependsOn: [
    errorNotificationFilter
    escalationFilter
  ]
  params: {
    location: location
    namePrefix: namePrefix
    environment: environment
    serviceBusName: serviceBus.name
    teamsWebhookUrl: logicApps!.teamsWebhookUrl
    notificationEmail: logicApps!.notificationEmail
    escalationEmail: logicApps!.escalationEmail
  }
}

module monitoringModule 'monitoring.bicep' = if (monitoring != null) {
  name: 'monitoring'
  params: {
    location: location
    namePrefix: namePrefix
    environment: environment
    logAnalyticsWorkspaceId: law.id
    serviceBusName: serviceBus.name
    cosmosAccountName: cosmos.name
    alertEmail: monitoring!.alertEmail
    deployGrafana: monitoring!.?deployGrafana ?? false
  }
}

output acrName string = acr.name
output acrLoginServer string = acr.properties.loginServer
output aksName string = aks.name
output oidcIssuerUrl string = aks.properties.oidcIssuerProfile.issuerURL
output keyVaultName string = keyVault.name
output cosmosEndpoint string = cosmos.properties.documentEndpoint
output cosmosDatabase string = cosmosDatabase
output serviceBusNamespace string = '${serviceBus.name}.servicebus.windows.net'
@description('Pass as global.appInsightsConnectionString (it is not a secret: access needs the Monitoring Metrics Publisher role).')
output appInsightsConnectionString string = appInsights.properties.ConnectionString
@description('Pass as serviceAccount.clientId for each Helm release.')
output identityClientIds object = {
  'order-service': identity[indexOf(serviceNames, 'order-service')].properties.clientId
  'customer-service': identity[indexOf(serviceNames, 'customer-service')].properties.clientId
  'query-service': identity[indexOf(serviceNames, 'query-service')].properties.clientId
  'integration-service': identity[indexOf(serviceNames, 'integration-service')].properties.clientId
}
output grafanaEndpoint string = monitoring != null ? monitoringModule!.outputs.grafanaEndpoint : ''
