# PLAN.md

# Enterprise Integration Hub on Azure

## 1. Executive Summary

Enterprise Integration Hub es una plataforma de integración empresarial diseñada para demostrar capacidades avanzadas de arquitectura sobre Microsoft Azure utilizando .NET 11, Angular, Azure Kubernetes Service (AKS) y patrones modernos de integración empresarial.

El objetivo principal es construir una solución defendible en entrevistas técnicas para posiciones de:

- Senior Software Engineer
- Lead Software Engineer
- Azure Solution Architect
- Integration Architect
- Cloud Architect

La solución demuestra:

- Arquitectura de microservicios
- Integración empresarial
- Arquitectura dirigida por eventos
- Observabilidad distribuida
- Resiliencia
- Seguridad empresarial
- DevOps e Infraestructura como Código

---

# 2. Business Scenario

Una organización debe integrar múltiples sistemas corporativos:

- ERP
- CRM
- Inventory Management

Los sistemas externos pueden comunicarse mediante:

- APIs REST
- Eventos asíncronos
- Webhooks
- Intercambio de archivos

La plataforma debe permitir:

- Creación de órdenes
- Gestión de clientes
- Sincronización de datos
- Integración en tiempo real
- Procesamiento asíncrono
- Recuperación automática de fallos
- Trazabilidad completa

---

# 3. Objetivos Arquitectónicos

## Funcionales

- Crear órdenes
- Consultar órdenes
- Gestionar clientes
- Integrar sistemas externos
- Gestionar callbacks
- Procesar archivos de integración
- Notificar errores operativos

## No Funcionales

- Seguridad OAuth 2.0
- Escalabilidad horizontal
- Alta disponibilidad
- Resiliencia
- Observabilidad distribuida
- Idempotencia
- Trazabilidad de extremo a extremo
- Despliegues automatizados

---

# 4. Principios Arquitectónicos

## Domain Driven Design

Separación clara de dominios:

```text
Orders
Customers
Integrations
Reporting
```

---

## Event Driven Architecture

Comunicación desacoplada mediante eventos.

---

## Cloud Native

Diseño basado en servicios administrados de Azure.

---

## Fail Fast

Los errores deben detectarse rápidamente y propagarse de manera controlada.

---

## Observability First

Todo proceso debe ser observable.

---

# 5. Tecnologías

## Frontend

- Angular
- Angular Material
- MSAL

## Backend

- .NET 8
- ASP.NET Core

## Seguridad

- Microsoft Entra ID
- OAuth 2.0
- OpenID Connect

## API Layer

- Azure API Management

## Plataforma de Servicios

- Azure Kubernetes Service (AKS)
- Azure Container Registry (ACR)
- Helm
- Microsoft Entra Workload ID

Ver ADR-002.

## Mensajería

- Azure Service Bus

## Integración

- Azure Functions
- Azure Logic Apps

## Persistencia

- Azure Cosmos DB

## Almacenamiento

- Azure Blob Storage

## Secret Management

- Azure Key Vault

## Observabilidad

- OpenTelemetry
- Application Insights
- Azure Monitor
- Grafana

## DevOps

- Azure DevOps
- Azure Repos
- Azure Pipelines

---

# 6. Arquitectura General

```text
Angular
    |
OAuth2 / OIDC
    |
Microsoft Entra ID
    |
Azure API Management
    |
AKS Ingress (application routing / NGINX)
    |
--------------------------------------------------
|                |                              |
Order Service    Customer Service       Query Service
                       |
          Azure Kubernetes Service (AKS)
                       |
                Azure Service Bus
                       |
               Integration Service
                       |
      ------------------------------------
      |                |                |
      ERP             CRM         Inventory
      |
------------------------------------------------
|                      |                       |
Callbacks        File Integration       Failures
|                      |                       |
Callback Fn      File Processing Fn     Logic Apps
|                      |
----------------------------------------
                       |
                  Cosmos DB
                       |
                OpenTelemetry
                       |
             Application Insights
                       |
                Azure Monitor
                       |
                   Grafana

Shared Components

Azure Key Vault
Correlation IDs
Idempotency Store
Transactional Outbox
```

