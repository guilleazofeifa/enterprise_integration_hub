// Registers the AKS ingress as a backend of an existing API Management instance and applies the Hub
// JWT/correlation policy (infra/apim/policies/api-policy.xml) to an API that routes to it.
//   az deployment group create -g <apim-rg> -f apim-backend.bicep -p apimName=<name> ingressBaseUrl=https://<host>

targetScope = 'resourceGroup'

param apimName string

@description('Public base URL of the AKS application-routing ingress, e.g. https://hub.contoso.com (no trailing slash).')
param ingressBaseUrl string

param backendName string = 'hub-aks'

@description('Entra tenant and EIH API audience, used by the validate-jwt policy.')
param entraTenantId string
param entraApiAudience string

@description('Origin of the Angular SPA allowed by the CORS policy, e.g. https://hub.contoso.com.')
param spaOrigin string

resource apim 'Microsoft.ApiManagement/service@2023-09-01-preview' existing = {
  name: apimName
}

resource backend 'Microsoft.ApiManagement/service/backends@2023-09-01-preview' = {
  parent: apim
  name: backendName
  properties: {
    title: 'Hub services on AKS'
    description: 'AKS ingress (application routing / NGINX)'
    protocol: 'http'
    url: ingressBaseUrl
    tls: {
      validateCertificateChain: true
      validateCertificateName: true
    }
  }
}

resource tenantNamedValue 'Microsoft.ApiManagement/service/namedValues@2023-09-01-preview' = {
  parent: apim
  name: 'entra-tenant-id'
  properties: {
    displayName: 'entra-tenant-id'
    value: entraTenantId
  }
}

resource audienceNamedValue 'Microsoft.ApiManagement/service/namedValues@2023-09-01-preview' = {
  parent: apim
  name: 'entra-api-audience'
  properties: {
    displayName: 'entra-api-audience'
    value: entraApiAudience
  }
}

resource spaOriginNamedValue 'Microsoft.ApiManagement/service/namedValues@2023-09-01-preview' = {
  parent: apim
  name: 'spa-origin'
  properties: {
    displayName: 'spa-origin'
    value: spaOrigin
  }
}

resource api 'Microsoft.ApiManagement/service/apis@2023-09-01-preview' = {
  parent: apim
  name: 'hub-api'
  properties: {
    displayName: 'Enterprise Integration Hub'
    path: ''
    protocols: ['https']
    subscriptionRequired: false // callers are authenticated by the Entra JWT, validated by the policy
    serviceUrl: ingressBaseUrl
  }
}

// APIM matches by method + template; "/*" catches every path under the API. OPTIONS is needed so the
// <cors> policy can answer browser preflights; DELETE/PATCH stay closed because no service exposes them.
resource operations 'Microsoft.ApiManagement/service/apis/operations@2023-09-01-preview' = [
  for method in ['GET', 'POST', 'PUT', 'OPTIONS']: {
    parent: api
    name: toLower(method)
    properties: {
      displayName: '${method} (all paths)'
      method: method
      urlTemplate: '/*'
    }
  }
]

resource policy 'Microsoft.ApiManagement/service/apis/policies@2023-09-01-preview' = {
  parent: api
  name: 'policy'
  properties: {
    format: 'rawxml'
    // Route this API to the AKS backend by injecting set-backend-service as the last inbound step.
    value: replace(loadTextContent('../apim/policies/api-policy.xml'), '</inbound>', '  <set-backend-service backend-id="${backendName}" />\n  </inbound>')
  }
  dependsOn: [tenantNamedValue, audienceNamedValue, spaOriginNamedValue, backend, operations]
}
