---
description: "Microsoft.Testing.Platform notes, the CI pipeline shape, TUnit and NSubstitute conventions, current test coverage."
applies_to: tests/**, azure-pipelines.yml, Directory.Build.props, global.json
---

# Build, Test and CI

## .NET 10 / Microsoft.Testing.Platform notes

Under .NET 10 SDK the legacy VSTest path is rejected (`error: Testing with VSTest target is no longer supported`). Two pieces opt this repo into the new MTP-driven `dotnet test`:

1. **`global.json`** at the repo root sets `"test": { "runner": "Microsoft.Testing.Platform" }`. Without this, `dotnet test` errors out.
2. The test csproj references `Microsoft.Testing.Extensions.TrxReport` so that `-- --report-trx --report-trx-filename ...` produces a TRX file the Azure Pipeline can publish.

Argument shape under MTP:
- The project/solution is **required** as a flag: `--project <csproj>` or `--solution <sln>`. Passing it as a positional argument is rejected (`error: Specifying a project for "dotnet test" should be done via "--project"`).
- Reporter and filter args belong **after `--`** (they're forwarded to the test executable, not the SDK).

## CI Pipeline

`devops-build/azure-pipelines.yml` builds, tests, builds the Docker image, and publishes artifacts. The structure mirrors `octo-communication-controller-services` — explicit `Restore` → `Build` → `Test` so that `OctoNugetPrivateServer` is forwarded to MSBuild on every step:

```yaml
# Purges only the private feed's NuGet HTTP cache so floating 0.1.* ranges see fresh
# packages; nuget.org stays cached. Replaced `--force` + `noCache: true` (AB#5720).
- template: templates/steps/purge-private-nuget-http-cache.yml@pipelineTemplates
- task: DotNetCoreCLI@2
  inputs:
    command: 'restore'
    projects: '$(solutionFile)'
    restoreArguments: '/p:OctoNugetPrivateServer=$(nugetPrivateServer)'
- task: DotNetCoreCLI@2
  inputs:
    command: 'build'
    projects: '$(solutionFile)'
    arguments: '--no-restore --configuration $(buildConfiguration) /p:OctoNugetPrivateServer=$(nugetPrivateServer)'
- task: DotNetCoreCLI@2
  displayName: 'Test'
  inputs:
    command: 'custom'
    custom: 'test'
    arguments: '--solution $(solutionFile) --no-build --configuration $(buildConfiguration) -p:OctoNugetPrivateServer=$(nugetPrivateServer) -- --report-trx --report-trx-filename test-results.trx'
- task: PublishTestResults@2
  condition: succeededOrFailed()
  inputs:
    testResultsFormat: 'VSTest'
    testResultsFiles: '**/TestResults/test-results.trx'
```

Two reasons for this exact shape:

1. **`OctoNugetPrivateServer` must be passed to every MSBuild invocation.** `Directory.Build.props` reads it to choose `OctoVersion` (`0.1.*` from the private feed when set; otherwise there is no fallback since AB#6297 and the build fails fast with `OCTO0001` unless the pipeline sets `OctoVersion`) and `RestoreSources`. If only the restore step gets it but the build/test step doesn't, MSBuild re-evaluates and falls back to nuget.org, dragging in stale transitive packages (this is how RestSharp 110.2.0 — `GHSA-4rr6-2v9v-wcpc` — slipped in earlier and tripped `NU1902` under `TreatWarningsAsErrors`).
2. **`command: 'custom'` + `--solution`** instead of `command: 'test'` + `projects: ...`. The standard form passes the project glob as positional args, which Microsoft.Testing.Platform rejects on .NET 10 SDK. `--solution` enumerates every test project in the .sln, so adding a new test project to the .sln is the only step needed to wire it into CI.


## Testing Conventions

- **Framework**: TUnit (sibling repos use `[Test]` attribute and `Assert.That(...).IsXxx(...)` fluent API). NSubstitute for mocking.
- **Project layout**: tests mirror the source folder structure (`Webhooks/`, `Services/`, `Common/`, `Finalizer/`).
- **Namespaces**: `Meshmakers.Octo.Communication.Operator.Tests.<Area>`.
- **Async exceptions on substitutes**: use `ThrowsAsync(...)` (not `Throws(...)`) for `Task`-returning members — `NS5003` is enforced as an error.
- **Disposable systems-under-test**: TUnit emits `TUnit0023` if an `IDisposable` field is not disposed. Implement `IDisposable` on the test class and dispose in `Dispose()`.
- **`OperatorOptions` injection in tests**: use `Microsoft.Extensions.Options.Options.Create(new OperatorOptions { ... })`. Fully qualify because the test file's `using Meshmakers.Octo.Communication.Operator.Options;` shadows `Options.Create`.
- **CA2252 (preview features)**: the test project sets `<EnablePreviewFeatures>true</EnablePreviewFeatures>` because KubeOps APIs are tagged `[RequiresPreviewFeatures]`. New test projects must do the same.

## Current unit-test coverage

Pure-logic + callback surfaces:

- `Common/DictionaryExtensionsTests` — label-selector formatting.
- `Webhooks/DeploymentSiteValidatorTests` — pool-rtId 24-char-hex
  rule (empty, too-short, uppercase, non-hex char), poolName is
  optional, same rules enforced on update.
- `Webhooks/DeploymentSiteMutatorTests` — no-op invariant.
- `Finalizer/DeploymentSiteFinalizerTests` — success result + entity passthrough.
- `Controller/DeploymentSiteControllerTests` — `ReconcileAsync` happy/failure paths and `DeletedAsync` no-status-update contract. The delete callback must not call `IKubernetesClient.UpdateStatusAsync` because the CR is already gone when KubeOps invokes it; a status-update there 404s and makes KubeOps retry the delete reconcile indefinitely.
- `Watching/WatchFallbackKubernetesClientTests` — watch fallback to classic list+watch against a fake API server that refuses unversioned watches (AB#6898).
- `Services/OperatorHubServiceTests` — `TenantCreatedAsync` / `TenantDeletedAsync` delegate to `IDeploymentSiteManager` and swallow exceptions.

Reconcilers + Kubernetes resource managers (mocked at the abstraction boundary, not against the k8s SDK):

- `Reconcilers/WorkloadReconcilerTests/` — see the [Helm Workload Reconciliation](reconcilers.md#helm-workload-reconciliation) section above for the test layout (deploy + undeploy + override-yaml builder).
- `Services/DeploymentSiteManagerTests/` — auto-create/delete CR + broker secret, idempotency (no-op when already present), CR/Secret content. Mocks `IDeploymentSiteKubernetesGateway` (see below).
- `Services/OperatorHubServiceTests/ExecuteAsyncTests` — early-return paths (AutoManagePools off, controller URI missing), client creation, on-connect registration + per-tenant pool creation, clean shutdown via `IHostedService.StopAsync`. Mocks `IOperatorHubClientFactory` to substitute the SignalR client (see below).


## Not yet covered

- `DeploymentSiteKubernetesGateway` itself — would need either an integration test against a real (or fake) k8s API or low-level `IKubernetes` mocking. Treated as a thin pass-through layer; covered indirectly by E2E tests.
- The `AuthenticatorClient` token round trip itself (`Services/OperatorAccessTokenServiceTests` mocks `IAuthenticatorClient`). The grant, the `acr_values` injection and the discovery cache are the SDK's, tested in `octo-sdk`'s `Authentication/AuthenticatorClientTests`.
