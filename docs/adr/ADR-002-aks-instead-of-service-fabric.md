# ADR-002: AKS instead of Service Fabric

## Status
Accepted. Supersedes the Service Fabric consequence in ADR-001.

## Context
PLAN.md chose Azure Service Fabric to host the microservices (Order, Customer, Query, Integration). ADR-001 left open whether Service Fabric supports .NET 10. Kubernetes skills transfer better to the architect roles this project targets. The services are already stateless ASP.NET Core APIs, and none of them uses Service Fabric programming models such as Reliable Services or Reliable Collections.

## Decision
Host all services as containers on Azure Kubernetes Service (AKS):
- Store images in Azure Container Registry (ACR), with AKS pulling from it through its kubelet managed identity.
- Package each service with Helm: one shared chart, plus a values file per service.
- Use one Deployment, Service and HorizontalPodAutoscaler per service.
- Route ingress through the AKS application routing add-on (managed NGINX), with Azure API Management in front.
- Give pods access to Key Vault, Cosmos DB and Service Bus through Microsoft Entra Workload ID, with no secrets in pods.
- Mount Key Vault secrets with the Secrets Store CSI driver.
- Back the liveness (`/health/live`) and readiness (`/health/ready`) probes with ASP.NET Core health checks.
- Collect telemetry with Container Insights plus OpenTelemetry to Application Insights.

## Consequences
- The .NET 8 fallback in ADR-001 no longer applies. .NET 10 runs in containers with no platform constraint.
- Each service needs a Dockerfile, and CI builds the images and pushes them to ACR.
- CD deploys with `helm upgrade --install` from Azure Pipelines, one environment at a time.
- Infrastructure (AKS, ACR, identities) is defined in Bicep under `infra/aks/`, and charts live under `infra/helm/`.
- Cost: use a small dev node pool and stop the cluster when it's idle.