---

# 7. Seguridad

## Authentication

Proveedor:

```text
Microsoft Entra ID
```

Protocolo:

```text
OAuth 2.0
OpenID Connect
```

Flow:

```text
Authorization Code Flow + PKCE
```

---

## Authorization

Scopes:

```text
orders.read
orders.write

customers.read
customers.write
```

Roles:

```text
Administrator

Operator

Viewer

Auditor
```

Un request necesita el scope **y** uno de los roles permitidos (los scopes de lectura los consienten los propios usuarios, por lo que por sí solos no otorgan acceso). Sin rol asignado, Entra no emite token (`appRoleAssignmentRequired`).

| Scope | Roles permitidos |
|---|---|
| `orders.read`, `customers.read` | Administrator, Operator, Viewer |
| `orders.write`, `customers.write` | Administrator, Operator |

Auditor no accede a órdenes ni clientes (solo logs de auditoría, sprint posterior). Los scopes de escritura requieren admin consent.

---

## Secret Management

Todos los secretos se almacenan en Azure Key Vault.

Incluye:

```text
ERP Credentials

CRM Credentials

Service Bus Keys

Cosmos Keys

Certificates

API Secrets
```

Los pods de AKS acceden a Key Vault, Cosmos DB y Service Bus mediante Microsoft Entra Workload ID y el Secrets Store CSI Driver; ningún secreto se almacena en manifiestos ni imágenes.

---

# 8. API Management

Azure API Management actúa como API Gateway empresarial.

Responsabilidades:

```text
JWT Validation

Rate Limiting

API Versioning

Header Injection

Request Transformation

Response Transformation

API Analytics

Correlation ID Injection
```

---

# 9. Microservicios

Todos los servicios se despliegan como contenedores sobre Azure Kubernetes Service (AKS): cada uno con su Deployment, Service y HorizontalPodAutoscaler, expuesto mediante el Ingress Controller y publicado a través de Azure API Management. Los health probes usan `/health/live` (liveness) y `/health/ready` (readiness).

---

## Order Service

Responsabilidades:

```text
Create Orders

Update Orders

Get Orders

Publish Domain Events

Manage Outbox Messages
```

Eventos:

```text
OrderCreated

OrderUpdated

OrderCompleted

OrderFailed
```

---

## Customer Service

Responsabilidades:

```text
Manage Customers

Validate Customer Data

Publish Customer Events
```

Eventos:

```text
CustomerCreated

CustomerUpdated
```

---

## Query Service

Responsabilidades:

```text
Operational Dashboard

CQRS Read Operations

Reporting Queries
```

Este servicio es exclusivamente de lectura.

No contiene lógica de negocio.

---

## Integration Service

Responsabilidades:

```text
ERP Integration

CRM Integration

Inventory Integration

Circuit Breaker

Retry Policies

Error Handling

Integration Events
```

Toda integración externa se concentra aquí.

---

# 10. Persistencia

## Azure Cosmos DB

Cosmos DB es la única base de datos operacional del MVP.

---

## Container: Orders

Partition Key:

```text
/customerId
```

Ejemplo:

```json
{
  "id": "ORD-001",
  "customerId": "CUS-001",
  "status": "Pending",
  "amount": 100
}
```

---

## Container: Customers

Partition Key:

```text
/id
```

---

## Container: AuditLogs

Partition Key:

```text
/serviceName
```

Uso:

```text
Business Auditing

Compliance

Traceability
```

---

## Container: OutboxMessages

Partition Key:

```text
/type
```

Uso:

```text
Transactional Outbox
```

---

## Container: ProcessedMessages

Partition Key:

```text
/messageId
```

Uso:

```text
Idempotency Tracking
```

---

# 11. CQRS Simplificado

## Command Side

```text
Order Service

Customer Service
```

---

## Read Side

```text
Query Service
```

---

## Read Model Updates

```text
Business Event
      |
Service Bus
      |
Projection Function
      |
Cosmos Read Model
      |
Query Service
```

---

