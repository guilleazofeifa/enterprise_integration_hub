// Azure Monitor alerting and Managed Grafana (Sprint 13/14, PLAN.md section 19). Deployed from main.bicep when its monitoring parameter is set.
// Dashboards live in ../grafana/*.json and are imported once (see infra/README.md).

param location string
param namePrefix string
param environment string
param logAnalyticsWorkspaceId string
param serviceBusName string
param cosmosAccountName string

@minLength(3)
@description('Mailbox that receives the Azure Monitor alerts.')
param alertEmail string

@description('Also create an Azure Managed Grafana instance (Standard SKU, billed hourly) and give it read access to this resource group.')
param deployGrafana bool = false

@description('Alert when a queue or subscription holds this many active messages (a backlog the consumers are not draining).')
param backlogThreshold int = 1000

@description('Alert when the 95th percentile of ERP calls exceeds this many milliseconds.')
param erpLatencyThresholdMs int = 2000

@description('Alert when more than this percentage of API requests are answered with a 5xx in 5 minutes (4xx are client errors and do not count).')
param apiErrorRatePercent int = 5

var monitoringReaderRole = '43d0d8ad-25c7-4714-9337-8ba259a9fe05'
var logAnalyticsReaderRole = '73c42c96-874c-492b-b04b-76a2f7e6de8e'

resource serviceBus 'Microsoft.ServiceBus/namespaces@2024-01-01' existing = {
  name: serviceBusName
}

resource cosmos 'Microsoft.DocumentDB/databaseAccounts@2024-05-15' existing = {
  name: cosmosAccountName
}

resource actionGroup 'Microsoft.Insights/actionGroups@2023-01-01' = {
  name: 'ag-${namePrefix}-${environment}-ops'
  location: 'global'
  properties: {
    groupShortName: take('${namePrefix}ops', 12)
    enabled: true
    emailReceivers: [
      {
        name: 'operations'
        emailAddress: alertEmail
        useCommonAlertSchema: true
      }
    ]
  }
}

// Platform logs and metrics to the same workspace as Application Insights, so one place answers "what happened".
resource serviceBusDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-log-analytics'
  scope: serviceBus
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    logs: [
      { category: 'OperationalLogs', enabled: true }
    ]
    metrics: [
      { category: 'AllMetrics', enabled: true }
    ]
  }
}

// Metrics only: DataPlaneRequests/QueryRuntimeStatistics logs are high volume and nothing reads them yet; add them with a panel or alert that does.
resource cosmosDiagnostics 'Microsoft.Insights/diagnosticSettings@2021-05-01-preview' = {
  name: 'to-log-analytics'
  scope: cosmos
  properties: {
    workspaceId: logAnalyticsWorkspaceId
    metrics: [
      { category: 'Requests', enabled: true }
    ]
  }
}

// Any message in a dead-letter queue is work nobody is doing: always worth a look.
resource deadLetterAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${namePrefix}-${environment}-deadletter'
  location: 'global'
  properties: {
    description: 'Messages are sitting in a Service Bus dead-letter queue. Inspect, fix the cause, replay (see infra/README.md).'
    severity: 2
    enabled: true
    scopes: [serviceBus.id]
    evaluationFrequency: 'PT1M'
    windowSize: 'PT5M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'DeadLetteredMessages'
          criterionType: 'StaticThresholdCriterion'
          metricName: 'DeadletteredMessages'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          operator: 'GreaterThan'
          threshold: 0
          timeAggregation: 'Maximum'
        }
      ]
    }
    actions: [{ actionGroupId: actionGroup.id }]
  }
}

