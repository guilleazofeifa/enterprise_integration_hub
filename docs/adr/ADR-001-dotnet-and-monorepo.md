# ADR-001: .NET 10 and monorepo

## Status
Accepted

## Context
PLAN.md names .NET 11 in the summary and .NET 8 in the tech stack. Section 20 lists 7 separate repositories.

## Decision
- Target .NET 10 (`net10.0`) for all projects.
- Use a single monorepo with `/src`, `/infra`, `/pipelines`, `/docs` and `/tests`. CI uses path filters per component.

## Consequences
- ~~Service Fabric support for .NET 10 must be verified in Sprint 5.~~ Superseded by ADR-002: services run in containers on AKS, so .NET 10 has no platform constraint.
- Cross-service changes are atomic in one PR.