# 12. Azure Service Bus

## Topics

```text
orders-topic

customers-topic
```

---

## Queues

```text
integration-queue

retry-queue
```

---

## Dead Letter Queue

```text
integration-dlq
```

---

# 13. Transactional Outbox Pattern

## Problema

Evitar inconsistencia entre:

```text
Persist Data

Publish Event
```

---

## Solución

```text
Order Service
      |
Save Order
      +
Save Outbox Message
      |
Background Publisher
      |
Service Bus
```

---

# 14. Idempotency Strategy

Azure Service Bus opera bajo:

```text
At-Least-Once Delivery
```

Los consumidores deben ser idempotentes.

---

## Flujo

```text
Message Received
      |
Check ProcessedMessages
      |
Already Exists?
      |
Yes -> Ignore
No -> Process
```

---

# 15. Correlation ID Strategy

Header obligatorio:

```http
X-Correlation-Id
```

---

## Propagación

```text
Angular
 |
APIM
 |
Services
 |
Service Bus
 |
Functions
 |
Integrations
```

---

Objetivo:

```text
Distributed Tracing

Auditing

Diagnostics
```

---

# 16. Patrones de Integración

## Queue Pattern

```text
Order Service
      |
Service Bus
      |
Integration Service
```

Beneficio:

```text
Loose Coupling
```

---

## Circuit Breaker

Implementado en:

```text
Integration Service
```

Protege:

```text
ERP

CRM

Inventory
```

Herramienta:

```text
Polly
```

---

## Exponential Backoff

Secuencia:

```text
1s
2s
4s
8s
16s
```

Objetivo:

```text
Transient Fault Handling
```

---

## Triggered Retry

```text
Main Queue
     |
 Failure
     |
DLQ
     |
Retry Function
     |
Retry Queue
     |
Integration Service
```

---

## Callback Pattern

```text
ERP
 |
Webhook
 |
Callback Function
 |
Order Service
```

---

## Spool Pattern

```text
Legacy System
       |
Blob Storage
       |
File Processing Function
       |
Integration Service
```

Containers:

```text
incoming

outgoing
```

---

# 17. Azure Functions

Las Functions actúan como adaptadores.

No implementan lógica de negocio.

---

## Projection Function

Trigger:

```text
Service Bus Topic
```

Responsabilidades:

```text
Update Read Models
```

---

## Callback Function

Trigger:

```text
HTTP Trigger
```

Responsabilidades:

```text
Receive Webhooks

Validate Requests

Forward Events
```

---

## Retry Function

Trigger:

```text
DLQ
```

Responsabilidades:

```text
Retry Processing
```

---

## File Processing Function

Trigger:

```text
Blob Storage
```

Responsabilidades:

```text
Process Integration Files
```

---

# 18. Azure Logic Apps

Utilizadas únicamente para procesos humanos.

---

## Error Notification Flow

```text
Integration Failure Event
        |
Service Bus
        |
Logic App
        |
Teams Notification
        |
Email Notification
```

---

## Escalation Flow

```text
Repeated Failures
        |
Logic App
        |
Operations Team
```

---

# 19. Observabilidad

## OpenTelemetry

Captura:

```text
Distributed Traces

Metrics

Logs
```

---

## Application Insights

Métricas Técnicas:

```text
Requests

Dependencies

Exceptions
```

---

## Azure Monitor

Responsabilidades:

```text
Central Monitoring

Alert Rules

Log Aggregation

Container Insights (AKS)
```

---

## Grafana

### API Dashboard

```text
Latency

Error Rate

Request Volume
```

---

### Messaging Dashboard

```text
Queue Depth

Retry Count

DLQ Count
```

---

### Integration Dashboard

```text
ERP Response Time

CRM Response Time

Inventory Response Time
```

---

# 20. DevOps

## Repositories

> Reemplazado por un monorepo (ver ADR-001). Se conserva la lista como referencia de componentes.

```text
frontend-angular

order-service

customer-service

query-service

integration-service

functions

infrastructure
```

---

## CI Pipeline

