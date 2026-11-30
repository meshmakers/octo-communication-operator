---
description: "Helm workload reconciliation: values layering, secret tiers, chart-version pinning, idempotent dispatch, stale-lock recovery."
applies_to: src/CommunicationOperator/Reconcilers/**, src/CommunicationOperator/Helm/**
---

# Workload Reconciliation - Design Notes

## Custom Resource: `DeploymentSite`

The operator's primary resource is `V1DeploymentSiteEntity` (group `octo-mesh.meshmakers.io`, version `v1alpha1`). The spec carries the tenant identity, controller endpoint, and broker connection parameters that adapter pods need.

## Reconciliation Flow

1. A `DeploymentSite` CR is created (manually, or via `OperatorHubService` when `AutoManagePools=true`).
2. The operator's pool service registers the pool with the Communication Controller via the `PoolHub` SignalR client.
3. The Controller fans out a `WorkloadDeployedAsync` event on `/operatorHub` for each Adapter and Application managed by the pool.
4. `WorkloadReconciler` materializes any secret-flagged values into an operator-owned `Secret`, registers the chart repository and runs `helm upgrade --install` per workload (see [Helm Workload Reconciliation](#helm-workload-reconciliation) below).
5. On pool deletion, the operator receives matching `WorkloadUndeployedAsync` events and runs `helm uninstall` for every release.

There is no longer a raw-K8s `AdapterReconciler` path; Adapters and Applications are deployed exclusively via Helm releases.



## Helm Workload Reconciliation

Workloads (Adapters + Applications) deployed to a Cloud pool are driven by
the `WorkloadReconciler` over the `helm` CLI.

**Layers:**
- `Helm/IHelmProcessInvoker` + `HelmProcessInvoker` — low-level
  `System.Diagnostics.Process` wrapper around the `helm` binary on PATH.
  Captures stdout / stderr, masks `--username` / `--password` values from
  the debug log line.
- `Helm/IHelmRunner` + `HelmRunner` — high-level operations:
  `EnsureRepoAsync` (idempotent `helm repo add --force-update` + `helm repo update`),
  `UpgradeInstallAsync` (with `-f`, `--set`, `--rollback-on-failure`),
  `UpgradeInstallDryRunAsync` (same args minus `--rollback-on-failure`, plus
  `--dry-run=server` — see [Pre-flight + Diagnostics](workload-lifecycle.md#pre-flight--diagnostics) below),
  `UninstallAsync` (uses `--ignore-not-found`). Non-zero exit codes become
  `HelmException` with full stderr.
  - **Empty / whitespace `version`**: `UpgradeInstallAsync` omits the `--version`
    argument entirely when the value is blank, so helm picks the newest tag in
    the configured repo. This is the contract for
    `System.Communication.MainLatest` on dev/test clusters — the blueprint
    seeds an empty `ChartVersion` and the CD pipeline writes a concrete
    `0.1.<yyMMDDxxx>` later. Pass a non-blank value to pin a specific chart.
  - `GetInstalledChartVersionAsync` (`helm list --filter ^{release}$ -o json`)
    reads the chart version of the release as it currently stands. Helm reports
    `{chartName}-{version}` and chart names routinely contain dashes
    (`octo-mesh-adapter`), so the version is split off against the known chart
    name and the method returns `null` — rather than a guess — when the prefix
    does not match. `helm list` rather than `helm history` on purpose: the
    newest history entry may be a failed or still-pending attempt, and the
    question here is what is *running*.

## Reconciliation Keeps the Installed Chart Version (AB#4955)

An empty `ChartVersion` means "newest in the repository", resolved by helm at
`helm upgrade` time. On a deploy a human triggered that is the request. But the
controller also re-dispatches stranded `Pending` workloads on every pool
re-registration (AB#4894) — which happens on operator restarts, blueprint
re-applies, CK-model updates and `EnableCommunication`. Resolving anew there
moved six prod-1 accounting workloads from chart 1.0.71 to 1.0.72 with nobody
deploying them, and the new version happened to carry a defect (AB#4951), which
is the only reason it was noticed.

`WorkloadDeployedDto.IsReconciliation` (SDK contract) marks a dispatch as
"restore what was supposed to be running" rather than a release decision.
`WorkloadReconciler.ResolveChartVersionAsync` decides accordingly:

| `IsReconciliation` | `ChartVersion` | Version used |
|---|---|---|
| false (user deploy) | empty | newest in the repository — unchanged, this is what `System.Communication.MainLatest` depends on |
| false | pinned | the pin |
| true | pinned | the pin (helm is not even asked) |
| true | empty | the version of the **installed release**, read back via `GetInstalledChartVersionAsync` |
| true | empty, nothing installed | newest — a reconcile for a release that was never installed is a first install |

The resolved version feeds both the `--dry-run=server` pre-flight and the real
install, so the pre-flight validates the chart that actually gets applied. The
lookup is best effort: a helm failure is logged and the deploy proceeds with the
workload's own (empty) version, because recovering the stranded workload matters
more than pinning it.

The flag is additive and defaults to false, so an operator that pre-dates it
behaves exactly as before, and a controller that pre-dates it never sets it.
That mixed-fleet window is why the controller still writes a warning event on
every unpinned re-dispatch.

Tests: `Reconcilers/WorkloadReconcilerTests/ReconcileChartVersionTests` (all six
rows of the table above plus the pre-flight pinning) and the
`GetInstalledChartVersionAsync` parsing cases in `Helm/HelmRunnerTests`.
- `Reconcilers/WorkloadContextValuesBuilder` — turns the operator's own
  `OperatorOptions` (cluster-internal Mongo/RabbitMQ/CrateDB hosts,
  reporting service URI, instance prefix, ingress defaults) plus
  workload identity from `WorkloadDeployedDto` (`tenantId`,
  `adapterRtId` from `WorkloadRtId`) into a `values-context.yaml` file.
  Every field is optional: only those that are set get projected, so an
  edge operator with an empty DTO context (which should not happen in
  production) passes no context layer at all. Secrets are deliberately
  **not** handled here — they flow through `WorkloadOverrideYamlBuilder`
  and the per-release secret.
- `Reconcilers/WorkloadOverrideYamlBuilder` — turns the structured
  `ValueOverride[]` from the controller into a `values-overrides.yaml`
  file. Secret-flagged entries become a `valueFrom: secretKeyRef`
  envelope pointing at the operator-owned `{release}-octo-secrets`
  Kubernetes Secret. Non-secret entries become literal values. Nested
  dotted paths (e.g. `oauth.clientSecret`) become nested maps.
- `Reconcilers/WorkloadReconciler` — the orchestrator:
  1. `ReconcileSecretAsync` materializes / refreshes / removes the
     operator-owned K8s Secret for the workload's secret values.
  2. `EnsureRepoAsync` registers the chart repository (alias derived
     stably from the URL via a short SHA-1 hash, so repeated calls are
     idempotent across operator pods).
  3. Writes up to three values files to a temp dir and passes them via
     `-f` in this order — Helm later-args win, so order = precedence:
     - `values-context.yaml` (operator-managed cluster defaults; lowest)
     - `values-base.yaml` (the workload's own `ValuesYaml` from the CK
        entity)
     - `values-overrides.yaml` (structured per-value overrides from the
        Studio form; highest)
  4. `helm upgrade --install {tenant}-{workload} {alias}/{chartName}`.
  5. Cleans up the temp directory.

  Release names: `{tenantId}-{workloadName}`, DNS-sanitised and truncated
  to Helm's 53-char limit.

  Before the override builder runs, the reconciler also calls
  `AppendClusterSecrets`. Three tiers:

  1. **`secrets.rabbitmq`** (from `BrokerPassword`) — injected
     **unconditionally** whenever `BrokerPassword` is set. RabbitMQ is
     the controller↔adapter command bus; every adapter needs it
     regardless of whether it also touches data stores. Lumping this
     into the cluster-secrets gate previously made pure edge adapters
     (Modbus / Loxone) fail the chart's mandatory `secrets.rabbitmq`
     check even though they have no business with Mongo or CrateDB.

  2. **`secrets.rootCa`** (from `RootCaCertificate`, AB#4417) — injected
     **unconditionally** whenever `RootCaCertificate` is set, same gate
     as `BrokerPassword`. On clusters whose ingress/controller endpoint
     uses a private CA (e.g. the local kind getting-started quickstart),
     the operator pod itself trusts the CA via the chart's
     `secrets.rootCa` value, but a workload with
     `ReceivesClusterSecrets=false` (e.g. the simulation adapter) still
     opens a TLS connection to the Communication Controller and needs
     the same trust anchor or the handshake fails and the workload never
     registers. Unlike every other entry here, this one is **not**
     secret-flagged (`IsSecret = false`) — the workload chart's own
     `secrets.rootCa` handling (`templates/secret.yaml` +
     `templates/deployment.yaml`, mirroring the operator chart's own
     trust-splice init container) `b64enc`s `.Values.secrets.rootCa`
     directly and requires a plain string; a `valueFrom.secretKeyRef` map
     there would break chart rendering. `RootCaCertificate` itself
     reaches the operator process the same way `BrokerPassword` does — a
     `secretKeyRef`-backed environment variable (`OPERATOR__ROOTCACERTIFICATE`)
     sourced from the operator chart's own `{fullname}-ca` Secret (the
     same Secret that already backs the operator's own trust-splice init
     container).

  3. **Data-store secrets** (`secrets.databaseUser`,
     `secrets.databaseAdmin`, `secrets.streamDataPassword` from
     `ClusterSecrets.*`) — only injected when the workload's
     `WorkloadDeployedDto.ReceivesClusterSecrets` flag is true (set by
     the controller from the Adapter CK entity's
     `ReceivesClusterSecrets` attribute). Pure edge adapters should
     leave this flag false; the chart's own `features.mongo` /
     `features.streamData` gates then skip emitting the matching env
     blocks entirely (see `octo-plug-modbus`, `octo-adapter-loxone`).

  Injected entries are prepended so any entity-supplied override on the
  same path still wins. Secret-flagged values then flow through the
  normal secret-flagged pipeline: materialised into
  `{release}-octo-secrets`, referenced from the chart via
  `valueFrom.secretKeyRef`. Each adapter chart's `secrets.*` block must
  accept both plaintext strings (legacy) and `valueFrom` maps for this
  contract to work; see `octo-mesh-adapter` / `octo-eda-adapter` chart
  `templates/_helpers.tpl` (`octo-mesh.secretEnv`). `secrets.rootCa` is
  the one exception: it is never secret-flagged, so it always renders as
  a plain literal in `values-overrides.yaml`.


## Idempotent Dispatch After a Controller Restart (AB#6471)

The controller re-dispatches every workload still `Pending` when a deployment site (re-)registers
(controller `ReconcilePendingWorkloadsAsync`, AB#4894), and it cannot know whether the operator is still
running the first dispatch, finished it with the report lost into a dead connection, or never got it.
SignalR client handlers run one after the other *per connection*, but a deploy that started on the old
connection keeps running after the reconnect while the new connection's handler starts the re-dispatch.
Before AB#6471 that produced, on test-2 (CD run 52427, 2026-10-10): a second helm revision per workload
(mrotest v39/v40, energytest v38/v39, ...) when the re-dispatch ran after the first finished, and a
`Error` report ("A deploy for release ... is already in progress") for a release helm had deployed when
it ran during the first.

`WorkloadReconciler.DeployAsync` is now single-flight and state-aware:

- It computes a **desired-state fingerprint** (`DesiredStateFingerprint`: truncated SHA-256 of the request DTO
  without `IsReconciliation`, plus the operator context layer). Secret values are hashed, never stored beside it.
- **Same release, same fingerprint already running** → the second request *joins* it and shares its outcome (success or
  the same exception). No second helm process, no "already in progress" error.
- **Same release, different fingerprint running** → waits for the running deploy, then deploys. Other releases are
  not serialised.
- Every successful `helm upgrade` stamps `--description octo-deploy:<fingerprint>` on the revision (visible in
  `helm history`; durable, so it survives an operator restart). A request with `IsReconciliation=true` whose
  release's newest revision is `deployed` **and** carries the same stamp does **not** run helm: it returns, and
  `OperatorHubService` reports success — the status follows the actual release. Anything else (no stamp from an older
  operator, other stamp, `failed`, history unreadable) deploys as before. A user-triggered deploy never skips.

Wire-compatible: no hub contract change. An older operator keeps the old behaviour; the controller side needs nothing.
Tests: `Reconcilers/WorkloadReconcilerTests/DuplicateDispatchTests`, `Helm/HelmRunnerTests` (`--description`, history parse).
Kind E2E (real helm, simulated controller restart with 6 workloads, one in flight, lost reports, user redeploy):
`E2E/ControllerRestartRedispatchKindE2ETests`, run with `OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind`
(`OCTO_OPERATOR_E2E_LEGACY=1` only prints the outcome — counter-check against a build without the fix).

## Stale Helm-Lock Recovery (AB#4894)

A helm process killed mid-upgrade — e.g. the operator pod replaced by a rollout while a deploy
was in flight — leaves the release's newest revision in a `pending-*` status. That lock blocks
every later install/upgrade/rollback with "another operation is in progress" and never clears
itself; the only remedy used to be a manual Undeploy→Deploy cycle (observed live on
prod-1/energyiq, 2026-08-26). Before the pre-flight, `WorkloadReconciler.DeployAsync` calls
`TryClearStaleHelmLockAsync`:

1. `IHelmRunner.GetLatestReleaseRevisionAsync` (`helm history {release} -o json --max 1`;
   `null` when the release does not exist).
2. Only when the newest revision `IsPending`: read the creation timestamp of the release
   secret `sh.helm.release.v1.{release}.v{rev}` via
   `IDeploymentSiteKubernetesGateway.GetSecretCreationTimestampAsync`.
3. Only when the secret is older than `WorkloadReconciler.StaleHelmLockThreshold` (default
   10 min — comfortably above helm's 5-min atomic timeout, so a live run on the outgoing pod
   of a rolling operator upgrade is never robbed of its lock): delete the secret and log a
   warning. Everything is best effort — any failure logs and lets the deploy proceed (and fail
   on the lock exactly as before).

Tests: `Reconcilers/WorkloadReconcilerTests/StaleHelmLockTests` (stale lock cleared before the
dry-run, fresh pending lock untouched, healthy release never inspected, history failure never
blocks the deploy) and the history/parse cases in `Helm/HelmRunnerTests`.
