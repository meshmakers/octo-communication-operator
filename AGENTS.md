# AGENTS.md

Instructions for coding agents in this repository. Detail lives in `docs/`; read the matching file before changing the code it covers.

## What this repo is

The **Octo Communication Operator** is a Kubernetes operator that manages mesh adapter deployments via the [KubeOps](https://github.com/buehler/dotnet-operator-sdk) framework. It watches `DeploymentSite` custom resources and, optionally, connects to the Communication Controller via SignalR to receive tenant lifecycle events and auto-create/auto-delete `DeploymentSite` CRs.

It supports two deployment modes:

- **Edge deployment**: the operator runs on a remote edge cluster. `DeploymentSite` CRs are managed manually (or by an external system); the operator only reconciles existing CRs into adapter deployments and services. When multiple operator instances share one edge cluster (one per target controller), each must set `OPERATOR__WATCHNAMESPACE` so they only reconcile CRs in their own namespace and don't race on each other's resources.
- **Central deployment**: the operator runs alongside the Communication Controller in the same cluster. With `OPERATOR__AUTOMANAGEDEPLOYMENTSITES=true` it connects to the Controller's `/operatorHub` SignalR hub and creates/deletes `DeploymentSite` CRs and broker secrets in response to `TenantCreated` / `TenantDeleted` events.

### Solution Layout

```
Octo.CommunicationOperator.sln
├── src/CommunicationOperator/                Operator host (ASP.NET Core, Microsoft.NET.Sdk.Web)
│   ├── Common/        DictionaryExtensions, OperatorLog (LoggerMessage source-gen)
│   ├── Controller/    HTTP controllers (DeploymentSite, Diagnostics)
│   ├── Entities/      V1DeploymentSiteEntity (CRD-mapped)
│   ├── Finalizer/     DeploymentSiteFinalizer
│   ├── Models/        Pool, K8Pool, PoolDescriptor (DTO-side models)
│   ├── Options/       OperatorOptions (configuration binding)
│   ├── Reconcilers/   WorkloadReconciler (Helm-based deploy for Adapters + Applications)
│   ├── Services/      DeploymentSiteManager, OperatorHubService, DeploymentSiteService, DiagnosticsService
│   ├── Webhooks/      DeploymentSiteValidator, DeploymentSiteMutator (admission webhooks)
│   └── scripts/       kind cluster bootstrap scripts
└── tests/CommunicationOperator.Tests/        Unit tests (TUnit + NSubstitute)
```

The CRD is shipped from the `octo-helm-core` repository (`octo-mesh-crds` chart), not from this repo. Generation of CRD YAMLs is documented in `README.md` ("Generate CRD and deployment files").


## Read before you change

<!-- >>> generated: routing -->
| When you change | Read first |
|---|---|
| `tests/**`, `azure-pipelines.yml`, `Directory.Build.props`, `global.json` | `docs/build-test-ci.md` |
| `src/CommunicationOperator/Options/**`, `src/CommunicationOperator/appsettings*.json` | `docs/configuration.md` |
| `tests/CommunicationOperator.Tests/E2E/**` | `docs/e2e-kind-tests.md` |
| `src/CommunicationOperator/Helm/**`, `src/CommunicationOperator/Reconcilers/WorkloadReconciler.cs`, `src/CommunicationOperator/Services/*KubernetesGateway.cs` | `docs/helm-field-ownership.md` |
| `src/CommunicationOperator/Controller/**`, `src/CommunicationOperator/Program.cs`, `src/CommunicationOperator/Services/*Diagnostics*.cs` | `docs/http-surface.md` |
| `src/CommunicationOperator/Services/**` | `docs/operator-hub.md` |
| `src/CommunicationOperator/Reconcilers/**`, `src/CommunicationOperator/Helm/**` | `docs/reconcilers.md` |
| `src/CommunicationOperator/Watching/**` | `docs/watch-fallback.md` |
| `src/CommunicationOperator/Webhooks/**`, `src/CommunicationOperator/Entities/**` | `docs/webhooks.md` |
| `src/CommunicationOperator/Reconcilers/**`, `src/CommunicationOperator/Diagnostics/**` | `docs/workload-lifecycle.md` |
<!-- <<< end generated: routing -->

Background, not path-triggered: `docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md` and `docs/E2E-SMOKE-TEST.md`.

## Build & test

```bash
# DebugL = local development with monorepo NuGet packages (see /CLAUDE.md for build configurations)
dotnet build Octo.CommunicationOperator.sln -c DebugL

# Canonical: same form the Azure Pipeline runs.
# The `--` separates SDK args from Microsoft.Testing.Platform args.
dotnet test --solution Octo.CommunicationOperator.sln -c DebugL -- --report-trx --report-trx-filename test-results.trx

# Quick form during development (no TRX, no build):
dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj -c DebugL --no-build

# Run a specific test class
dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj -c DebugL --no-build -- \
    --treenode-filter "/*/*/DeploymentSiteValidatorTests/*"
```


## Before you commit

1. `dotnet build Octo.CommunicationOperator.sln -c DebugL` succeeds with zero warnings (`TreatWarningsAsErrors=true`).
2. The test runner above completes with all tests passing.
3. Documentation (`README.md`, this `CLAUDE.md`, `docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md`) is updated for any change in behavior or structure.

Manual end-to-end validation of the central-operator path lives at
`docs/E2E-SMOKE-TEST.md`. It uses the `octo-tools` PowerShell modules
(`Install-OctoKubernetes`, `Start-Octo`) plus `start-operator.ps1` at the
repo root to bring up the full stack (Mongo, RabbitMQ, kind, all backend
services, operator) and triggers the lifecycle via `octo-cli`. Run it after
non-trivial changes in `OperatorHubService` or `DeploymentSiteManager`.

`start-operator.ps1` is intentionally **not** named `octo-start.ps1` — that
would cause `Start-Octo` to launch the operator automatically, which we want
to keep opt-in for now.


- `docs/E2E-SMOKE-TEST.md` — manual smoke-test runbook (see above).
- `docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md` — long-form design notes for application deployment management and version lifecycle (Helm-only deployment, `ManuallyDeployed` state).
- Monorepo root `CLAUDE.md` — global build configurations, multi-tenancy, naming conventions.
- `octo-communication-controller-services/CLAUDE.md` — counterpart on the controller side; the SignalR `/operatorHub` contract lives there.

## Rules

- `Nullable=enable`, `TreatWarningsAsErrors=true`, `LangVersion=latestmajor` (inherited from `Directory.Build.props`).
- `EnablePreviewFeatures=true` on both the operator project and the test project (KubeOps annotations).
- Target framework: `net10.0`.
- Three build configurations: `Debug`, `Release`, `DebugL` — DebugL pulls Octo NuGet packages from the monorepo's `../nuget/` cache. Both `CommunicationOperator.csproj` and `CommunicationOperator.Tests.csproj` declare all three configurations; the .sln maps each one straight through.