```text
Build

Unit Tests

Integration Tests

Static Analysis

Security Scan

Package Build

Docker Image Build

Push to Azure Container Registry
```

---

## CD Pipeline

```text
DEV

QA

STAGING

PRODUCTION
```

Cada entorno se despliega con `helm upgrade --install` sobre AKS.

---

# 21. Roadmap

## Sprint 1

- Foundation
- Azure DevOps
- Repository Setup

---

## Sprint 2

- Entra ID
- OAuth 2.0
- Angular Authentication

---

## Sprint 3

- Cosmos DB
- Order Service

---

## Sprint 4

- Customer Service
- Query Service

---

## Sprint 5

- AKS + ACR provisioning (Bicep en `infra/aks/`)
- Dockerfiles de los servicios
- Helm charts en `infra/helm/`
- Workload Identity + Key Vault CSI Driver
- Ingress + backend de APIM

---

## Sprint 6

- Service Bus
- Queue Pattern

---

## Sprint 7

- Integration Service
- ERP Mock

---

## Sprint 8

- Circuit Breaker
- Exponential Backoff

---

## Sprint 9

- Outbox Pattern
- Idempotency

---

## Sprint 10

- Callback Pattern

---

## Sprint 11

- Spool Pattern

---

## Sprint 12

- Logic Apps

---

## Sprint 13

- OpenTelemetry

---

## Sprint 14

- Grafana
- Azure Monitor

---

## Sprint 15

- Performance Testing
- Documentation
- Architecture Review

---

## After Sprint 15: first deployment (paused)

The 15 sprints are built and merged. Before Azure, the system was proven in Docker: CI/CD with GitHub Actions and GHCR (`docs/ci-cd.md`), and `docker-compose.yml` with the Cosmos and Service Bus emulators (`docs/docker.md`). A full run with a real Entra token was verified: create customer and order, outbox, topic forwarded to the queue, Integration Service, ERP mock, read from Query.

**Status: paused by decision.** The first Azure attempt failed for three reasons (a missing resource provider, four invented role GUIDs, and no regular Cosmos access in East US). The GUIDs are fixed and guarded by `RoleDefinitionTests`. The partial resources and the resource group were deleted, so nothing exists in Azure now.

Resume in this order, asking for approval before each step that changes Azure:

1. Create resource group `enterprise_integration_hub` in **East US 2** (East US has no regular Cosmos access for this subscription).
2. `what-if` of `infra/aks/main.bicep` with `environment=dev`, `namePrefix=hub`, `kubernetesNamespace=hub`, `nodeVmSize=Standard_D2ds_v4`, `nodeMinCount=1`, `nodeMaxCount=2` (quota is 4 regional vCPUs; re-check the VM size in East US 2) and `clusterAdminPrincipalId` set to your own object id.
3. Real deployment, only after the `what-if` result is approved.
4. Build and push the images to ACR, Helm install on AKS, APIM, smoke test and k6.
5. Then Logic Apps, monitoring (Azure Monitor and Grafana) and the Functions.

Known gaps: Azure Functions images are not built in CI or compose; images are not scanned; the Helm chart expects `<registry>/hub/<service>` while GHCR paths differ (`--set image.repository`); dead-letter replay (Triggered Retry) does not exist; no automated tests against the emulators; Aspire dashboard traces were never inspected.

---

# 22. Success Criteria

✅ OAuth 2.0 funcionando

✅ Angular autenticado mediante Entra ID

✅ APIs protegidas con APIM

✅ Secretos gestionados con Key Vault

✅ Microservicios desplegados en AKS

✅ Cosmos DB operativo

✅ Service Bus operativo

✅ Queue Pattern implementado

✅ Circuit Breaker implementado

✅ Exponential Backoff implementado

✅ Triggered Retry implementado

✅ Transactional Outbox implementado

✅ Idempotencia implementada

✅ Correlation IDs propagados

✅ Callback Pattern implementado

✅ Spool Pattern implementado

✅ Logic Apps operativas

✅ Observabilidad distribuida activa

✅ Dashboards funcionando

✅ CI/CD automatizado

✅ Arquitectura completamente documentada