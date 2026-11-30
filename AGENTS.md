# AGENTS.md

Instructions for coding agents in this repository. Detail lives in `docs/`; read the matching file before changing the code it covers.

## What this repo is

A Kubernetes operator (KubeOps, .NET 10) that reconciles `DeploymentSite` custom resources into Helm
releases for mesh Adapters and Applications and talks to the Communication Controller over the SignalR
`/operatorHub`.

- The CRD ships from `octo-helm-core` (`octo-mesh-crds` chart). Do not add or edit CRD YAML here;
  regenerate with the command in `README.md` -> "Generate CRD and deployment files".
- `V1DeploymentSiteEntity`, group `octo-mesh.meshmakers.io`, version `v1`. The spec carries `TenantId`
  and `DeploymentSiteRtId`; everything else comes from `OperatorOptions`.
- There is no raw-Kubernetes adapter reconciler. Every Adapter and Application is deployed as a Helm release
  by `WorkloadReconciler`.
- Central mode (`OPERATOR__AUTOMANAGEDEPLOYMENTSITES=true`) auto-creates and deletes the CRs and the broker
  secrets; edge mode (`false`) does not, and several edge operators on one cluster each set
  `OPERATOR__WATCHNAMESPACE`. `OPERATOR__COMMUNICATIONCONTROLLERURI` is required in **both** modes: the
  SignalR connection is not gated on `AutoManageDeploymentSites`, only the CR side effect is.

```
src/CommunicationOperator/   operator host (ASP.NET Core)
  Controller/  Entities/  Finalizer/  Webhooks/     the CR, its reconcile callback, finalizer, admission
  Reconcilers/  Helm/  Diagnostics/  Watching/      Helm deploy, field-ownership, pre-flight, watch fallback
  Services/                                         hub connection, CR/secret manager, cluster gateway
  Options/  Models/  Common/                        OperatorOptions and shared helpers
tests/CommunicationOperator.Tests/                  TUnit + NSubstitute, mirrors src/
```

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

Background, not path-triggered: `docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md` (CK model and deploy contract) and
`docs/E2E-SMOKE-TEST.md` (the manual runbook; "Before you commit" says when to run it). The `/operatorHub`
contract itself lives in `octo-communication-controller-services/AGENTS.md`.

## Build & test

```bash
# DebugL = local development against the monorepo NuGet cache at ../nuget/
dotnet build Octo.CommunicationOperator.sln -c DebugL

# Canonical: the same form the pipeline runs. The `--` separates SDK arguments from
# Microsoft.Testing.Platform arguments.
dotnet test --solution Octo.CommunicationOperator.sln -c DebugL -- --report-trx --report-trx-filename test-results.trx

# Quick form during development (no TRX, no build):
dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj -c DebugL --no-build

# One test class
dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj -c DebugL --no-build -- \
    --treenode-filter "/*/*/DeploymentSiteValidatorTests/*"
```

`dotnet test` runs through Microsoft.Testing.Platform (`global.json` sets
`"test": { "runner": "Microsoft.Testing.Platform" }`; the VSTest path is rejected on the .NET 10 SDK).
When you edit a command, pass the project or solution as a flag (`--project` / `--solution`, a positional
argument is rejected) and put reporter and filter arguments after `--`.

## Before you commit

1. `dotnet build Octo.CommunicationOperator.sln -c DebugL` succeeds with zero warnings
   (`TreatWarningsAsErrors=true`).
2. The canonical test run reports 0 failed.
3. Update the docs the change touches:
   - a configuration key: the table in `README.md` and `docs/configuration.md`
   - reconciler or Helm behaviour: `docs/reconcilers.md`, `docs/workload-lifecycle.md`
   - hub, registration or token behaviour: `docs/operator-hub.md`
   - `OperatorHubService` or `DeploymentSiteManager`: also run `docs/E2E-SMOKE-TEST.md`
4. If you touched `AGENTS.md` or a file in `docs/`: `Test-OctoAgentDocs -Fix` reports 0 errors. It rewrites
   the generated routing table, so run it before you stage, not after.

## Rules

- **Do not add `[Authorize]` or `[ApiVersion]`; gate new HTTP endpoints by remote address.** `Program.cs`
  registers no authentication scheme and no API-versioning services, so `[Authorize]` does not protect an
  endpoint, it makes every request fail with `InvalidOperationException: No authenticationScheme was
  specified`. Copy the loopback check of `DiagnosticsController` (unmap IPv4-mapped IPv6, treat a missing
  remote address as not loopback). Behind it: `Program.cs:105-108` (no `AddAuthentication`),
  `Controller/DiagnosticsController.cs:83`, `DiagnosticsControllerTests.cs:86`. Exception: a change that
  also brings an authority, an OIDC client and a bearer scheme.
- **Patch objects that Helm also manages only through `IDeploymentSiteKubernetesGateway`, and name the field
  manager.** An unnamed write is recorded as manager `unknown`: Helm's next server-side apply then reports a
  conflict on a field the operator itself wrote, and the diagnosis blames a person who never touched it.
  Behind it: `Services/DeploymentSiteKubernetesGateway.cs:70` (`FieldManagerName`), `:90`,
  `ScaledWorkloadRedeployKindE2ETests.cs:288`. Exception: reads, and writes to fields no chart renders
  (the owner-reference patch at `:172`, `metadata.ownerReferences` only).
- **Never let an exception escape a SignalR hub callback.** Log it and report it in the acknowledgement; one
  bad event must not drop the connection that carries every other deployment site. Behind it:
  `Services/OperatorHubService.cs:510`, `:559`, `WorkloadDeployedAsyncTests.cs:74`,
  `DeploymentSiteDeployedAsyncTests.cs:41`. Exception: none; `UnRegisterDeploymentSiteAsync` is a soft
  failure for the same reason.
- **An adapter pool never receives the shared data-store credentials or the SECRET key ring**, whatever the
  workload entity says. A pool member runs work for tenants other than its owner, and a standing credential
  to all of them defeats the per-tenant lease. The controller refuses the same on its side; keep both gates.
  Behind it: `Reconcilers/WorkloadReconciler.cs:1034`, `AppendClusterSecretsTests.cs:210`. Exception: none
  until a per-tenant CrateDB user exists.
