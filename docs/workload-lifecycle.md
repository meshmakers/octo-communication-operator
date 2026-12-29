---
description: "Pre-flight and diagnostics, the live deploy watcher, cancellable deploy, the scale verb, adapter pools and secret tier."
applies_to: src/CommunicationOperator/Reconcilers/**, src/CommunicationOperator/Diagnostics/**
---

# Workload Lifecycle - Design Notes

## Pre-flight + Diagnostics

`helm upgrade --install --rollback-on-failure` collapses every failure into one
opaque stderr line — typically `Error: release X failed, and has been
uninstalled due to atomic being set: context deadline exceeded`. The
actual root cause (`ImagePullBackOff`, admission-webhook denial,
`CrashLoopBackOff`, missing secret, …) is observable on the cluster
while helm waits, but `--rollback-on-failure` rolls everything back before the
caller sees the failure. Two layers wrap the real install to surface
the actual reason:

1. **Pre-flight via `--dry-run=server`** (`UpgradeInstallDryRunAsync`,
   called before the real install in `WorkloadReconciler.DeployAsync`).
   Helm renders the manifests and checks them against the cluster; the check reads cluster
   state (API discovery, `lookup`, existing resources) and creates nothing. It does **not** submit
   `dryRun=All`, so admission webhooks, OpenAPI schema validation and write RBAC are not exercised;
   those fail on the real install, which `--rollback-on-failure` reverts. It catches template render
   errors and resources that exist but belong to another release in &lt;2s instead of letting the real install burn the
   full rollback-on-failure timeout. Throws `HelmException` with operation tag
   `upgrade --install --dry-run=server {release}` on failure; the real
   install is then skipped entirely. It runs with `-o json`: the rendered
   manifest and hooks it returns are what the workload allow-list checks
   before the real install (AB#10274 piece C, see
   [reconcilers.md](reconcilers.md#workload-allow-list-the-operators-second-gate)).

2. **Post-failure diagnostics** (`Diagnostics/IWorkloadDiagnosticsCollector`).
   When the real install throws `HelmException`, the reconciler calls
   `CollectAsync` (namespace, release and a lower time bound for events):
   - Lists pods labeled `app.kubernetes.io/instance={release}` and
     scrapes `ContainerStatuses[*]` / `InitContainerStatuses[*]` for
     non-benign `Waiting.Reason` (everything except `PodInitializing`
     / `ContainerCreating`) and non-zero `LastState.Terminated.ExitCode`.
   - Lists namespace events with `type=Warning` and keeps the ones
     whose `InvolvedObject.Name` starts with the release name (covers
     Deployment / ReplicaSet / Pod / Service / Ingress that helm names
     from the release).

   Both calls are wrapped individually — a failure in one (e.g. pods
   already gone because the rollback finished, or RBAC denial)
   doesn't suppress the other. Events outlive pods (default TTL 1h),
   so the post-failure path reliably catches `ImagePull` /
   `FailedScheduling` / `FailedMount` even when the rollback has wiped the
   pods. The diagnostic call itself is bounded by a 10s
   `CancellationTokenSource` so a stuck apiserver can't hang the
   failure path. When the collector returns a non-empty string the
   reconciler throws a new `HelmException` with stderr
   `{original-stderr}\n\nPod diagnostics:\n{collected}`. Empty result →
   original exception rethrown unchanged.

   The internal formatters `FormatPodStates` /
   `FormatWarningEvents` are exposed via `InternalsVisibleTo` so the
   tests don't have to mock the verbose `IKubernetes` /
   `ICoreV1Operations` surface — the thin glue methods
   `ListPodsAsync` / `ListWarningEventsAsync` are pass-throughs and
   exercised manually / via E2E.

**Hookup:** `OperatorHubService.WorkloadDeployedAsync` /
`WorkloadUndeployedAsync` invoke the reconciler. Reconciler exceptions
are logged but **not propagated** — same rule as for tenant lifecycle
callbacks, one bad workload must not crash the hub connection.

## Live Deploy Watcher

The pre-flight / post-failure pair above still leaves a 5-minute gap
between "something is wrong" and "user sees it": helm waits its full
`--timeout` (default 5 min) before the post-failure collector runs.
`Reconcilers/WorkloadDeployWatcher` closes that gap.

Started by `WorkloadReconciler.DeployAsync` right before the real
`helm upgrade --install --rollback-on-failure`, the watcher loop:

1. Sleeps `DefaultPollInterval` (3 s) — overridable per call so tests
   can drive the loop at millisecond speeds.
2. Calls `IWorkloadDiagnosticsCollector.CollectAsync` (same collector
   the post-failure path uses) with a 5 s `CollectTimeout`.
3. If the snapshot is non-empty AND different from the last one sent,
   pushes it through
   `IOperatorHubInvoker.ReportWorkloadDeploymentProgressAsync` →
   controller-side `OperatorHub.ReportWorkloadDeploymentProgressAsync`
   → `Set{Adapter,Application}DeploymentStateAsync(Pending, message)`.
   `DeploymentState` deliberately stays at `Pending` — helm may still
   recover (e.g. registry blip), so the terminal state machine remains
   owned by `ReportWorkloadDeploymentStatusAsync`.
4. Collector / hub exceptions are caught and logged at debug; the loop
   continues so a transient apiserver glitch can't silently disable
   feedback for the rest of the deploy.
5. Cancels and returns when its `CancellationToken` fires. The
   reconciler cancels + awaits the watcher in its `finally` before
   `OperatorHubService.WorkloadDeployedAsync` writes the terminal
   status — SignalR preserves message order on a single connection so
   the terminal write always arrives after the last progress write.

Backward compat: older controller builds reject the new hub method
with `HubException`. `OperatorHubService.ReportWorkloadDeploymentProgressAsync`
catches that, logs a single warning (`Interlocked.CompareExchange` on
`_progressUnsupportedLogged`) and degrades silently — every 3-second
tick would otherwise spam the log.

## Installed Chart Version in the Deploy Report (AB#10273)

After a successful `helm upgrade --install` the operator reads the chart version helm reports for the release
(`IWorkloadReconciler.GetInstalledChartVersionAsync` → `helm list`) and sends it with the terminal report
(`WorkloadDeploymentStatusDto.InstalledChartVersion`). For a workload with an empty `ChartVersion` ("the newest chart")
that is the only record of what was installed. The controller stores it as `DeployedChartVersion` (MethodOnly, System.
Communication 4.23) in the same update as the `Deployed` state, and MCP records it in the ActionRecord of a confirmed agent deploy.
Best effort and bounded: the lookup runs after the deploy's own error handling with a 30 s limit, so an empty,
unreadable, slow or canceled answer is reported as `null` and never turns a successful install into a failure report;
a failed deploy sends none and does not read it.

## Cancellable Deploy

`WorkloadReconciler._inFlightDeploys` (`ConcurrentDictionary<release,
CancellationTokenSource>`) tracks every running `DeployAsync`. The CTS
is linked to the incoming token, so upstream shutdown still cancels —
but it's also reachable from `UndeployAsync` via this dict.

`UndeployAsync` checks the dict first:
- If a deploy is in flight for the same release: cancel its CTS, wait
  `CancelGracePeriod` (2 s) for helm's `--rollback-on-failure` rollback to settle, then
  run `helm uninstall --ignore-not-found` as usual. The grace window
  matters because `helm uninstall` racing with the in-flight `--rollback-on-failure`
  rollback would either deadlock on the release lock or leave the
  release in a `failed` state that takes a second uninstall to clear.
- If no deploy is in flight: existing path unchanged.

Since AB#10423 the hub handlers put every command of a release into one ordered lane of the
workload queue ([operator-hub.md](operator-hub.md#hub-handlers-and-the-workload-queue)), so an
undeploy from the controller reaches `UndeployAsync` only after the deploy of the same release has
finished. The SignalR client ran the handlers one after the other before that too, so the cancel
path above serves direct callers of the reconciler; it is not reached from the hub.

Cancellation only works end-to-end because `HelmProcessInvoker.InvokeAsync`
explicitly `process.Kill(entireProcessTree: true)` on
`OperationCanceledException`. `WaitForExitAsync(ct)` alone throws but
leaves the helm process running, holding the release lock — kubectl
and registry-handshake helpers are forked as children, hence the
whole-tree kill.

A deploy for a release that is already in flight is joined or waited for
(single-flight, see [reconcilers.md](reconcilers.md)). The `_inFlightDeploys.TryAdd`
guard in `DeployCoreAsync` is only the backstop: if it is ever hit it throws
`InvalidOperationException` with an actionable message.

**Docker image** (`src/CommunicationOperator/Dockerfile`) downloads the
official `helm` binary tarball from `get.helm.sh` (CNAME for the helm
GitHub Releases) — the earlier apt-repo path was blocked from the CI agents. Version is pinned via the
`HELM_VERSION` build-arg (default `v4.2.4`; Helm 4 — the reconciler passes `--rollback-on-failure`, the Helm 4 replacement for `--atomic`); multi-arch builds work
because `TARGETARCH` is forwarded by Buildx. `HELM_CONFIG_HOME` /
`HELM_CACHE_HOME` / `HELM_DATA_HOME` are set under `/operator/` so the
non-root `operator-user` can write the repo cache.

**Internals visible to tests:** `InternalsVisibleTo` for the test
assembly was added so `WorkloadReconciler.ReleaseName` /
`SecretName` / `RepoAlias` (the deterministic helpers) can be asserted
directly.

**Shared k8s-name sanitiser** (`Common/K8sNaming`): both the workload reconciler and the
`DeploymentSiteManager` derive Kubernetes resource names and label values from the runtime ids
(`tenantId`, `deploymentSiteRtId`, `workloadRtId`), never from user-facing names. Display names can carry
whitespace or uppercase letters the apiserver rejects with a 422 (a site once named
`"Communication Pool"` produced a secret name with a space, which fails RFC 1123). `K8sNaming.DnsName`
returns a strict subdomain segment (lowercase, `[a-z0-9-]`, dashes collapsed, capped at 53 chars by
default for parity with Helm's release-name limit). `K8sNaming.LabelValue` keeps the laxer label
alphabet (also allows `_` and `.`, returns `"unknown"` for empty input, capped at 63).
`WorkloadReconciler.ReleaseName` / `SanitizeLabelValue` are thin delegates so both call sites stay in
lockstep. The operator-owned Secret (`{release}-octo-secrets`, or a random name for a workload with cluster secrets, see
[reconcilers.md](reconcilers.md#operator-secret-of-a-workload-with-cluster-secrets)) carries the labels `octo-mesh.meshmakers.io/tenant`,
`/deployment-site-rt-id`, `/workload-rt-id` and `/managed-by`, plus the annotation
`octo-mesh.meshmakers.io/workload-name` with the display name.

Tests:
- `Helm/HelmRunnerTests` — argument construction for repo-add (with /
  without auth), upgrade-install (files + `--set` escaping),
  upgrade-install dry-run (`--dry-run=server` present, `--rollback-on-failure`
  absent, operation tag flags pre-flight failures), uninstall;
  non-zero exit-code → `HelmException`.
- `Diagnostics/WorkloadDiagnosticsCollectorTests` — pure-formatter
  tests over `FormatPodStates` / `FormatWarningEvents`: ImagePullBackOff
  surfaced, benign waiting states (`ContainerCreating` /
  `PodInitializing`) suppressed, init-container failures tagged as
  `initContainer`, terminated exit codes reported, unrelated events
  excluded, duplicates deduplicated.
- `Reconcilers/WorkloadReconcilerTests/DeployAsyncTests` — secret
  materialization (create / replace / cleanup-on-empty), repo
  registration with optional auth, upgrade call with correct release /
  chart-ref / values-file count; dry-run runs **before** real install
  (`Received.InOrder`); dry-run failure skips real install entirely;
  real-install failure invokes diagnostics; collector output is merged
  into the rethrown `HelmException.StdErr`; empty diagnostics → original
  exception rethrown unchanged.
- `Reconcilers/WorkloadReconcilerTests/ReplicaCountPinTests` — the
  `--set replicaCount=<live>` rule, every branch.
- `Reconcilers/WorkloadReconcilerTests/UndeployAsyncTests` — `helm uninstall`
  invocation, secret-cleanup branches.
- `Reconcilers/WorkloadReconcilerTests/WorkloadOverrideYamlBuilderTests`
  — plain values, secret references, deep nesting, plaintext never
  appearing in the output for secret entries.
- `Reconcilers/WorkloadReconcilerTests/WorkloadContextValuesBuilderTests`
  — empty options → null, partial options → only set keys emitted, full
  options → complete YAML with cluster dependencies + ingress
  annotations. `DeployAsyncTests` also asserts file ordering (context →
  base → overrides) when operator context is set.


## Workload Scale Verb (On-Demand Lifecycle)

The controller's on-demand lifecycle (scale-to-zero for idle adapters) drives replica
changes through a dedicated hub callback instead of helm:

- `IOperatorHubCallbacks.ScaleWorkloadAsync(ScaleWorkloadDto)` →
  `OperatorHubService.ScaleWorkloadAsync` → `WorkloadReconciler.ScaleAsync` →
  `IDeploymentSiteKubernetesGateway.ScaleDeploymentsByInstanceAsync`. The gateway lists
  Deployments by the `app.kubernetes.io/instance={release}` label (never derives resource
  names — Application charts may render `{release}-{chart}`) and merge-patches
  `{"spec":{"replicas":N}}` on each. A plain Deployment patch, not the scale subresource,
  so it runs under the operator's existing `apps/deployments: ['*']` RBAC. No helm run,
  no release-history churn; a scale completes in ~2 s.
- The outcome is reported via `IOperatorHub.ReportWorkloadScaleStatusAsync`
  (`WorkloadScaleStatusDto`; `Success=false` when the release has no Deployments or a
  patch failed). The controller uses the ack to advance its lifecycle state machine
  (`Draining → Hibernated` on a scale-0 ack). Older controller builds reject the method —
  `OperatorHubService` logs one warning (`_scaleStatusUnsupportedLogged` latch, same
  pattern as the deploy-progress channel) and degrades silently.
- **Redeploy must not resurrect a hibernated workload:** when
  `WorkloadDeployedDto.Hibernated` is true, the deploy pins `--set replicaCount=0` (on both the
  dry-run pre-flight and the real install); `--set` beats every `-f` values layer. A deploy that is
  supposed to wake the workload goes through the controller's wake gate first, which clears the
  hibernated state before the deploy event is sent — and **wakes by scaling, not by deploying**
  (`EnsureWorkloadRunningAsync`: `Hibernated/Draining → Waking + scale-1`), which is why a deploy may
  safely decline to bring a workload back from 0.
- 🔴 **Patching `spec.replicas` outside helm is not free, and this is where the cost landed.** The
  chart renders that field, so Helm 4's server-side apply then contests it and **every scaled
  workload failed its next deploy** until the deploy pinned the replica count. The hibernation pin above is now one branch of
  that single rule — see
  [A Scaled Workload Fails Its Next Deploy](helm-field-ownership.md#a-scaled-workload-fails-its-next-deploy):
  a deploy pins the live replica count, so what the scale verb wrote survives the next deploy
  instead of breaking it.
- Reconciler/scale failures follow the existing rule: logged, reported in the ack, never
  propagated into the hub connection.

Tests: `Reconcilers/WorkloadReconcilerTests/ScaleAsyncTests`, the hibernation-pin cases in
`DeployAsyncTests`, `Reconcilers/WorkloadReconcilerTests/ReplicaCountPinTests` +
`E2E/ScaledWorkloadRedeployKindE2ETests` (the deploy that follows a scale), and
`Services/OperatorHubServiceTests/ScaleWorkloadTests`.

### Waking by request under Traefik (AB#10485)

A hibernated workload is woken by its first HTTP request through the HTTP activator (AB#4923): the
Ingress' `default-backend` points at the communication controller, which answers while the workload
has no ready endpoint and asks for the scale-1. With ingress-nginx that works as before. Under
Traefik it works only with `Operator:Ingress:OnDemand:ActivatorService` set
([configuration](configuration.md), `Ingress.OnDemand`): the deploy then pins every workload Ingress
to the class `octo-ondemand`, which Traefik serves through its ingress-nginx provider, with the
activator as `default-backend` and the cluster's timeouts (above the wake budget) and body size.
Because that provider honours every `nginx.ingress.kubernetes.io/*` annotation, an `octo-ondemand`
Ingress may carry only those four; any other annotation of that kind from a workload's values refuses
the deploy (`WorkloadOnDemandIngressException`, the running revision stays). Its paths
(`spec.rules[].http.paths[].backend.service.name`) may name only a Service the same release renders
in its manifest (not a hook's), never the activator Service, a platform Service or another release's;
a path without a Service name and rules or paths that are no list are refused too. A missing
`metadata.namespace` means the release namespace (the one helm installs into), on the Ingress and on
the Service alike: an `octo-ondemand` Ingress in another namespace is refused, and a path Service
counts only in the Ingress' namespace. Only an `apiVersion: v1`, `kind: Service` object counts as a
Service, and the one a path names must have a selector that carries `app.kubernetes.io/instance:
<release>` (so it cannot match pods of another release or of the platform in the shared site
namespace) and must not be of type `ExternalName`; every Service of the path's name and namespace is
judged. A release with an `octo-ondemand` Ingress may render no Service in a hook (a hook Service
replaces the manifest Service of its name), and its release name must have the form
`<tenant>-<24 hex digits>` (a name truncated to helm's limit is refused for the class). For **every**
release, with or without such an Ingress (AB#11451 comment 6805415, O10/O11): no `Endpoints` or
`EndpointSlice` object (manifest or hook, any apiVersion), as one labelled
`kubernetes.io/service-name: <another release's Service>` would add addresses to that Service; and no
map key `app.kubernetes.io/instance` anywhere in its objects (pod templates, Pods, selectors) whose
value has the form of a release name unless it is the release's own name or begins with it and `-`
(other values, such as a `fullnameOverride` or the platform's release names, pass). The operator's
ClusterRole/Role grants no right on `endpoints` or `discovery.k8s.io`, so the API server refuses such
objects from helm as well; this check does not depend on that. The chart's
ValidatingAdmissionPolicy refuses a path to the activator Service and to
`operator.ingress.onDemand.platformServices` server-side. Without the setting the
activator's annotation is left out under Traefik, a hibernated workload answers Traefik's 503 until
it is scaled up another way, and the operator logs a WARN at startup.

Tests: `Reconcilers/WorkloadOnDemandIngressTests` (abuse cases O1-O13 of AB#10485 and the path
backends O3, partly with the real helm binary), `Reconcilers/WorkloadReconcilerTests/OnDemandIngressReconcilerTests`
(through `DeployAsync`: a violating workload is refused before the operator Secret and `helm upgrade`,
including the namespace, Service type, selector, Endpoints and apiVersion cases O7-O9 of AB#11451
and the cross-release cases O10-O11 of AB#11451 comment 6805415; O12/O13 are in `WorkloadOnDemandIngressTests`;
`values-ondemand.yaml` is the last values file of every dry run, also after the MCP allow-list
re-pull, and of the install), `Services/IngressControllerStartupCheckTests`.

## Adapter Pools — Platform Namespace, Owner References, Secret Tier

An **adapter pool** (`WorkloadTypeDto.AdapterPool`) is one workload with a replica range whose
members are leased to tenants in the owning tenant's subtree, one work item per lease. It goes
through the same `DeployAsync` / `UndeployAsync` / `ScaleAsync` path as every other workload — the
1:1 workload ↔ helm release model is untouched, `MinReplicas`/`MaxReplicas` are a replica count on
one release, and the scale verb is the scaling mechanism. Three things are different.

⚠️ `MinReplicas` is the size a pool **starts** at, not the size a redeploy returns it to: a deploy
pins the live replica count, so a pool the lease scheduler grew stays grown. The
range is enforced on the scale path (controller-side), not by the deploy.

**1. Namespace.** `WorkloadReconciler.ResolveNamespace` sends a pool to `PlatformNamespace` and
everything else to `DeploymentSiteNamespace`. A pool member runs work for tenants other than the one that owns
it, so it deliberately does not sit among that tenant's own workloads — consumption is attributed to
the tenant whose work ran, not to the lender. Deploy, undeploy, scale, the per-release secret, the
stale-lock check and the diagnostics collector all use the resolved namespace.

🔴 **`PlatformNamespace` defaults to empty, which resolves to `DeploymentSiteNamespace`, and that is a
decision rather than a gap.** Kubernetes forbids cross-namespace owner references: a namespaced
dependent whose owner lives elsewhere is treated as having a *missing* owner and is **deleted** by
the garbage collector. The owner of a pool is the lending tenant's `DeploymentSite` CR, which
lives in `DeploymentSiteNamespace`. So the two namespaces have to be the same one for owner-reference garbage
collection to exist at all — and `DeploymentSiteNamespace` is already a platform namespace rather than a
tenant namespace, so the default satisfies both halves of the requirement. Configuring a distinct
platform namespace is supported and moves the release there, but the operator then refuses to write
the owner reference and logs why, once per deploy.

**2. Owner references.** For a pool, `DeployAsync` resolves an owner reference to the CR
`{tenantId}-{deploymentSiteRtId}` (`DeploymentSiteManager.GetCrName`, shared so both call sites cannot
drift) and puts it on the operator-owned Secret of the release and — **after** the real
install, because helm creates them — on the release's Deployments. Deleting the tenant deletes the
CR and Kubernetes takes the pool with it, which is the safety net behind the controller's undeploy
cascade for the cases where that cascade cannot run. Every step is best effort: a missing CR, a
failed lookup or a failed patch logs and lets the deploy finish. `Controller = false` (helm manages
these objects; claiming controller ownership would make the operator their single controlling owner)
and `BlockOwnerDeletion = false` (that needs `update` on the owner's finalizers subresource and turns
a tenant delete into a wait on every dependent).

**3. Secret tier.** `AppendClusterSecrets` forces `receivesClusterSecrets` to false for a pool,
whatever the DTO says. The values that carry no tenant authority still apply: `secrets.rabbitmq` (the
controller command bus), `secrets.rootCa` (the TLS trust anchor) and the chart-gated licence and token
values. The data-store credentials (`secrets.databaseUser`, `secrets.databaseAdmin`,
`secrets.streamDataPassword`) and the SECRET attribute key ring never do: one shared user and one
key ring with every tenant's data behind them, handed to a process whose whole purpose is to be granted
one tenant at a time by a lease. The controller refuses the same thing independently when it builds the
DTO; two gates, one on each side of the wire, because either alone is one edit away from silence.
Details of every gate: [reconcilers.md](reconcilers.md#helm-workload-reconciliation).

**RBAC.** The operator's Role/ClusterRole lives in `octo-helm-core`
(`src/octo-mesh-communication-operator/templates/operator-role.yaml`), not in this repo. With
`rbac.scope: cluster` (the default binding shape) nothing has to change — the ClusterRole already
covers secrets and deployments in every namespace. With `rbac.scope: namespace` the Role is bound in
the release namespace only, so a **distinct** platform namespace needs its own Role + RoleBinding
there. Its subject is the operator's own ServiceAccount (named like the operator, default
`communication-operator`) in the operator's namespace, never `default`. The pre-flight issues no
write requests, so a missing write grant surfaces during the real install, which
`--rollback-on-failure` reverts.

Tests: `Reconcilers/WorkloadReconcilerTests/PlatformNamespaceTests` (routing, plus the
tenant-workload cases that pin the one-namespace assumption as *unchanged* for Adapter and
Application), `…/DeploymentSiteOwnerReferenceTests` (lookup, stamping order, the cross-namespace refusal,
every best-effort path), the pool cases in `…/AppendClusterSecretsTests`, and the kind end-to-end
suites in [e2e-kind-tests.md](e2e-kind-tests.md).
