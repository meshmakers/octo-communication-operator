---
description: "The /operatorHub SignalR connection: lifecycle, deployment-site registration retry, reverse-sync, the access token and the test seams."
applies_to: src/CommunicationOperator/Services/**
---

# Operator Hub Connection - Design Notes

`DeploymentSiteService.UnRegisterDeploymentSiteAsync` (called from `DeploymentSiteController.DeletedAsync`) treats any `HubException` from the controller-side `UnregisterDeploymentSiteOperatorAsync` call as a **soft failure** and only logs it. Reason: the CR is already gone when `DeletedAsync` fires, and during the tenant-delete cascade the tenant itself no longer exists at the controller — so the unregister roundtrip will respond with `TenantException`. Re-throwing would put the entity back in the KubeOps retry queue forever. The local connection is still stopped and the deployment site removed from `_deploymentSites` regardless.

## OperatorHubService Lifecycle (Central + Edge)

`OperatorHubService` (a `BackgroundService`) opens a SignalR connection to the Controller's `/operatorHub` **whenever `OPERATOR__COMMUNICATIONCONTROLLERURI` is configured** — required in both central and edge modes. Without this connection the operator's `IOperatorHubInvoker.RegisterDeploymentSiteAsync` no-ops, and deployment sites registered through `DeploymentSiteController.ReconcileAsync` never reach the controller (the entity stays at `Unregistered` in the Studio UI). The previous early-return on `!AutoManageDeploymentSites` was the cause of the regression where edge-cluster deployment sites showed up as Unregistered indefinitely.

`OPERATOR__AUTOMANAGEDEPLOYMENTSITES` is now a narrower flag — it only gates the **side effect of auto-creating / -deleting `DeploymentSite` CRs** in response to controller broadcasts:

- `AutoManageDeploymentSites=true` (central): `DeploymentSiteDeployedAsync` → `DeploymentSiteManager.CreateDeploymentSiteAsync` (creates the CR + broker secret, idempotent). `DeploymentSiteUndeployedAsync` → `DeleteDeploymentSiteAsync`. `RegisterOperatorAsync()` on (re)connect also fans out `CreateDeploymentSiteAsync` for every already-deployed deployment site.
- `AutoManageDeploymentSites=false` (edge): `DeploymentSiteDeployedAsync` / `DeploymentSiteUndeployedAsync` log + return without touching `IDeploymentSiteManager`, **and** the `RegisterOperatorAsync()` reconnect fan-out is gated by the same flag. The latter gate is load-bearing: without it, every edge-operator pod restart would materialize a CR + broker secret for every Cloud deployment site the controller knows about, and the operator would then `RegisterDeploymentSiteAsync` them — putting workload-deploy events on a route that also lands on the edge cluster. CRs on the edge cluster are managed manually or by an external system.

Either way, the workload-deploy path (`WorkloadDeployedAsync` → `WorkloadReconciler.DeployAsync`) and the deployment site register/unregister round-trip from `DeploymentSiteController.ReconcileAsync` go through the same SignalR client.

The connection is auto-reconnecting via `OperatorHubClient`. **No exception escapes a hub callback** in `OperatorHubService`: each one logs it, and where the callback has an acknowledgement (`WorkloadDeployedAsync`, `ScaleWorkloadAsync`) the failure is reported in it. An escaped exception would cost the acknowledgement and leave the workload pending at the controller. Each callback has a swallowed-exception test (`Services/OperatorHubServiceTests/`).

## Deployment-Site Registration Retry Loop

A deployment-site registration the **controller rejects while the SignalR connection
stays alive** used to be logged and forgotten: the reconnect callback is the
only re-registration trigger, and it only fires when the connection drops.
Observed on a production cluster: all pods restarted together, the operator reconnected
while the controller's CkCache was still importing tenant models,
`RegisterDeploymentSiteAsync` threw `CommunicationRepositoryException` once — and the
deployment site stayed orphaned until the next pod restart. The controller then dropped
every workload deploy/undeploy for that deployment site ("No operator currently owns
deployment site ...", queued controller-side).

`OperatorHubService.RetryDeploymentSiteRegistrationLoopAsync` closes the gap:

- Started once in `ExecuteAsync`, runs for the service lifetime, cadence
  `OperatorOptions.DeploymentSiteRegistrationRetrySeconds` (default 2 since AB#10423,
  before 30; fractional values allowed for tests, `<= 0` disables with a warning).
- It also registers sites whose first registration never reached the controller (the
  connection was still connecting) and sites a tenant pre-update unregistered. Its log
  line reads "Registered deployment site … from the registration retry loop (n failed
  retry attempt(s) before)"; the old "Recovered registration … after an earlier failure"
  sent the AB#10423 diagnosis the wrong way.
- Each tick (only while `client.IsAlive`): registers every owned deployment site with
  `IsRegistered == false`, flips the flag on success, and fires the per-site
  reverse-sync (`ReportDeployedDeploymentSiteAsync`) so a drifted `DeploymentState` is
  restored. Failures are logged and retried on the next tick.
- The reconnect callback now calls `DeploymentSiteService.ResetRegistrationState()`
  **before** replaying registrations — a deployment site registered on a previous
  connection that fails re-registration would otherwise keep a stale
  `IsRegistered=true` and be invisible to the retry loop.

Registration is idempotent on the controller (`RegisterDeploymentSiteForConnection`
is a set-add; the state write is guarded), so a retry racing a reconnect
replay is harmless.

**Back-off and tenant updates.** On a shared test cluster (2026-11-02) a central
operator registered the deployment site of a deleted scratch tenant
every 30 s for hours — one controller ERROR
(`TenantException: Tenant ... does not exist`) per attempt. Cause:
`DeploymentSiteService.PreUpdateTenantAsync` (controller pre-update event, sent
when `Delete --disable-features` disables communication) removed the tenant's
entries from the in-memory registry, waited 5 s and re-added them. The
DeploymentSite CR finalizer ran during the wait, found nothing to remove, and
the entry of the deleted site came back as a zombie no CR backed. Since then:

- `PreUpdateTenantAsync` unregisters at the controller but **keeps** the local
  entries; only the CR finalizer (`UnRegisterDeploymentSiteAsync`) removes an
  entry. After the wait (`PreUpdateReRegisterDelay`, 5 s) it re-registers only
  entries still in the registry. A failed re-registration is a WARN and is left
  to the retry loop (no exception, no ERROR).
- The retry loop backs off per deployment site: after the n-th consecutive
  rejection the next attempt waits `interval x 2^(n-1)` (2 s, 4 s, 8 s … at the
  default), capped at `DeploymentSiteRegistrationRetryMaxSeconds` (960 s = 16 min,
  `OperatorHubService.RegistrationBackoff`).
- During the pre-update wait the site's next retry attempt is set to the end of the
  wait, so the retry loop no longer re-registers the site a moment after the
  unregister (AB#10423).
  Success and a connection drop (`ResetRegistrationState`) reset the back-off.
  The WARN names the failure count and the hint to delete the DeploymentSite CR
  when the tenant or site was deleted.
- An in-memory zombie from an older operator version disappears with a pod
  restart (`kubectl -n <ns> rollout restart deployment/<operator>`) or the next
  operator rollout.

Tests: `Services/OperatorHubServiceTests/RegistrationRetryTests` —
rejected-on-connect recovers via retry, recovery fires the per-site
reverse-sync, connect callback resets registration state, `<= 0` disables
the loop; `RegistrationBackoffTests` — back-off steps and cap, connect retry
delays, a rejected registration with the default options is retried within seconds.

## Hub Handlers and the Workload Queue

The SignalR client runs the hub handlers of one connection **one after the other**,
each awaited before the next message is read. Until AB#10423 `WorkloadDeployedAsync`
awaited the whole helm install inside the handler (~45 s for a Mesh Adapter). On a
shared test cluster (2026-12-02) a burst of 27 adapter upgrades kept a new tenant's
`DeploymentSiteDeployed` waiting for 6.5 min: the controller had sent it at once, but
the operator read it only after the burst; until then the controller queued the new
tenant's workloads ("No operator currently owns deployment site …").

Since then:

- **Site messages run on the handler, never behind helm.** `DeploymentSiteDeployedAsync`
  (CR create) and `DeploymentSiteUndeployedAsync` (CR delete) are short and run directly;
  the CR reconcile registers the site within seconds.
- **Workload commands go into the workload queue** (`KeyedWorkQueue`): deploy, undeploy
  and scale return at once. The key is the helm release, so the commands of one release
  run strictly in the order the controller sent them and never two at once; different
  releases run in parallel, at most `WorkloadCommandConcurrency` (default 4).
  `helm repo add`/`repo update` run one at a time (`HelmRunner`).
- **New sites take the priority lane.** Workloads of a new site start before every waiting
  upgrade, and one slot of the concurrency is kept for them, so a new tenant's first adapter
  starts as soon as its site is owned. A site is new for 10 min
  (`OperatorHubService.NewSitePriorityWindow`) after the controller sent
  `DeploymentSiteDeployed`, after its CR was created from the deployed-site list of a
  (re)connect (also the first connect after an operator restart), or after the creation time
  of its DeploymentSite CR (a CR the replaced pod created just before).
- **Tenant pre-updates run in their own queue**, one at a time per tenant, so their 5 s
  wait never holds back the connection.
- A site whose CR cannot be created on (re)connect no longer stops the CRs of the other
  sites or the registration replay.
- The connect loop retries after 2 s, 4 s, 8 s, 16 s, then every 30 s (before: 30 s).

Known limitation: a site undeploy no longer waits for workload undeploys still queued
for that site; the CR can be deleted before their `helm uninstall` runs (the uninstall
of an already removed release is a success).

Tests: `Services/KeyedWorkQueueTests` (order per key, concurrency, priority lane,
failure isolation), `Services/OperatorHubServiceTests/SiteOwnershipDuringWorkloadBurstTests`
(a site sent behind 24 installs, one created while the operator reconnects and one created
while the operator restarts, is owned within 5 s and its adapter installs within 30 s; a site
whose CR the replaced pod created keeps the priority lane, an old CR does not; a burst never
runs two helm operations on one release and keeps the concurrency bound). Counter-check: with the handler awaiting
the queue again, the first test fails (site owned only after 10 s and more).


## Reverse-Sync on Reconnect

After the operator has re-registered every owned `DeploymentSite` CR
with the controller (the `RegisterDeploymentSiteAsync` loop in `onReconnect`), a
**Cloud operator** (`AutoManageDeploymentSites=true`) follows up with one call to
`IOperatorHub.ReportDeployedStateAsync(reports)` carrying the set of
deployment sites it currently has CRs for. The controller restores
`DeploymentState=Deployed` on any deployment site whose state drifted while the
operator was offline (e.g. controller restart between deploys lost the
in-memory `OperatorConnectionManager` tracking) and rebuilds the
per-connection deployment site registration so undeploy fan-out keeps working.

**Two coupled paths run the reverse-sync:**

1. **Bulk on reconnect** (`OperatorHubService.onReconnect`): captures
   the snapshot of `DeploymentSiteService.GetDeploymentSites()` when the SignalR connect
   callback fires and sends them all in one call. Works for the
   *controller-restart* case where the operator's KubeOps cache was
   never torn down — every CR is in `_deploymentSites` by the time the callback
   runs.
2. **Per-site on register** (`DeploymentSiteService.RegisterDeploymentSiteAsync` →
   `IOperatorHubInvoker.ReportDeployedDeploymentSiteAsync`): every CR reconcile
   that registers a deployment site also fires a single-site reverse-sync. Closes
   the *operator-restart* race where KubeOps populates `_deploymentSites`
   AFTER the bulk callback already ran: CRs discovered later than the
   snapshot would otherwise miss their restore window and stay stuck
   at whatever drifted state the controller had on them. Per-site is
   idempotent on the controller side (restore-only-when-changed) so the
   double coverage doesn't spam audit events.

Gating:

- `AutoManageDeploymentSites=false` (edge): the operator skips the call entirely.
  The controller-side handler rejects edge operators with a typed
  `HubException` anyway — skipping at the source avoids an avoidable
  error audit event on every reconnect.
- Owned-site list empty (fresh install): skip the call. Sending an
  empty report is a valid no-op on the controller but adds round-trip
  cost and log noise.
- Call failure (e.g. controller on an older build that doesn't know
  the contract): logged at warning, **not propagated**. Self-healing is
  best-effort — the next deploy/undeploy event will write the correct
  state regardless.

Workloads are **not yet covered** by the reverse-sync: the operator has
no persistent helm-release-to-workload-rtId mapping that survives a pod
restart, so each deployment site report ships with an empty `WorkloadRtIds[]`. The
controller-side restore handles empty lists cleanly. Future work: track
workload rtIds via a label on the helm release secret (helm 3.13+
`--labels`) or on the operator-owned `{release}-octo-secrets` Secret so
the operator can read them back at startup. See
`docs/DEPLOYMENT-MANAGEMENT-CONCEPT.md` for the contract details.

Tests:
- `Services/OperatorHubServiceTests/ReverseSyncTests` — Cloud with owned
  deployment sites sends report, edge does NOT call, empty owned-site list skips
  the call, `ReportDeployedStateAsync` failure is logged but doesn't
  crash the connect callback.


## Operator Hub Authentication

The operator obtains its own client-credentials access token and presents it on the `/operatorHub`
connection. Four pieces, in the order the token travels:

1. **`OperatorOptions.Authentication`** (`OperatorAuthenticationOptions`: `IssuerUri`, `ClientId`,
   `ClientSecret`, `TenantId`; env `OPERATOR__AUTHENTICATION__…`). `IsEnabled` is
   `IssuerUri && ClientId` — the secret is deliberately not part of the check, so a confidential
   client with a missing secret fails loudly at the token endpoint instead of silently degrading to
   an anonymous connection that looks healthy until the gate is armed.
2. **`ConfigureOperatorAuthenticatorOptions`** (`IConfigureOptions<AuthenticatorOptions>`) projects
   that onto the SDK's `AuthenticatorOptions`, which `AuthenticatorClient` reads. An
   `IConfigureOptions` rather than an inline delegate in `Program.cs` so the projection — above all
   `TenantId`, whose loss produces an `invalid_request` from the identity service that points nowhere near the mapping
   — is pinned by a test.
3. **`OperatorAccessTokenService`** (`BackgroundService`) requests the token
   (`ApiScopes.OctoApiFullAccess`, `DefaultScopes.None` → exactly `octo_api`, no `offline_access`)
   and writes it into the singleton `IServiceClientAccessToken`.
4. **`OperatorHubClientFactory`** hands that *same instance* to `OperatorHubClient`. The SDK reads it
   through `HttpConnectionOptions.AccessTokenProvider` on every connection attempt, so a refresh
   reaches the next (re)connect with no notification path. The old per-client
   `new ServiceClientAccessToken()` was unreachable by construction.

🔴 **Unconfigured is a supported state and must stay one.** Every operator in the estate runs without
these keys today. Without a client id the service logs one warning, never calls the authenticator,
and the access token stays null — which makes the SDK send no `Authorization` header and no
`access_token` query parameter at all, i.e. exactly today's connection. A hard requirement here would
take down the control plane for all workload management on upgrade, which is the outage the controller-side gate, rolled out in log-only mode first, exists to avoid.

🔴 **`TenantId` is an identity decision, not an address.** The operator is tenant-crossing; the hub is
not tenant-scoped (`SystemCommunicationApiPolicy` is a plain `scope=octo_api` check and never asks
which tenant the caller is in). The value picks which tenant's `ClientStore` resolves `ClientId`.
Register the client in the **system tenant** (`OctoSystem` by default) and name it here: the
operator's authority is system-level, and pinning it to a managed tenant lets a tenant delete take
the whole fleet's credential with it. Omitting it is only safe for a provably unmirrored client
(the identity service refuses a no-`acr_values` request outright once the id is ambiguous), so the service warns
at startup when a client id is configured without one.

**Renewal.** A live SignalR connection is authorized once, in `OnConnectedAsync`, and the controller
does not set `HubOptions.CloseOnAuthenticationExpiration` — expiry does not drop an established
connection. The *re*connect is the exposure, and operators reconnect routinely (controller rollout,
node drain, network blip, SDK watchdog). Hence the refresh loop: replace the token
`RefreshSkew` (5 min) before its own `exp`, retry every `RetryInterval` (30 s) after a failure, and
**keep the previous token on failure** — it is no less usable than none, and dropping it would
guarantee a refusal for what is usually a transient identity blip. The first acquisition runs inside
`StartAsync`, before `base.StartAsync`; hosted services start sequentially and this one is registered
before `OperatorHubService`, so the first hub connection already carries a token rather than racing
it.

⚠️ **Rollout order.** Operators with credentials first; read the controller's `LogOnly` inventory
until no operator connection is reported as failing `SystemCommunicationApiPolicy`; only then set
`OCTO_OPERATORHUBAUTHORIZATION__MODE=Enforce` on the controller.

Tests: `Services/OperatorAccessTokenServiceTests` (token published into the shared access token,
scope shape, unconfigured never calls the authenticator, valid token not re-acquired, refresh-window
replacement, failure keeps the previous token, tokenless response not published, `StartAsync`
acquires before returning in both configured and unconfigured shapes),
`Services/OperatorHubClientFactoryTests` (+ `ConfigureOperatorAuthenticatorOptionsTests`) and the
`Authentication` cases in `Options/OperatorOptionsBindingTests`.


## `IOperatorHubClientFactory` — the seam for `OperatorHubClient`

`OperatorHubService.ExecuteAsync` originally `new`'d an `OperatorHubClient` directly, which made the SignalR connection logic untestable. The factory interface produces an `IOperatorHubClient` (already exposed by the SDK) and is mocked in tests. Production wiring lives in `OperatorHubClientFactory` (registered as singleton in `Program.cs`).

Tests use `client.When(c => c.EnableReconnect(...)).Do(_ => tcs.TrySetResult())` as a sync point — once `EnableReconnect` has been called, the connect callback has already finished and the service is parked in `Task.Delay(Infinite, stoppingToken)`. Asserting before that yields race conditions where the assertion runs before `ExecuteAsync` reaches the verified line.

## `IDeploymentSiteKubernetesGateway` — the seam for `IKubernetes`

`DeploymentSiteManager` originally talked directly to `IKubernetes` and used a stack of extension methods (`CustomObjects.GetNamespacedCustomObjectAsync`, `CoreV1.ReadNamespacedSecretAsync`, …). Mocking that surface is verbose because:
- the extensions delegate to nested sub-interfaces (`ICustomObjectsOperations`, `ICoreV1Operations`),
- the `Exists`-via-404 idiom requires throwing `HttpOperationException` with a fake `HttpResponseMessageWrapper`,
- assertions then have to target the underlying `*WithHttpMessagesAsync` method names rather than the readable extension API.

The `IDeploymentSiteKubernetesGateway` interface (in `Services/`) collapses that surface to the calls the operator needs: DeploymentSite and Secret exists / create / delete, the Secret creation timestamp, scaling and replica reads by instance label, and owner-reference reads and writes. The implementation `DeploymentSiteKubernetesGateway` keeps every k8s-SDK quirk (404 → `false`, extension-method routing, CRD group/version/plural constants) in one place. Add new k8s calls to the interface — don't reach back into `IKubernetes` from elsewhere.
