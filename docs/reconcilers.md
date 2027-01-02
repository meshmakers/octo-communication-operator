---
description: "Helm workload reconciliation: values layering, secret tiers, chart-version pinning, idempotent dispatch, stale-lock recovery."
applies_to: src/CommunicationOperator/Reconcilers/**, src/CommunicationOperator/Helm/**
---

# Workload Reconciliation - Design Notes

## Custom Resource: `DeploymentSite`

The operator's primary resource is `V1DeploymentSiteEntity` (group `octo-mesh.meshmakers.io`, version `v1`). The spec carries only `TenantId` and `DeploymentSiteRtId`; everything else the workloads need comes from `OperatorOptions`.

## Reconciliation Flow

1. A `DeploymentSite` CR is created (manually, or via `OperatorHubService` when `AutoManageDeploymentSites=true`).
2. `DeploymentSiteService` registers the deployment site with the Communication Controller over the `/operatorHub` SignalR client (`IOperatorHubInvoker.RegisterDeploymentSiteAsync`).
3. The Controller fans out a `WorkloadDeployedAsync` event on `/operatorHub` for each Adapter and Application managed by the deployment site.
4. `WorkloadReconciler` checks the workload against the workload allow-list, registers the chart repository, renders the release with a server-side dry run, checks the rendered manifest, materializes any secret-flagged values into an operator-owned `Secret` and runs `helm upgrade --install` per workload (see [Helm Workload Reconciliation](#helm-workload-reconciliation) and [Workload Allow-List](#workload-allow-list-the-operators-second-gate) below).
5. On deployment-site deletion, the operator receives matching `WorkloadUndeployedAsync` events and runs `helm uninstall` for every release.

There is no longer a raw-K8s `AdapterReconciler` path; Adapters and Applications are deployed exclusively via Helm releases.



## Helm Workload Reconciliation

Workloads (Adapters + Applications) deployed to a Cloud deployment site are driven by
the `WorkloadReconciler` over the `helm` CLI.

**Layers:**
- `Helm/IHelmProcessInvoker` + `HelmProcessInvoker` — low-level
  `System.Diagnostics.Process` wrapper around the `helm` binary on PATH.
  Captures stdout / stderr, masks `--username` / `--password` values from
  the debug log line.
- `Helm/IHelmRunner` + `HelmRunner` — high-level operations:
  `EnsureRepoAsync` (idempotent `helm repo add --force-update` + `helm repo update`),
  `PullAsync` (`helm pull` into the deploy's temp directory; every later step of the deploy uses this archive),
  `ShowCrdsAsync` (`helm show crds`: the `crds/` files of the chart and its sub-charts),
  `UpgradeInstallAsync` (with `-f`, `--set`, `--rollback-on-failure`),
  `UpgradeInstallDryRunAsync` (same args minus `--rollback-on-failure`, plus
  `--dry-run=server` — see [Pre-flight + Diagnostics](workload-lifecycle.md#pre-flight--diagnostics)),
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

- `Reconcilers/WorkloadContextValuesBuilder` — turns the operator's own
  `OperatorOptions` (cluster-internal Mongo/RabbitMQ/CrateDB hosts,
  reporting service URI, LLM gateway URL, auth URI and extra issuers, image registry, instance
  prefix, Dash0 context, ingress defaults) plus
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
  envelope pointing at the operator-owned Kubernetes Secret
  (`{release}-octo-secrets`, or a random name for a workload with cluster secrets, see
  [Operator Secret of a Workload with Cluster Secrets](#operator-secret-of-a-workload-with-cluster-secrets)).
  Non-secret entries become literal values. Nested
  dotted paths (e.g. `oauth.clientSecret`) become nested maps.
- `Reconcilers/WorkloadReconciler` — the orchestrator:
  1. Checks the Helm repository URL against the workload allow-list
     (AB#10274 piece C, see below) before anything else of the workload
     reaches the cluster. Then, for a workload that gets cluster secrets, the value keys of its own
     `ValuesYaml` and ValueOverrides against `WorkloadTenantValueKeys` (see
     [Value Keys of a Workload with Cluster Secrets](#value-keys-of-a-workload-with-cluster-secrets)).
  2. `EnsureRepoAsync` registers the chart repository (alias derived
     stably from the URL via a short SHA-1 hash, so repeated calls are
     idempotent across operator pods).
  3. Writes up to four values files to a temp dir and passes them via
     `-f` in this order — Helm later-args win, so order = precedence:
     - `values-context.yaml` (operator-managed cluster defaults; lowest)
     - `values-base.yaml` (the workload's own `ValuesYaml` from the CK
        entity)
     - `values-overrides.yaml` (structured per-value overrides from the
        Studio form)
     - `values-ondemand.yaml` (AB#10485, only under Traefik with
        `Ingress.OnDemand.ActivatorService` set and a chart with an `ingress`
        section; highest): `ingress.className: octo-ondemand`, the four pinned
        activator annotations, and `null` for every other guarded annotation
        the chart's own `values.yaml` (`helm show values` of the pulled
        archive) sets. Written again whenever the archive changes.
        `WorkloadOnDemandIngress.Violations` then judges the dry-run manifest
        and refuses what the pin cannot remove, and every path backend that
        names the activator or no `v1` Service of the release's own manifest
        in the Ingress' namespace (a missing namespace is the release
        namespace; an Ingress in another namespace is refused), or a Service
        without a selector, without `app.kubernetes.io/instance: <release>`
        in its selector, or of type `ExternalName`; a release with an
        `octo-ondemand` Ingress renders no Service in a hook and has a
        release name of the form `<tenant>-<24 hex>`. Every release renders
        no `Endpoints`/`EndpointSlice` and no release-shaped
        `app.kubernetes.io/instance` value of another release (see
        [configuration](configuration.md), `Ingress.OnDemand`).
     - `values-traefik-body-size.yaml` (AB#10485, Tyr's F1; only under
        Traefik without `Ingress.OnDemand.ActivatorService` and a chart with an
        `ingress` section; highest): pins
        `traefik.ingress.kubernetes.io/router.middlewares` to
        `<namespace>-<release>-body-size@kubernetescrd`, so no workload layer
        can drop or replace it. `WorkloadTraefikBodyLimit.Violations` then
        refuses every Ingress of the dry run (manifest and hooks) that does not
        list that reference or does not use the cluster's `Ingress.ClassName`,
        every Traefik `IngressRoute` route without the Middleware, every
        other rendered Traefik object (`traefik.io` or `traefik.containo.us`:
        `IngressRouteTCP`/`IngressRouteUDP`, any Middleware - named
        `*-body-size` or not -, `TLSOption`, `ServersTransport`,
        `TraefikService`), any Gateway API route, and every Ingress while
        `Ingress.ClassName` is empty. After every check, and before the
        operator Secret and `helm upgrade`, the operator applies the Middleware
        `<release>-body-size` (`traefik.io/v1alpha1`, server-side apply:
        `buffering.maxRequestBodyBytes` = `Ingress.BodySize`, default `25m`,
        `memRequestBodyBytes` = `min(Ingress.MemRequestBodySize, limit)`, default
        `1m`, `disableResponseBuffer: true`, annotation `kubernetes.io/ingress.class`
        = the cluster class), so it exists before the Ingress that references
        it. A refused write (no CRD, no RBAC on `middlewares.traefik.io`; a 403 names
        the namespace and the chart value `operator.ingress.middlewareNamespaces`) fails
        the deploy; undeploy deletes the Middleware after `helm uninstall`.
  4. `helm pull` downloads the chart once; then
     `helm upgrade --install --dry-run=server -o json` on that archive and the
     checks of the rendered manifest, the hooks and the `crds/` files (see below).
  5. `ReconcileSecretAsync` materializes / refreshes / removes the
     operator-owned K8s Secret for the workload's secret values - only
     after the check, so a refused deploy writes nothing. The values files
     only name the Secret, and the dry run does not need it to exist.
  6. `helm upgrade --install {release} {downloaded archive}`.
  7. Cleans up the temp directory.

  Release names: `{tenantId}-{workloadRtId}` (`WorkloadReconciler.ReleaseName`), DNS-sanitised and
  truncated to Helm's 53-char limit. The runtime id, not the display name, so renaming a workload in the
  UI does not orphan its release.

  Before the override builder runs, the reconciler also calls `AppendClusterSecrets`. Each value has
  its own gate; which one decides what a workload can read:

  1. **By chart name: `secrets.rabbitmq`** (from `BrokerPassword`), for the charts named in
     `WorkloadReconciler.ChartsReadingBrokerPassword`, whatever `ReceivesClusterSecrets` says. RabbitMQ is the
     controller-to-adapter command bus; pure edge adapters (Modbus, Loxone) need it too. It is one password for the
     whole installation, so a chart that does not read it gets nothing. A chart that starts to read it is added to
     the list in the same change; without the entry its render fails on the mandatory `secrets.rabbitmq` check.

  2. **Always, when the option is set: `secrets.rootCa`** (from `RootCaCertificate`). On a cluster with a
     private CA every workload that opens TLS to the Communication Controller needs the same trust
     anchor, `ReceivesClusterSecrets` or not, or the handshake fails and the workload never registers.
     Unlike every other entry this one is **not** secret-flagged (`IsSecret = false`): the workload
     chart `b64enc`s `.Values.secrets.rootCa` directly and requires a plain string, so a
     `valueFrom.secretKeyRef` map there breaks chart rendering. `RootCaCertificate` reaches the operator
     process as the `secretKeyRef`-backed variable `OPERATOR__ROOTCACERTIFICATE`, sourced from the
     operator chart's own `{fullname}-ca` Secret.

  3. **By chart name: `secrets.ironOcrLicenseKey`** (from `IronOcrLicenseKey`) and
     **`secrets.dash0WebAuthToken`** (from `Dash0WebAuthToken`). Injected only for the charts named in
     `WorkloadReconciler.ChartsReadingIronOcrLicense` and `ChartsReadingDash0WebAuthToken`. A chart
     missing from its list gets nothing and Helm ignores the gap silently, so a new OCR-capable chart
     or a new browser frontend is added to the list in the same change that adds the value to the
     chart's `secrets` block. The non-secret Dash0 context (endpoint, dataset, environment) goes to every
     workload through `WorkloadContextValuesBuilder`; keep it and the token list in step, or an app
     gets an endpoint and no token and reads as "Dash0 is off here".

  4. **By opt-in: the data-store credentials** (`secrets.databaseUser`, `secrets.databaseAdmin`,
     `secrets.streamDataPassword` from `ClusterSecrets.*`) and the **SECRET attribute key ring**
     (`secrets.secretEncryption.keys.<kid>`, `.activeKeyId`, `.legacyV1Key`). Only when
     `WorkloadDeployedDto.ReceivesClusterSecrets` is true (set by the controller from the Adapter CK
     entity), and **never for an adapter pool** whatever the entity says: these are the cluster's
     shared credentials, and a pool member runs work for tenants other than its owner. Pure edge
     adapters leave the flag false; the chart's `features.mongo` / `features.streamData` gates then skip
     the matching env blocks. The key ring is emitted in ordinal key-id order so the rendered values,
     and with them the Helm release, stay stable across reconciles.

  **Obligation: an adapter pool never receives the shared data-store credentials or the SECRET key ring**,
  whatever the workload entity says. A pool member runs work for tenants other than its owner, and a
  standing credential to all of them defeats the per-tenant lease. Two gates, one per repository, because
  either alone is one edit from silence: `Reconcilers/WorkloadReconciler.cs:1034` here and
  `ReceivesClusterSecrets = workload is not RtAdapterPool && ...` in `octo-communication-controller-services`
  (`Services/DeploymentSiteService.cs:1145`). Test: `AppendClusterSecretsTests.cs:210`. Exception: none until a
  per-tenant CrateDB user exists.

  **Obligation: an agent host (`WorkloadTypeDto.AgentHost`) gets only the trust anchor** (`secrets.rootCa`, tier 1)
  and none of the other tiers: no broker password, no licence or RUM token, no data-store credentials and no key
  ring, whatever `ReceivesClusterSecrets` or the chart name say. Its pod runs AI agent sessions; its only identity is
  the per-workload host client the controller puts on the request as the secret-flagged overrides
  `secrets.hostClientId` and `secrets.hostClientSecret`, which end in `{release}-octo-secrets` like every secret
  override and never in a values file. It deploys into the deployment site namespace like an application. Tests:
  `AppendClusterSecretsTests` (`AgentHost_*`), `AgentHostWorkloadDeployTests`.

  **Obligation: an agent host references only its own Secrets.** It shares the site namespace with the other
  releases and their `{release}-octo-secrets`, and its `ValuesYaml` or a value override could point the chart at one
  of them. After the dry run and before any Secret is written or helm installs anything,
  `AgentHostSecretReferences` reads the rendered release (manifest and every hook, every object at any depth) and
  `WorkloadReconciler` refuses the deploy (`AgentHostSecretReferenceException`, reported as the workload's Error
  status) when one of these references names another Secret: `secretKeyRef.name` (`env[].valueFrom`), `secretRef.name`
  (`envFrom[]`), `secret.secretName` (a `secret` volume) and `secret.name` (a `projected` volume source). In each of
  these forms (`secretKeyRef`, `secretRef`, `secret`) every `name` and every `secretName` present is checked and must
  be allowed, whichever of them the kubelet reads, so an allowed `secretName` cannot carry a foreign `name` past the
  check (a key that holds no plain value counts as a reference without a name). Allowed are
  `{release}-octo-secrets` and the Secrets the chart renders itself in this release (`kind: Secret` in the manifest
  or a hook) whose name is the release name or starts with `{release}-`. A Secret only a hook renders passes this check
  but not the [check of every workload](#secret-references-of-every-workload) that follows, where hook Secrets do not
  count, so an agent host cannot reference one either. A reference without a name, a manifest
  that [cannot be read like Kubernetes reads it](#reading-rendered-output-like-kubernetes) and a missing rendered
  release are refused too. So is, fail closed, every rendered document the
  Kubernetes decoder (`sigs.k8s.io/yaml`) reads differently than YAMLDotNet, the same plain-tree rule as
  `WorkloadAllowList:RenderedManifest` (`WorkloadAllowList.IsPlainTree`): a YAML merge key `<<` (inline or via an
  alias) or a `!!merge` tag, which Helm and Kubernetes apply and YAMLDotNet does not (`secret: {secretName:
  <own>, <<: {name: <foreign>}}` would mount the foreign name), any other explicit tag, a tagged key and a key text
  twice in one mapping (a quoted and a plain `name`; there the last one wins). Keys are looked up by their text, so
  a quoted key is read like a plain one. Always enforced, for agent hosts only; the
  message names objects and Secret names, never a value. Not covered: `imagePullSecrets` (the kubelet reads them,
  the pod cannot) and other Secret fields such as a CSI `nodePublishSecretRef`. ServiceAccounts and their token Secrets
  are judged for every workload ([ServiceAccounts of every workload](#serviceaccounts-of-every-workload)), which also
  says what keeps RBAC objects of a chart out. Tests:
  `AgentHostSecretReferencesTests` (`AbuseCase_ForeignSecretBesideAnAllowedOneInTheSameReference_IsAViolation`, both
  keys in each form; `AbuseCase_MergeKeyCarryingAForeignName_IsAViolation`, inline, alias and `!!merge` in each form;
  `AbuseCase_QuotedKeyRepeatingTheReadKey_IsAViolation`, `AbuseCase_QuotedReadKeyBesideAnAllowedOtherKey_IsAViolation`),
  `AgentHostWorkloadDeployTests` (`AbuseCase_ReferenceToAnotherReleasesSecret_*`, one case per form,
  `AbuseCase_ReferenceInAHook_IsRefused`, `AbuseCase_NoRenderedRelease_IsRefused`,
  `Deploy_ReferencesToTheChartsOwnReleaseScopedSecret_AreAllowed`).

  **Only a declared workload kind is deployed.** One list, `WorkloadReconciler.SupportedWorkloadTypes`, is both the
  declaration and the deploy gate: `DeployAsync` refuses any `WorkloadType` not in it before any helm run (a value
  appended after this build as well as a defined one left out of the list), and the operator declares exactly that
  list to the controller with `DeclareSupportedWorkloadTypesAsync` right after `RegisterOperatorAsync` (a controller
  that pre-dates the method answers with SignalR's missing-method `HubException`, which is logged). The controller sends a kind only to an
  operator that declared it. A site registration replays the site's queued workloads, so no site registers on a
  connection before its declaration: the connect callback declares before its replay; a registration from a
  `DeploymentSite` CR reconcile (`IOperatorHubInvoker.RegisterDeploymentSiteAsync`) waits until the current
  connection declared (after `DeclarationWaitTimeout`, 30 s, or when the reconcile's token or the host's shutdown
  cancels the wait, it is deferred to the replay or the retry loop); and the registration retry loop skips its tick
  while the current connection has not declared. The gate opens only after `RegisterOperatorAsync` and the
  declaration both succeeded, or the declaration was answered with SignalR's missing-method error (a `HubException`
  whose message carries `HubException: Method does not exist.` or starts with `Unknown hub method '`,
  `OperatorHubService.IsMissingHubMethod`: an older controller without the method, no failure, the registrations go
  on). Any other `HubException` - a current controller's handler that fails server-side, transiently or not, answers
  with one too - is a failed declaration. When either call throws anything else, the gate stays pending:
  no site registers on that connection until the next run of the connect callback (which reuses the pending gate)
  declared. On a reconnect the
  callback replaces the previous connection's completed gate with a pending one before it resets the registration
  state, so no retry tick sees a reset site and a completed gate. Residual: between a reconnect and the first line
  of its callback the previous connection's completed gate still lets a CR registration (and a retry of a site that
  was already unregistered) through; the controller still sends a kind only to an operator that declared it, so the
  deploy gate holds. Tests: `ExecuteAsyncTests`
  (`ExecuteAsync_OnConnect_DeclaresSupportedWorkloadTypesIncludingAgentHost_BeforeAnySiteRegisters`,
  `ExecuteAsync_ControllerRejectsTheDeclaration_RegistrationGoesOn`, `RegisterDeploymentSite_FromTheCrPath_*`
  including `…AServerSideHubExceptionOfTheDeclarationDefersTheRegistration`, `IsMissingHubMethod_*`),
  `ReconnectDeclarationGateTests` (retry tick and CR registration during a reconnect's declaration, canceled
  reconcile, host shutdown, failed declaration or operator registration),
  `AgentHostWorkloadDeployTests` (`Deploy_UnknownWorkloadType_InstallsNothing`,
  `Deploy_ADefinedButUndeclaredWorkloadType_InstallsNothing`, `EveryDeclaredKindDeploys_EveryOtherKindIsRefused`).

  Injected entries are put in front of the entity's own overrides, so an entity-supplied override on
  the same path still wins. Secret-flagged values then flow through the normal pipeline: materialised
  into the operator Secret of the release and referenced from the chart via `valueFrom.secretKeyRef`. Each
  adapter chart's `secrets.*` block must accept both plaintext strings (legacy) and `valueFrom` maps
  for this to work; see the `octo-mesh.secretEnv` helper in the `octo-mesh-adapter` and
  `octo-eda-adapter` charts' `templates/_helpers.tpl`.


## Reconciliation Keeps the Installed Chart Version

An empty `ChartVersion` means "newest in the repository", resolved by helm at
`helm upgrade` time. On a deploy a human triggered that is the request. But the
controller also re-dispatches stranded `Pending` workloads on every deployment-site
re-registration — which happens on operator restarts, blueprint
re-applies, CK-model updates and `EnableCommunication`. Resolving anew there
moved six production workloads from chart 1.0.71 to 1.0.72 with nobody
deploying them, and the new version happened to carry a defect, which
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
| true | empty, `octo-mesh-adapter` whose installed chart fails the MCP server allow-list proof | newest, judged again on a second dry run (AB#11165; see `configuration.md`, `McpServerAllowList`) |

The resolved version feeds both the `--dry-run=server` pre-flight and the real
install (after the MCP exception above, the version of the second dry run), so the pre-flight validates the chart that actually gets applied. The
lookup is best effort: a helm failure is logged and the deploy proceeds with the
workload's own (empty) version, because recovering the stranded workload matters
more than pinning it.

The flag is additive and defaults to false, so an operator that pre-dates it
behaves exactly as before, and a controller that pre-dates it never sets it.
That mixed-fleet window is why the controller still writes a warning event on
every unpinned re-dispatch.

Tests: `Reconcilers/WorkloadReconcilerTests/ReconcileChartVersionTests` (all five
rows of the table above plus the pre-flight pinning) and the
`GetInstalledChartVersionAsync` parsing cases in `Helm/HelmRunnerTests`.

## Idempotent Dispatch After a Controller Restart

The controller re-dispatches every workload still `Pending` when a deployment site (re-)registers
(controller `ReconcilePendingWorkloadsAsync`), and it cannot know whether the operator is still
running the first dispatch, finished it with the report lost into a dead connection, or never got it.
SignalR client handlers run one after the other *per connection*, but a deploy that started on the old
connection keeps running after the reconnect while the new connection's handler starts the re-dispatch.
Before this was single-flight that produced, on a shared test cluster: a second helm revision per workload
when the re-dispatch ran after the first finished, and a
`Error` report ("A deploy for release ... is already in progress") for a release helm had deployed when
it ran during the first.

`WorkloadReconciler.DeployAsync` is now single-flight and state-aware:

- It computes a **desired-state fingerprint** (`DesiredStateFingerprint`: truncated SHA-256 of the request DTO
  without `IsReconciliation`, plus the operator context layer). No hash in it is computed over a clear-text secret: the
  values of secret-flagged overrides are blanked and the repository password is left out (it fetches the chart and is
  not part of the release). A deploy with secret values adds the salted HMAC of those values instead (see
  [Checksum of the Secret Values](#checksum-of-the-secret-values)), so a changed secret value is still a different
  desired state. The fingerprint that decides joining a running deploy keys it with a salt that never leaves the
  operator process; the one stamped into the helm description uses the salt of the release's operator Secret. A
  workload without secret values and without a repository password keeps its fingerprint across this change; one with
  secret values, or whose chart repository has a password, redeploys once after the operator upgrade (its earlier stamp
  was computed differently).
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

## Stale Helm-Lock Recovery

A helm process killed mid-upgrade — e.g. the operator pod replaced by a rollout while a deploy
was in flight — leaves the release's newest revision in a `pending-*` status. That lock blocks
every later install/upgrade/rollback with "another operation is in progress" and never clears
itself; the only remedy used to be a manual Undeploy→Deploy cycle (observed live on
a production cluster, 2026-08-26). Before the pre-flight, `WorkloadReconciler.DeployAsync` calls
`TryClearStaleHelmLockAsync`:

1. `IHelmRunner.GetLatestReleaseRevisionAsync` (`helm history {release} -o json --max 1`;
   `null` when the release does not exist).
2. Only when the newest revision `IsPending`: read the creation timestamp of the release
   secret `sh.helm.release.v1.{release}.v{rev}` via
   `IDeploymentSiteKubernetesGateway.GetSecretCreationTimestampAsync`.
3. Only when the secret is older than `WorkloadReconciler.StaleHelmLockThreshold` (default
   10 min — chosen above helm's default 5-minute per-operation wait, on the assumption that a run on
   the outgoing pod of a rolling operator upgrade has finished by then; this is an age heuristic, the
   code does not check for a live helm run, and `--timeout` is not passed, so a longer overlapping run
   can lose its lock): delete the secret and log a
   warning. Everything is best effort — any failure logs and lets the deploy proceed (and fail
   on the lock exactly as before).
4. AB#10423 — sooner for a lock from before this pod: a younger lock whose secret was created
   before this operator process started (`WorkloadReconciler.ProcessStartedUtc`) cannot be this
   pod's (it runs one helm operation per release at a time). It is cleared at once when
   `IDeploymentSiteKubernetesGateway.IsAnotherOperatorPodAliveAsync` reports that **no other**
   operator pod is alive: every pod with this pod's `app.kubernetes.io/name` label — other
   replicas, other operator releases of the chart such as an edge operator — in this pod's namespace
   and the release namespace, alive until gone or `Succeeded`/`Failed` (a terminating pod counts).
   While another pod is alive the deploy waits up to `LockOwnerGoneWait` (2 min, polled every 5 s)
   for it to go away — the outgoing pod of a rolling update — then re-reads the history and clears
   only the same pending revision. "Cannot tell" (not in a pod, no pod list permission, API error)
   is fail-closed: only rule 3 applies. On a shared test cluster (2026-12-02) the old rule left an
   adapter blocked ~15.5 min after an operator CD replaced the pod mid-install.
   Known limitations: only operator pods count as lock owners. A helm run that another client started
   before this pod (a person's `helm upgrade`/`rollback`, a CI job) and a container still running after
   its pod object was force-deleted (`--grace-period=0 --force` on an unreachable node) are not seen,
   so such a lock younger than 10 min can be cleared during an operator restart. Both need a manual
   action at that moment; do not run helm by hand on workload releases while the operator rolls out.

Tests: `Reconcilers/WorkloadReconcilerTests/StaleHelmLockTests` (stale lock cleared before the
dry-run, fresh pending lock untouched, healthy release never inspected, history failure never
blocks the deploy; AB#10423: lock from before this pod cleared when no other pod is alive, kept
with a second replica alive or when that cannot be told, cleared once the outgoing pod went away,
not deleted when its owner released it, a lock newer than this pod never cleared early),
`Services/OperatorPodLivenessTests` (which pods count as alive: second replica, edge operator,
terminating and pending pods yes; finished pods no) and the history/parse cases in
`Helm/HelmRunnerTests`.

## Value Keys of a Workload with Cluster Secrets

AB#11199. A workload gets cluster secrets (`WorkloadReconciler.GetsClusterSecrets`) when its kind may receive operator
secrets and at least one of these holds:

- `ReceivesClusterSecrets` is set (every tenant's database, stream data, the SECRET key ring);
- the operator has a `BrokerPassword` and the chart is in `ChartsReadingBrokerPassword`;
- the operator has an `IronOcrLicenseKey` and the chart is in `ChartsReadingIronOcrLicense`.

The Dash0 token does not count, because browsers receive it. An operator without a broker password does not judge an
edge adapter for it, so that adapter can bring its own broker.

A value that swaps its image, adds an `exec` probe, mounts a host path or
points it at another service would run the tenant's own code next to those credentials. So the values such a workload
sets itself may only size and place it and raise its modes.

**Invariant.** For a workload that gets cluster secrets, every key path of its `ValuesYaml` (each leaf, and each
empty map or list) and every ValueOverride path is one of `WorkloadTenantValueKeys.AllowedKeysOf`, with a value of the
form that key takes:

- **Scalar keys, nothing below them:** `replicaCount` and `terminationGracePeriodSeconds` take a plain number (digits
  only); `logLevel`, `logLevelRoot`, `runtimeReadGuard.mode`, `dataPermissions.defaultWriteMode` and
  `dataPermissions.typeRolesMode` a plain word; `serviceAccountClientId` a client id; `llmGatewayUrl` an absolute
  `http`/`https` URL of host, optional port and path only (no user info, no `@`, no query, no fragment, no blank or
  quote, at most 256 characters); `secrets.serviceAccountClientSecret`
  a single line (a secret-flagged ValueOverride is not read; on any other key a secret-flagged ValueOverride is
  refused, except the maco-app and till-adapter keys below). Charts render some of them unquoted at pod-spec level
  (`terminationGracePeriodSeconds: {{ ... }}`), so a multi-line string there would add an init container.
- **`ignoreCertificateValidation`, every chart** (AB#11233, the lkv DILOS adapter on test-2): only in `ValuesYaml`
  and only as the plain, untagged YAML boolean `false`. It can only keep the certificate validation on. Every other
  value (`true`, a quoted or `!!str` `"false"`, `False`, `no`, `off`, `0`, a list or map) is refused, and so is a
  ValueOverride of the key whatever its value: overrides are written as quoted strings, and the chart's
  `if .Values.ignoreCertificateValidation` reads the string `"false"` as true. Tests:
  `IgnoreCertificateValidationValueKeyTests`.
- **Map keys, with everything below them:** `resources`, `autoscaling`, `nodeSelector`, `tolerations`, `affinity`;
  every key and value below them is a single line of at most 256 characters.
- **Adapter pool only:** `adapterPool.poolTenantId` and `adapterPool.poolRtId`, and only with the tenant id and the
  workload rtId of the deploy request. The controller sets both but keeps a value the pool entity pins itself, and a
  foreign tenant id would connect the pool as a member of another tenant.
- **`maco-app` only:** `communicationClientId`, a client id, and `secrets.communicationClientSecret`, only as a
  secret-flagged ValueOverride. They are the app's own client of its own tenant. Its `communicationControllerUrl` and
  `assetServicesUrl` stay refused.
- **`till-adapter` only** (AB#11867): the settings of its site, each with its own form -
  `settings.Till.Signing.till-signing.Address` and `.CashBoxId`; `settings.Till.Upload.receipts-centre.Address`,
  `.TokenAddress`, `.ClientId`, `.TenantId` and `.SiteId`; `settings.Till.Orders.ReferencePrefix`;
  `settings.Till.CardTerminal.Mode` and `.Delay` - and four files of its secrets directory, only as secret-flagged
  ValueOverrides: `tillSecrets.Adapter__HttpTrigger__SiteToken`, `tillSecrets.Till__Signing__till-signing__AccessToken`,
  `tillSecrets.Till__Upload__receipts-centre__ClientSecret` and `tillSecrets.offline-configuration-key`. Never open
  `settings`, `settings.Till` or `tillSecrets` as a whole: both are configuration sources of the adapter that win over
  its environment, so `settings.Adapter.BrokerHost` or a file `Adapter__BrokerHost` would send the broker password to
  another host, and `settings.Till.Signing.*.CashBoxIdFile`, `.AccessTokenFile` and `.PosSystemIdFile` read any file (the
  process environment included) and send its content to the signing address. A new site setting is added here key by
  key, after checking that it names no file and no host the adapter logs on to with a cluster credential.
  Residual: whoever may write the adapter's values chooses the hosts its own signing token, upload secret and receipts
  go to; none of them is a cluster credential.
- **A single line** has no line break and no control character other than a tab: neither `\n` and `\r` nor the
  breaks a YAML 1.1 parser such as helm's also reads (U+0085, U+2028, U+2029).

`serviceAccountClientId` and `secrets.serviceAccountClientSecret` are there because the controller appends them to an
adapter with a linked pipeline service account, and the adapter entity may pin them itself, so the operator cannot tell
the two apart. Residual: whoever may write the adapter's values can pin which client of its own tenant the adapter
authenticates as - no code execution and no cluster credential; it is bounded by the service-account role ceiling
(AB#11194). Every other `secrets.*` key stays refused.

`llmGatewayUrl` (AB#10774, the false refusal of ai-sandbox in adapter CD 177805) cannot run code or reach a Secret:
the mesh adapter chart renders it as one quoted environment variable (`OCTO_ADAPTER__LLMGATEWAYURL`) and fails on a
value that is no http(s) URL; the adapter only sends HTTP requests there, with the pipeline service account's own
token of the same tenant and the single scope `ai.llm.invoke` - no cluster credential, no key ring, no API key.
Residual: whoever may write the adapter's values can send that token of their own tenant to a host of their choice,
where it allows nothing beyond the tenant's own metered LLM gateway calls.

**Image of a listed tenant** (AB#10774, fda-seen). `image.repository` and `image.tag` are refused unless the cluster
lists that repository for the workload's tenant in `WorkloadAllowList:ClusterSecretTenantImages` (entries
`{TenantId, Repository}`, platform configuration in `octo-mesh-deployment`, chart value
`services.communication.workloadAllowList.clusterSecretTenantImages`). The tenant is the one the controller deploys
the workload for (`WorkloadDeployedDto.TenantId`), compared without case, never a value of the workload. With an entry,
every `image.repository` of the workload (in `ValuesYaml` and in ValueOverrides) must be exactly a listed repository,
and `image.tag` is allowed only next to it and only as a plain tag (`[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}`: no digest,
no `/`, `:` or `@`). The registry (`image.privateRegistry`), `pullPolicy`, commands, probes and volumes stay refused, so
the image is always `<cluster registry>/<listed repository>:<plain tag>`, or `<listed host>/<path>:<plain tag>` for an
entry with a registry host (below). An empty list keeps every image key refused.
The start validates the entries: a repository has at least two lower-case path components and a first one without a
dot or port. Such a host-less entry is judged as before (a first component `localhost` is a known, pre-existing
limitation).

**Listed repository with a registry host** (AB#11745). A workload whose image lives in a registry other than the
cluster's (for example a chart that pulls from an internal registry) cannot use `image.privateRegistry`, which stays
refused. Instead the cluster lists the full repository, `<host>[:port]/<path>`, for its tenant, and the tenant names it
as `image.repository`. The chart then renders `<host>/<path>:<tag>`: when the workload names such a repository, the
operator passes `image.privateRegistry` empty with `--set` (`--set image.privateRegistry=`), which beats every values
file and the chart's own default, so no chart (also one outside octo-helm-core, such as `octo-dilos-adapter`) can put a
registry in front of the listed host.
Such an entry is valid only when:

- the host is written in lower case and, normalized like `WorkloadAllowList.NormalizeRegistryEntry` (trailing `/`,
  lower case, Docker Hub aliases to `docker.io`), exactly equals an `ImageRegistries` entry without a path. An entry with
  a namespace path (`host/customer-x`), a prefix or suffix of the host, a longer host or another port never qualifies it;
- the path has the form of a repository without host (no tag, digest, scheme, user info, `..` or blank);
- `Operator:ImageRegistry` is empty, because otherwise the chart would put the cluster registry in front of the host.

The start refuses an invalid entry in every mode. The value check counts only entries that are valid under the current
configuration, so an entry that reached the options in another way opens nothing either. The tenant's value must equal
the listed string exactly: no case variant, no trailing `/`, no port that is not listed. The rendered-manifest check
against `ImageRegistries` stays as a second line. The octo-helm-core charts apply the same rule when they render.

Residual: whoever can push to the listed repository (today only the CI of that repository) decides the code that runs
with the cluster credentials. So list only a host where only that CI can push to the listed path, and check this for
each cluster before an entry with a host goes in. Tests: `TenantValueKeysExceptionsTests`,
`WorkloadAllowListOptionsBindingTests`.

Everything else (the other image keys, probes, volumes, annotations, `secrets`, `clusterDependencies`, service URIs,
`networkPolicy`) comes from the chart and the operator's cluster context alone. A violation refuses the deploy with `WorkloadValuesRefusedException`, which names every refused key (never a
value) and becomes the workload's deploy status. A `ValuesYaml` that is no YAML (duplicate keys included), no mapping,
deeper than 32 levels or larger than 10,000 nodes after its aliases are followed is refused too; the limit is checked
on the parser events before the tree is built, and again before anything walks the aliases, so neither deep nesting nor
an alias bomb can exhaust the shared operator. Merge keys (`<<`), aliases,
quoted dotted keys and further documents are judged by the keys they produce. An explicit tag other than `!!str`,
`!!int`, `!!map` or `!!seq` (on a key or a value) is refused: the check reads the raw text of a scalar, while helm
decodes the tag, so `!!binary` would hand helm a multi-line string the check had read as a plain word. The check runs right after the
repository check and before `AppendClusterSecrets`, so a refused deploy writes no Secret, adds no helm repository and
starts no helm run. It applies in every mode of the workload allow-list (it has no Audit mode), and the operator's own
`--set` values and context layer are not judged. A workload that gets no cluster secret is not judged by it.

**Open part of AB#11199.** The chart lists name a chart, not where it comes from. While the workload allow-list runs in
`Audit`, a workload without the flag whose chart comes from a foreign repository under the name of a reader chart still
gets the broker password. `Enforce` closes this, or a later rule that binds the secrets to a trusted pair of repository
and chart.

An agent host (`WorkloadTypeDto.AgentHost`) is not judged either, also with `ReceivesClusterSecrets` set: the operator
gives it no secret at all. `WorkloadReconciler.MayReceiveOperatorSecrets` is the one rule behind both: every other
kind is judged as soon as it gets a cluster secret, and so is a new kind until it is excluded there. A workload that changes its
kind to agent host, or names the mesh adapter chart as one, gets no cluster secret: `{release}-octo-secrets` is replaced
as a whole (or removed), and helm does not reuse the values of the earlier release because every deploy passes the
context values file. Tests: `TenantValueKeysTests` (`EveryKind_SecretsAndJudgement` for both flag values,
`AgentHostOverAnEarlierAdapterRelease_*`, `AgentHostWithoutValuesOverAnEarlierAdapterRelease_*`).

The check sees the values of this deploy, never those of the installed release. A flag switched on, or a kind changed,
over a release nobody judged is therefore covered by the next section: the new deploy is judged, and the installed
release cannot name the Secret it writes.

A reconciliation that finds its desired state already deployed (AB#6471) returns before the check: a release
installed before this rule with a refused key keeps running, with the Secret it has, until its next deploy or changed
reconciliation, which is then refused. An operator upgrade alone redeploys no such release. Tests:
`WorkloadReconcilerTests/TenantValueKeysTests.cs`, `WorkloadReconcilerTests/SecretsWithoutTheFlagTests.cs`.

**Required rollout order.** A workload that gets cluster secrets and whose own values set a key outside the list is
refused from this operator version on, so such a workload must drop the key before the operator is rolled out (a chart
that reads neither the broker password nor the OCR licence may drop `ReceivesClusterSecrets` instead). Known cases: the meshmakers-app accounting host (`MeshmakersAccounting.Host` blueprint,
`seed-data/entities.yaml`) sets `ReceivesClusterSecrets: true` with ten ValueOverrides outside the list (`publicUri`,
`rootTenantId`, `clientId`, `authorityUrl`, `apiUrl` and the service URLs); every changed deploy of it is refused until
its seed changes. `maco-app` would need `communicationControllerUrl` and `assetServicesUrl`; it is decommissioned
(AB#6680, undeployed everywhere) and is not deployed again. An adapter without the flag that
sets an image key or any other key outside the list is refused as well. The running release keeps running.

## Operator Secret of a Workload with Cluster Secrets

AB#11199. The value keys are judged on the deploy that hands out the cluster secrets, but the release already installed
may be one nobody judged: deployed without the flag, as another kind, or before the rule.

**Invariant.** No pod and no helm revision from before a deploy can name the Secret the cluster secrets of that deploy
go into.

- A deploy that hands out cluster secrets (`WorkloadReconciler.GetsClusterSecrets`) writes a new Secret
  `{release}-cs{128-bit random}-octo-secrets` and passes that name to the chart in the values. It writes nothing into
  `{release}-octo-secrets` and changes no earlier Secret. Every other workload keeps `{release}-octo-secrets`.
- **After a successful deploy** every operator Secret of the release that existed before it is removed, the fixed one
  included, also when an earlier operator version wrote it. Until then a rollback finds its Secret. When one cannot be
  removed the deploy reports an error although the release runs; deploy the workload again.
- **After a failed upgrade** the Secret of that deploy is marked (`octo-mesh.meshmakers.io/deploy-failed`), and every
  marked one that no pod and no Deployment in the namespace names is removed. The Secret of the revision helm rolled
  back to is never marked. One that is still named stays until the next deploy looks again, so failed deploys do not
  pile up Secrets.
- **Overlap and restart.** One pod runs one deploy per release at a time; across operator pods helm's release lock
  serialises the upgrades. A deploy removes only Secrets that existed before it wrote its own, so it never takes one an
  overlapping deploy wrote later. The Secret of an operator that died before or during the upgrade is removed by the
  next successful deploy.
- **The name stays inside the cluster.** The random part is redacted from helm's output (`HelmException`), from errors
  of the Secret calls, from the pod diagnostics, from every refusal that names rendered objects (allow-list in both
  modes, MCP server allow-list, mode bounds, Secret references), from errors of the Deployment calls that scale or own
  a release, and from every status, progress and scale report to the controller
  (`OperatorHubService`), and no log line above Debug carries it. `OperatorSecretName.Redact` is the one rule; it also
  covers a name cut at the end of a truncated message.

**Cost.** Every real deploy of a workload with cluster secrets changes its pod template and restarts its pods. A
reconciliation with an unchanged desired state still runs no helm and restarts nothing. A manual `helm rollback` to an
older revision does not find its Secret, because the successful deploy removed it; deploy the workload instead.

**Condition.** Pods must not be able to read the Secrets of the namespace through their own service account. The
operator chart in `octo-helm-core` binds the operator's rights to the operator's own ServiceAccount only, and
[ServiceAccounts of every workload](#serviceaccounts-of-every-workload) keeps workloads off that account. This needs a
release of the chart `octo-mesh-communication-operator` with that ServiceAccount. No release up to 3.5.113 has it: they bind the rights
to the account `default`. `helm template` of a chart that has it prints an object of `kind: ServiceAccount`.

Tests: `WorkloadReconcilerTests/ClusterSecretNameTests.cs`, `WorkloadReconcilerTests/OperatorSecretNameLogTests.cs`,
`OperatorSecretNameTests.cs`,
`OperatorHubServiceTests/WorkloadDeployedAsyncTests` (`ReportsToTheController_NeverCarryTheRandomPartOfASecretName`).

**Leftovers of the revert (test-2, 2026-12-19).** Between the revert and the restore the releases ran on the plain
`{release}-octo-secrets` again, and the random Secret of the earlier deploy stayed orphaned (labels of the operator, no
owner reference). The first deploy of the restored operator removes both for the release it deploys, also when the
workload deploys without the flag, and nothing of another release: the candidates are the operator Secrets of the same
workload rtId, kept only when their tenant label matches and the name is exactly the fixed or a random name of this
release. Tests: `FirstDeployAfterTheRevert_RemovesThePlainAndTheOrphanedRandomSecretOfThisReleaseOnly`,
`DeployWithoutTheFlag_RemovesAnOrphanedRandomSecretOfThisRelease`, `SecretsOfAnotherTenantWithTheSameReleaseName_*`,
`SuccessfulDeploy_KeepsSecretsThatAreNotOfThisReleaseOrNotTheOperators`.

**Rollout.** This rule and the check of the rendered Secret references ship in one operator release: the random name
alone does not stop a release from naming another release's fixed Secret. Deploy every workload
once after the operator upgrade (a reconciliation is not enough), also one without `ReceivesClusterSecrets`: its fixed
Secret still holds the broker password of the earlier operator. The deploy judges the value keys and removes that Secret.

## Checksum of the Secret Values

A chart restarts its pod on a changed secret value through an annotation over a checksum of the values (the generic
`octo-mesh-app` chart: `checksum/secrets`). A pod annotation is readable by everyone who may read the pod, and a plain
hash of a short secret can be guessed offline, so the operator never hands a chart a plain hash.

- When a deploy has secret-flagged values, the operator passes `--set octoSecretsChecksum=<hex>`: HMAC-SHA256 over the
  secret entries (ordered by path, each path and value length-prefixed), keyed with a random 32-byte salt
  (`OperatorSecretChecksum`). `--set` beats every values file, so neither the ValuesYaml nor a ValueOverride pins it.
  A deploy without secret values passes nothing.
- The salt is kept in the annotation `octo-mesh.meshmakers.io/secrets-checksum-salt` of the release's operator Secret.
  The next deploy reuses the salt of the workload's current operator Secret, else of an earlier one of the release
  (a workload with cluster secrets gets a Secret of a new name each time); a Secret that is not the workload's
  (`OperatorSecretOwner`) or a salt of another length is never reused. An unchanged set of values therefore keeps the
  checksum and the pod is not restarted; a changed value gives a new checksum and a rollout.
- The clear text stays in the operator Secret: the values files carry only `valueFrom.secretKeyRef`, `--set` only the
  checksum, and no log line names a value.

Tests: `SecretsChecksumTests` (checksum and salt, no plain hash, stable on redeploy, new on a changed value, foreign
Secret, no clear text in values files, `--set` arguments or log lines; the helm description is the fingerprint over the
salted checksum, never a hash over a clear-text value or the repository password, it changes with a secret value, and a
reconciliation of the deployed secrets runs no helm).

## Secret References of Every Workload

AB#11199. Every workload shares its namespace (`DeploymentSiteNamespace`, default `octo`) with the platform's Secrets
(octo-helm-core `<fullname>-backend` with the database, broker and signing-key passwords, `-signing-key`, `-ca`; the
operator's `-broker`, `-cluster-secrets` and webhook Secrets) and with the operator Secret of every other release; all
of these names but the random ones are predictable. A workload that gets no cluster secret, whose values are
not judged, could otherwise name one of them in its values and read the installation's credentials.

**Invariant.** After the dry run, every pod spec of the release and of its hooks references only Secrets the release
manifest renders itself and its own operator Secret under exactly the name of this deploy (`{release}-octo-secrets`,
or the random name of a deploy with cluster secrets, which then may not name the fixed one): through `env[].valueFrom.secretKeyRef`,
`envFrom[].secretRef` (containers, init and ephemeral containers), a `secret` volume or a `projected` volume's `secret`
source. Every mapping that holds `containers`, `initContainers`, `ephemeralContainers` or `volumes` is judged as a pod
spec, whatever object carries it (a `List` item, a `ReplicationController`, a custom resource with those keys), and
keys are matched by their text. The output is split into documents
[like Kubernetes splits it](#reading-rendered-output-like-kubernetes). A document that is no plain tree (merge key `<<`, an explicit tag, a key text twice, deeper or larger than
the allow-list's limits) is refused, because the Kubernetes decoder reads such forms differently. A manifest Secret
counts only as an `apiVersion: v1` Secret of the release namespace that is a document or an item of a `List` kind (a Secret-shaped
mapping nested in another object, under `items` of a kind that is no list, or in a List nested in a List, does not count), and only without an `items`
key of its own, whatever its value: apimachinery decodes an object with `items` as a list, so a Secret with
`items: []` creates nothing. Every list item names its own `apiVersion` and `kind`, because Kubernetes takes a missing
one from the list. An object that carries a pod may not name a namespace other than the release namespace, where its
Secret names are looked up. Secrets that only a hook renders do not count, and a
hook may render a Secret only under exactly the release name: helm deletes and recreates an existing
object of a hook's name, so a hook Secret could replace a platform Secret, and a name that only starts with the release
name and `-` may belong to another release (a tenant id may start with this release name, `{tenant}-{rtId}`) or be
this release's operator Secret. No deployed chart renders a hook Secret. `WorkloadSecretReferences` lists every other reference, and the deploy is refused with
`WorkloadSecretReferenceException` before the Secret is written and before the install, in every allow-list mode.
Image pull secrets give the pod nothing to read and are not judged. A chart that mounts a pre-existing Secret of the
namespace is refused by design; the deployed charts (mesh, EDA, Loxone, finAPI, weclapp and dilos adapters,
meshmakers-app, voest-app, energy-community-app) reference only Secrets they render. Tests:
`WorkloadSecretReferencesTests.cs`, `WorkloadReconcilerTests/SecretReferenceTests.cs`.

An agent host passes both checks: its own (`AgentHostSecretReferences`) first, then this one, which also judges the
Secrets its manifest and hooks render.

**Operator Secrets stay with their workload.** Neither the release manifest nor a hook may render a Secret whose name
ends with `-octo-secrets` other than the operator Secret of this deploy: such a name is another release's operator Secret, and helm
would take it over. The operator itself writes, replaces and deletes `{release}-octo-secrets` only when the Secret it
finds there carries `octo-mesh.meshmakers.io/managed-by=communication-operator` and this workload's
`octo-mesh.meshmakers.io/workload-rt-id` and `octo-mesh.meshmakers.io/tenant` (compared without case); two tenant ids
such as `x_y` and `x-y` can give one release name. A Secret of that name without all three labels refuses the deploy with
`WorkloadSecretReferenceException` and is left in place on undeploy (with a warning). A deploy with cluster secrets does
not write that name; it leaves such a Secret in place with a warning. Tests:
`WorkloadReconcilerTests/DeployAsyncTests.cs`, `WorkloadReconcilerTests/UndeployAsyncTests.cs`.

For operator Secrets the hook rule holds for a release name that was cut too: the release name is `{tenant}-{rtId}` cleaned up to a DNS name and cut to 53 characters, so a tenant id longer than 28 characters can produce a release name equal to another release's operator Secret (`{otherTenant}-{otherRtId}-octo-secrets` is exactly 53 characters for a 15-character tenant id). Such a hook Secret ends with `-octo-secrets` and is refused (`WorkloadSecretReferencesTests`, cut release name).

Known limitation: a cut release name can also equal the name of a Secret another release's chart renders, and a hook Secret under it is not refused. Two workloads can still get the same release name, through the cut or through the clean-up (`x_y` and `x-y` both become `x-y`; a seeded workload has the same rtId in every tenant). A refusal by tenant id length or by `_` could stop live tenants, so it is not made here; the follow-up is a collision check against the existing releases, which needs its own decision.

A reconciliation that finds its desired state already deployed (AB#6471) returns before this check too: a release
installed before this rule that references a foreign Secret keeps running until its next deploy or changed
reconciliation, which is then refused.

Known limitations: a rendered document with any form outside the
[readable subset](#reading-rendered-output-like-kubernetes) is refused in every allow-list mode, so a chart that emits,
for example, anchors, flow mappings with entries or explicit tags stops deploying; a custom resource that carries a
single `container:` (not a
`containers` list) is not judged as a pod spec. Secret fields no pod spec reference covers (a CSI
`nodePublishSecretRef`) are not judged. The rule judges the rendered manifest and the hooks; what a chart ships under
`crds/` is covered by [Files under crds/](#files-under-crds).

## ServiceAccounts of Every Workload

Every workload shares its namespace with the ServiceAccount of the operator, which may read and write the Secrets there,
and with the accounts of the other releases.

**Invariant.** After the dry run, for every workload kind (agent hosts included) and in every allow-list mode:

| What the release renders | Accepted | Refused |
|---|---|---|
| `serviceAccountName` or the deprecated `serviceAccount` of a pod spec (both keys are judged) | absent, null, empty, `default`, or a ServiceAccount the release manifest renders | any other name, and a value that is no text |
| the same two keys in any other mapping, for example of a custom resource | the same, and a map or a list, which is read as the definition of a field and not as a name | any other name |
| a Secret of `type: kubernetes.io/service-account-token` | its `kubernetes.io/service-account.name` is a ServiceAccount the release manifest renders, in the release namespace | any other account (`default` included), no account, another namespace |
| a `Deployment`, `StatefulSet` or `ReplicaSet` without a `serviceAccountName` | its live object names no account, `default`, or a ServiceAccount the release manifest renders | its live object names any other account |
| a ServiceAccount in a hook | never | always: helm deletes and recreates an existing object of a hook's name |
| a pod spec, or one of the two keys, in an object with a `metadata.namespace` other than the release namespace (a namespace that is no text counts as another one) | never | always, whatever account it names or leaves out: the rendered accounts and `default` are those of the release namespace, and the namespace rule of the allow-list only warns in `Audit`; the live object of such an object is not read |

A ServiceAccount counts as rendered under the same conditions as a Secret above: `apiVersion: v1`, in the release
namespace, a document or an item of a `List` kind, no `items` key. The pod specs are the ones the Secret check finds, on
the same documents, hooks included except those that run only on `helm test`: the manifest and every hook are read
[like Kubernetes reads them](#reading-rendered-output-like-kubernetes), and a text outside that subset refuses the
deploy. Keys are matched by their text, quoted or not. A use of an account is judged in every mapping, so also in an
`items` list of any kind and at any depth.
`WorkloadServiceAccounts` lists the violations and the deploy is refused with `WorkloadServiceAccountException` before
the operator Secret is written and before the install. The message names objects and accounts, never a value. A rendered
account with the name of an account another release owns passes this check and fails the install: helm does not take over
an object it does not own, and the operator does not ask it to.

**Live account.** The API server copies `serviceAccountName` into the deprecated `serviceAccount`, and helm does not own
the copy. A release that only leaves the name out therefore does not take the account away from a running workload.
`WorkloadLiveServiceAccounts` reads the live object of each such template, also of one that is an item of another
object's `items` (whatever the kind of that object), and refuses the deploy until the chart renders
an explicit `serviceAccountName: default` or an account of the release. `DaemonSet`, `ReplicationController`, `Job` and
`CronJob` are not read: the operator's role grants nothing on them, so a workload chart cannot install them, and a read
would fail every such deploy. An operator with wider rights does not have this protection.

**Projected tokens.** A projected `serviceAccountToken` volume has no account field; it always holds a token of the pod's
own account. The rule for pod specs therefore covers it.

**RBAC objects.** `Role`, `ClusterRole`, `RoleBinding` and `ClusterRoleBinding` in a workload chart are not judged here.
The operator's role in `octo-helm-core` grants nothing on `rbac.authorization.k8s.io`, so the API server refuses them
and the install is rolled back; the render tests of that chart pin it. An operator that runs with wider rights (a
developer's cluster-admin kubeconfig) does not have this protection.

**What a chart needs.** Render the account the pods name (`serviceAccount.create: true` in the usual chart scaffold), or
render `serviceAccountName: default`. Naming none is enough only for a workload that never ran under another account. A chart set to `serviceAccount.create: false` with the name of an account from outside its release is refused.
The rule came with no transition period: such a workload keeps its running revision and fails its next deploy.

**Independent of the value keys.** The rule judges the rendered output, not the values, so the openings of the
[cluster-secret value keys](#value-keys-of-a-workload-with-cluster-secrets) (`llmGatewayUrl`, an image repository the cluster lists for the tenant
in `ClusterSecretTenantImages`) do not open it, and a workload without cluster secrets is judged the same way. A refused
deploy runs before the clean-up of earlier operator Secrets, so it removes none and writes none.

**Rollout.** The check runs when a workload is deployed, not when the operator starts.

- The operator needs the chart that gives it a ServiceAccount of its own (`octo-helm-core`, chart
  `octo-mesh-communication-operator`). With an older chart the rights of the operator are bound to `default`, the one
  account this check accepts without the release rendering it. The operator asks the API server at startup who it is
  (`SelfSubjectReview`, at most 10 seconds) and logs one Warning when the answer is `default`, no ServiceAccount (a
  developer's kubeconfig) or missing (`OperatorServiceAccountStartupCheck`). It starts all the same, but the question
  can delay the start by up to 10 seconds.
- An unchanged workload that is already deployed, and one that is only scaled, is not judged again until its next deploy.
  Redeploy every workload once after the rollout.
- Before the rollout, list the running workloads and their accounts. One that names an account from outside its release
  keeps running, but its next deploy is refused:
  `kubectl get deployments,statefulsets -n <namespace> -o custom-columns=KIND:.kind,NAME:.metadata.name,ACCOUNT:.spec.template.spec.serviceAccountName`
- A chart that is not on `ClusterScopedCharts` no longer gets its `crds/` files in `Audit` either, see
  [Files under crds/](#files-under-crds).
- Render the charts of all deployed workloads, third-party charts included, with their values (`helm template`) and
  check the output against the [readable subset](#reading-rendered-output-like-kubernetes). Output outside it, such as a
  mapping in the short form `{key: value}`, refuses the next deploy of that workload in every allow-list mode, `Audit`
  included.

**Not covered.** The check judges what the dry run rendered, and the install renders the chart again. A chart whose
output differs between the two, because a `lookup` result changes in between or because it uses `rand*`, `now` or
`uuidv4`, can install an account this check did not see. A changed `lookup` result is no rare accident: the operator
itself writes the workload's Secret between the dry run and the install, so a chart that looks it up renders something
else by design. The same holds for the Secret references above.

Tests: `WorkloadServiceAccountsTests.cs`, `WorkloadLiveServiceAccountsTests.cs`,
`WorkloadReconcilerTests/ServiceAccountTests.cs`, `WorkloadReconcilerTests/ServiceAccountClusterSecretTests.cs`,
`WorkloadReconcilerTests/ClusterSecretNameTests.cs` (`ChartThatNamesAForeignServiceAccount_*`), `Services/PodTemplateServiceAccountTests.cs`,
`Services/OwnServiceAccountTests.cs`, `Services/OperatorServiceAccountStartupCheckTests.cs`.

## Files under crds/

Helm creates every object of a chart's `crds/` files, whatever its kind, before the manifest and outside of it. The
checks of the ServiceAccounts and of the Secret references judge the manifest and the hooks only.

**Invariant.** For every workload kind and in every allow-list mode, `Audit` included:

| Chart | `crds/` files of the chart and its sub-charts |
|---|---|
| not on `ClusterScopedCharts`, `Enforce` | the deploy is refused with `WorkloadAllowList:ClusterScopedCharts` before anything is written |
| not on `ClusterScopedCharts`, `Audit` | never installed (`--skip-crds`); one Warning names the chart, another says that `Enforce` would refuse it |
| on `ClusterScopedCharts` | installed, and every object must be a `CustomResourceDefinition` of `apiextensions.k8s.io` |

`helm show crds` on the downloaded archive lists the files, sub-charts included; the dry run names only those of the
chart itself. A chart that ships them only in a sub-chart is treated like one that ships them itself, **also when the
values switch that sub-chart off** (`condition`, `tags`): `helm show crds` knows no values and lists the files all the
same, although helm would not install them. So the verdict depends on the chart alone, and a workload that deploys today
is not refused later because a value switches the sub-chart on. Such a chart goes on `ClusterScopedCharts` or drops the
sub-chart; the message of the refusal says so.

Helm puts a `---` before each file that does not begin with one, so the text holds one document per object also for files
without a separator. Measured with helm 4.2.4, the version of the operator image, and 4.3.3 (the same bytes); the tests
hold the output. `WorkloadChartCrds` refuses any other object, an object with an `items` key and a text outside the
[readable subset](#reading-rendered-output-like-kubernetes), with `WorkloadChartCrdsException`, before the operator
Secret is written and before the install. A third-party chart that needs its CRDs goes on `ClusterScopedCharts`, also
while the cluster runs in `Audit`; definitions written with folded block texts (`>`) or as JSON are refused.

A definition a hook or the manifest renders is no `crds/` file. It is a cluster-scoped object like any other, see
`WorkloadAllowList:ClusterScopedCharts`.

Tests: `WorkloadChartCrdsTests.cs`, `WorkloadReconcilerTests/ChartCrdsTests.cs`.

## Reading Rendered Output like Kubernetes

Every check of a dry run judges text, and Kubernetes creates objects. `RenderedManifestDocuments` is the one
place that turns the manifest or a hook into documents, for `WorkloadSecretReferences`, `AgentHostSecretReferences`,
`WorkloadAllowList`, `WorkloadWriteModeBound` (write mode, type roles mode, read guard),
`WorkloadMcpServerAllowListProof` and the [account rule](#serviceaccounts-of-every-workload) (`WorkloadServiceAccounts`).
They read the manifest and every hook except test hooks; the agent host check reads test hooks too. `WorkloadChartCrds`
reads the output of `helm show crds` with it ([files under crds/](#files-under-crds)). All of them look a key up by its text (`RenderedManifestKeys`), so a quoted key counts like a plain one.

**Invariant.** The checks see exactly the objects Kubernetes creates. Helm and Kubernetes read YAML with go-yaml, the
operator with YAMLDotNet, and the two do not agree on all of YAML. So only the subset below is read, and everything else
refuses the release before anything is written, in both allow-list modes, because `WorkloadSecretReferences` judges
every workload. A new check of rendered output uses this class and never a `YamlStream` of its own.

**Documents.** The text is split only at separator lines: `---`, then nothing, only spaces and tabs, or spaces and tabs
and a comment (a line ends with LF or CRLF). Every other line that begins with `---` refuses the text, also `---#` and
`---` with any other blank, such as U+00A0: Kubernetes keeps such a line as text when it is the first one of a document,
which a hook can start with. Each part holds at most one document. A part with only comments or `null` creates nothing.

**Forms inside a document** (`RenderedManifestSubset`). It reads the parser events one by one and checks the raw text of
each, and every character between two of them has to be a blank, a line end, a comment, a sequence dash or the colon of a
key. It stops at the depth and node limits of the allow-list check, before a tree is built: loading a tree recurses per
level, and a stack overflow would end the operator for all tenants.

| Accepted | Details |
|---|---|
| Mappings and sequences in block style | the colon directly behind the key; keys up to 256 characters |
| `{}` and `[]` | exactly so, without a blank between |
| A sequence of quoted texts on one line | `["sh", '-c']`, also `["sh","-c"]` |
| Quoted keys and values | single or double quotes, also folded over several lines; no raw tab, no empty line, only the escapes both readers know (not `\/`) |
| Literal block texts | `\|` with an optional indent (`\|2`) and `-` or `+`; nothing else on that line, no tab before the first word |
| Plain (unquoted) values | do not start with a YAML indicator, `---` or `...`; allowed starts are also `-` before a letter, digit, `-`, `.`, `/` or `_` (`--flag`, `-5`) and `:` before a letter or digit (`:8080`); no tab, `: ` or ` #` inside and no colon at the end; may be folded over several lines, of which none is empty or starts with `?` or `#` |
| Plain keys | start with no indicator, so not with `-` or `:` either; no boolean, number (also with `_` in it), null or `<<` |
| Booleans | a plain value only as `true` or `false` |
| Comments | on their own line or behind a blank |

Refused is everything else, among it: anchors, aliases, merge keys, tags, directives, explicit keys (`?`), flow mappings
with entries (a whole object as JSON too), every other flow sequence, folded block texts (`>`), `...` lines, plain
`yes`, `no`, `on`, `off`, `y`, `n` and `True` (go-yaml reads a boolean, YAMLDotNet a text), and a key text twice in a
mapping. Refused anywhere in the text are control characters, a byte order mark and line breaks other than LF and CRLF.

The type of a plain value is not compared: a number stays its text here (`0644`, `1e3`). No check reads a number.

**When a chart is refused.** The refusal comes before the checks that judge the content
(`RenderedOutputUnreadableException`, `Rendered output refused the deploy of ...`; in `Enforce` the allow-list rule
`WorkloadAllowList:RenderedManifest` refuses it first). It names the chart, the document, the line in the manifest or
hook and the form, never a value: `the rendered manifest cannot be read as YAML: document 3, line 41: a flow mapping with entries`. `helm template`
with the same values shows the line. Then, in the chart:

- write a mapping in block style instead of `{a: b}`, and a list in block style or with every item quoted;
- pass a text from the values through `quote` or `toYaml`, never bare;
- write out anchors and aliases, and use `|` instead of `>`;
- put JSON into a quoted text (`toJson | quote`) or a literal block.

**A new chart of our own** has to keep to the table as well, hooks included, for an agent host also test hooks. Its author renders
it with `helm template` for the default values, for every switch turned on and off, and with annotations, node selectors
and arguments that go through `toYaml`, and compares the output with the table. A deploy to a local cluster shows the
message above for the first form that does not fit. Scaffolds often contain the usual offenders: `{{ .Values.x }}`
without `quote`, `command: [sh, -c]` and `metadata: {name: x}`.

`toYaml` quotes by itself what would be read as a boolean, a number, a date, null or an empty text, and texts with `: `,
` #`, a blank at the edge or most indicators at the start. It folds long texts, and it writes several lines as a literal
block and texts with tabs or emoji in double quotes. All of that is accepted. It does not quote, and the author has to:

| `toYaml` output | What to do |
|---|---|
| a value that starts with `?`, or with `:` or `-` before another character than named above | `quote` it |
| a folded text with a word that starts with `?` at the start of a line | `quote` gives one line |
| a key that starts with `-`, `:` or `?`, or holds a word that starts with `*` | write the key in the template with `quote` |
| a key longer than 128 characters or with a line break (written as an explicit key) | write the key in the template with `quote`, up to 256 characters |
| U+2028, U+2029, and with `toJson` U+0085 and the byte order mark | encode the value (`b64enc`) |

**Measured, not proven.** The forms were chosen by reading the decoder of helm 4.2.4 (apimachinery 0.36.1,
`sigs.k8s.io/yaml` 1.6.0, go-yaml 2.4.3). On 2026-12-17 a tool outside this repository compared YAMLDotNet 18.1.0 with
helm 4.3.3 (699,868 generated and mutated texts, 222,498 of them accepted) and with the offline decoder of kubectl
(1,117 manifests with 4,991 objects, and 61,198 hook texts with unusual first lines, 1,198 of them rendered by helm,
3,368 accepted), and found no accepted text with another tree. That is a sample and no guarantee.
A new version of YAMLDotNet, or a wider subset, needs a new comparison.

An `items` list on any kind stands for its items: Kubernetes creates those, not the object around them. Each check
expands it or does not count it, see the section of the check. The write mode, type roles, read guard and MCP server list
checks judge every object of an `items` list, at any depth. They judge the containers of a hook like those of the
manifest, so a hook Job of a mesh adapter has to carry the same variables; a hook alone proves nothing for a manifest
without containers.

A workload's `ValuesYaml` (`WorkloadTenantValueKeys`) is input for helm, not rendered output: helm merges the documents
between its `---` lines, and the check judges every document YAMLDotNet finds, which includes those, also behind a NUL
helm does not notice.

Tests: `RenderedManifestDocumentsTests.cs` (documents, hooks), `RenderedManifestFormsTests.cs` (forms),
`QuotedManifestKeysTests.cs` (quoted keys).

### What the mode checks judge

`WorkloadWriteModeBound` (write mode, type roles mode, read guard) and `WorkloadMcpServerAllowListProof` judge the same
containers: the `containers` list of every mapping that has one, in the manifest and in every hook except test hooks. The
kind does not matter, so a ReplicationController or a custom resource with a pod template counts like a Deployment. A list
item without its own apiVersion and kind refuses the release, as in `WorkloadSecretReferences`.

| Setting | Variables that are held to the cluster's value |
|---|---|
| The three modes | Every name the adapter binds to the setting: any case, `__` or `:`, with the prefix `OCTO_`, `DOTNET_` or `ASPNETCORE_` or without one. Every entry has to reach the bound, also one that a later entry or the exact name overrides: a lower default before a higher override is refused. The operator does not work out which entry wins. (.NET applies the prefixes in a fixed order and `OCTO_` wins; undefined is only the order of names that differ in case.) Under `Enforce` the exact name has to be there as well. |
| The MCP server list | `OCTO_ADAPTER__MCPSERVERALLOWLIST` in any case, with `__` or `:`. The adapter reads the list from that variable only. |

A variable from `valueFrom` is refused. So is an `envFrom` source that the release renders and that carries one of these
names, prefix included.

Known limitations:

- Init containers are not judged. They are helpers that run no engine and carry none of the variables, so a cluster in
  `Enforce`, where every container has to carry the mode, would refuse every chart with one.
- Only `containers` lists are read. A container under another key, such as the singular `container:` or the `steps` of a
  custom resource, and a pod template inside a text (an annotation, a ConfigMap, a field that holds YAML or JSON) are not
  judged.
- An `envFrom` source the release does not render is unknown to the operator. It is refused where the rules above refuse
  `envFrom` as such (a container without the mode variable; the list on a chart that hosts the MCP nodes), otherwise it
  is not reported.
- The checks read environment variables only. A setting in `command` or `args` or in a mounted configuration file is not
  judged.
- So a container that carries the exact variable with a sufficient mode can still run with a lower one, through another
  name of the setting in an `envFrom` source outside the release, or through `command` or `args`.

Tests: `ModeCheckCoverageTests.cs` (objects and names), `RenderedAdapterChartTests.cs` (the output of `helm template` for
the octo-mesh-adapter chart).

## Workload Allow-List: the Operator's Second Gate

AB#10274 piece C. The communication controller checks the values a tenant sets (pieces B and D, controller
`WorkloadAllowList`). A chart can still compose an image the values do not name (`{{ .Values.reg }}/{{ .Values.repo }}`,
a sub-chart default, a hook), render an object into another namespace, or render a cluster-scoped object. The operator
therefore checks exactly what helm applies, on its side of the wire, with its own copy of the same list
(`WorkloadAllowListOptions`, section `WorkloadAllowList`, see [configuration.md](configuration.md#workload-allow-list)).

**Invariant.** Every `helm upgrade --install` of a workload (deploy, reconciliation, pending re-dispatch) is preceded
by these checks, in `Reconcilers/WorkloadAllowList.cs`:

| Rule | What is checked | When |
|---|---|---|
| `WorkloadAllowList:HelmRepositories` | The workload's repository URL, normalised like the controller (scheme and host lower case, default port and trailing slash dropped; user info, query or fragment never match). | Before the secret, `helm repo add` and every helm run. |
| `WorkloadAllowList:ImageRegistries` | Every value of a key `image` in every object of the manifest and of every hook (containers, initContainers, ephemeralContainers, CronJob and Job templates, custom resources), and image volumes (`image.reference`). By Docker's reference rules: no registry means `docker.io`, one segment means `docker.io/library/…`, a first segment with a dot, a port, `localhost` or an upper-case letter is the registry; matching on segment boundaries. A reference that is no valid reference is refused. ConfigMaps and Secrets carry no pod specs and are skipped. | After the dry run, before the real install. |
| `WorkloadAllowList:TargetNamespace` | No `metadata.namespace` other than the workload's namespace. | Same. |
| `WorkloadAllowList:ClusterScopedCharts` | No cluster-scoped object unless (repository, chart) is on `ClusterScopedCharts`. The scope comes from API discovery (`IDeploymentSiteKubernetesGateway.IsNamespacedKindAsync`); a kind whose scope cannot be determined counts as cluster-scoped. The `crds/` files of the chart (from `chart.files` of the dry run) and of its sub-charts (from `helm show crds`) count as cluster-scoped objects too, and an unlisted chart is installed with `--skip-crds` in every mode, see [Files under crds/](#files-under-crds). | Same. |
| `WorkloadAllowList:RenderedManifest` | The release the dry run printed (helm leaves out an empty manifest and empty hooks: that is an empty release; output that is no release at all fails the deploy in every mode, as any failed dry run does); the text [can be read like Kubernetes reads it](#reading-rendered-output-like-kubernetes); every document is a Kubernetes object with apiVersion and kind; no YAML merge key, no explicit tag on a value (other than `!!str`), no tag on a key and no key text twice in one mapping - each of which the Kubernetes decoder reads differently than YAMLDotNet (there the last of two keys wins); within size limits. Any object with a non-null `items` key is a list for apimachinery, whatever its kind, and helm applies the items instead of the envelope: each item is checked as an object of its own, and an `items` that is no list of objects is refused. | Same. |

Hooks whose every event is a test event (`test`, `test-success`, `test-failure`) are not checked: they run only on
`helm test`, which the operator never calls. Every other hook is.

**Modes.** `Audit` (the default, also when the mode is unset) refuses no deploy by these rules and logs each violation as
`Workload allow-list (Audit): workload '…' (rtId …, tenant '…', release '…') would be refused in Enforce - <rule>: <detail>`.
`Enforce` throws `WorkloadAllowListException`; its message names every rule (at most ten, then a count) and becomes the
workload's deploy status. Any mode text other than Audit or Enforce stops the operator at start. Logs and messages
carry rule, object, image and namespace names only, never values or the manifest; a failed dry run drops helm's stdout
for the same reason (it is the rendered release, Secrets included).

**Same chart.** Every deploy downloads the chart once (`helm pull`), and the dry run, the checks and the real install use
that archive. A repository that serves other content under the same version, a chart published in between, or an index
refreshed by a concurrent deploy does not change what is installed. A second dry run on the newest chart (the MCP server
allow-list exception) downloads that chart again and installs the second archive.

**Not covered (residual for piece E, admission and RBAC).** Pod privileges, hostPath, and a chart whose rendering is not deterministic between the
dry run and the install: `lookup` results that change in between, or `rand*`, `now` or `uuidv4` reached through `tpl`. A release already running is not torn down when a cluster flips to Enforce; its next helm run is checked.
Images under keys other than `image` in custom resources are not seen.

Tests: `Reconcilers/WorkloadAllowListTests` (one per abuse case of the invariant), `Reconcilers/WorkloadReconcilerTests/WorkloadAllowListGateTests`
(where the gate sits, Audit and Enforce), `Options/WorkloadAllowListOptionsBindingTests`, the dry-run cases in
`Helm/HelmRunnerTests`, and the opt-in kind suite `E2E/WorkloadAllowListKindE2ETests` (see [e2e-kind-tests.md](e2e-kind-tests.md)).