resource backlogAlert 'Microsoft.Insights/metricAlerts@2018-03-01' = {
  name: 'alert-${namePrefix}-${environment}-backlog'
  location: 'global'
  properties: {
    description: 'Active messages are piling up: consumers are down, slow, or held by an open ERP circuit.'
    severity: 3
    enabled: true
    scopes: [serviceBus.id]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      'odata.type': 'Microsoft.Azure.Monitor.SingleResourceMultipleMetricCriteria'
      allOf: [
        {
          name: 'ActiveMessages'
          criterionType: 'StaticThresholdCriterion'
          metricName: 'ActiveMessages'
          metricNamespace: 'Microsoft.ServiceBus/namespaces'
          operator: 'GreaterThan'
          threshold: backlogThreshold
          timeAggregation: 'Minimum' // the backlog never dipped below the threshold for the whole window
        }
      ]
    }
    actions: [{ actionGroupId: actionGroup.id }]
  }
}

resource apiErrorAlert 'Microsoft.Insights/scheduledQueryRules@2022-06-15' = {
  name: 'alert-${namePrefix}-${environment}-api-errors'
  location: location
  properties: {
    displayName: 'API error rate above ${apiErrorRatePercent}%'
    description: 'More than ${apiErrorRatePercent}% of API requests were answered with a 5xx in the last 5 minutes (at least 20 requests, so a quiet period cannot trip it).'
    severity: 2
    enabled: true
    scopes: [logAnalyticsWorkspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT5M'
    criteria: {
      allOf: [
        {
          query: 'AppRequests | where AppRoleName != "erp-mock" | summarize total = count(), failed = countif(toint(ResultCode) >= 500) | where total >= 20 and failed * 100.0 / total > ${apiErrorRatePercent}'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
        }
      ]
    }
    actions: { actionGroups: [actionGroup.id] }
  }
}

resource erpLatencyAlert 'Microsoft.Insights/scheduledQueryRules@2022-06-15' = {
  name: 'alert-${namePrefix}-${environment}-erp-latency'
  location: location
  properties: {
    displayName: 'ERP calls slower than ${erpLatencyThresholdMs} ms (p95)'
    description: 'The 95th percentile of outgoing calls to the ERP exceeded ${erpLatencyThresholdMs} ms over 15 minutes.'
    severity: 3
    enabled: true
    scopes: [logAnalyticsWorkspaceId]
    evaluationFrequency: 'PT5M'
    windowSize: 'PT15M'
    criteria: {
      allOf: [
        {
          query: 'AppDependencies | where tostring(Properties["hub.backend"]) == "erp" | summarize calls = count(), p95 = percentile(DurationMs, 95) | where calls >= 10 and p95 > ${erpLatencyThresholdMs}'
          timeAggregation: 'Count'
          operator: 'GreaterThan'
          threshold: 0
          failingPeriods: { numberOfEvaluationPeriods: 1, minFailingPeriodsToAlert: 1 }
        }
      ]
    }
    actions: { actionGroups: [actionGroup.id] }
  }
}

resource grafana 'Microsoft.Dashboard/grafana@2023-09-01' = if (deployGrafana) {
  // 2-23 chars, starts with a letter, ends alphanumeric, globally unique: readable part first (shortened), then the hash, never cut.
  name: 'g${take(replace('${namePrefix}${environment}', '-', ''), 8)}${take(uniqueString(resourceGroup().id), 12)}'
  location: location
  sku: { name: 'Standard' }
  identity: { type: 'SystemAssigned' }
  properties: {
    publicNetworkAccess: 'Enabled'
    zoneRedundancy: 'Disabled'
    apiKey: 'Disabled'
    deterministicOutboundIP: 'Disabled'
  }
}

// Read-only: Grafana queries metrics and logs, it never changes anything.
resource grafanaMonitoringReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployGrafana) {
  name: guid(resourceGroup().id, 'grafana', monitoringReaderRole)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', monitoringReaderRole)
    principalId: grafana!.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource grafanaLogReader 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (deployGrafana) {
  name: guid(resourceGroup().id, 'grafana', logAnalyticsReaderRole)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', logAnalyticsReaderRole)
    principalId: grafana!.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output actionGroupId string = actionGroup.id
output grafanaEndpoint string = deployGrafana ? grafana!.properties.endpoint : ''
