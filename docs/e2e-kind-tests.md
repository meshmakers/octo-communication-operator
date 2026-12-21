---
description: "The kind-cluster suites - adapter pools without helm, scaled redeploy and controller-restart redispatch with it - what each proves, how to run them."
applies_to: tests/CommunicationOperator.Tests/E2E/**
---

# Kubernetes End-to-End Tests

## Kubernetes End-to-End Tests

Three suites. `AdapterPoolKindE2ETests` (below) substitutes helm; `ScaledWorkloadRedeployKindE2ETests`
(further down) needs the real binary because the defect it proves is in the apply;
`ControllerRestartRedispatchKindE2ETests` also runs real helm (see [reconcilers.md](reconcilers.md)).

`tests/CommunicationOperator.Tests/E2E/AdapterPoolKindE2ETests` runs the adapter-pool paths against
a **real apiserver**. Six tests:

| Test | What only a real cluster can show |
|---|---|
| `AdapterPool_ScalesOneToThreeAndBackToOne` | A merge patch either moves `spec.replicas` on the live object or it does not; `status.replicas` is the ReplicaSet controller agreeing. |
| `DeletingTheLendingTenantsDeploymentSite_GarbageCollectsTheDeploymentSite` | The GC removes the pool when its tenant's CR goes. |
| `CrossNamespaceOwner_DestroysTheDeploymentSiteWhileItsOwnerIsStillAlive` | 🔴 The fact the operator's cross-namespace refusal exists for: a cross-namespace owner reference destroys a live pool *without* its owner being deleted. Asserts the GC's own `OwnerRefInvalidNamespace` event, so the test cannot pass on an unrelated deletion. |
| `DeployingADeploymentSiteIntoAPlatformNamespace_WritesNoOwnerAndTheDeploymentSiteSurvives` | The operator declines to write one against that same apiserver, and the pool is still there afterwards. |
| `Scale_MovesItsOwnReleaseAndLeavesAnotherTenantsDeploymentSiteWhereItWas` | 🔴 The scale and owner-stamp paths both select on `app.kubernetes.io/instance={release}`. A selector that matches too broadly does not fail to scale — it resizes *another tenant's* pool, in a namespace that by design holds many tenants' pools. Only a real apiserver evaluates the selector. |
| `DeletingTheLendingTenantsDeploymentSite_AlsoCollectsTheReleaseSecret` | 🔴 The release Secret is the *other* dependent, reached by a different path — its owner reference is set at creation, not patched on after the install. It is also the one that matters if the net fails: a Secret outliving its tenant is credential material with nothing left to own it. |

```bash
OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind \
  dotnet test --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj \
  -c DebugL -- --treenode-filter "/*/*/AdapterPoolKindE2ETests/*"
```

🔴 `--treenode-filter`, **not** `--filter`. Under this repo's Microsoft.Testing.Platform runner
`--filter` is accepted, matches nothing and exits **5** with "no tests were run" — which reads like a
broken environment rather than a wrong flag.

🔴 **What the last test pins, measured rather than assumed.** Deleting the namespace guard in
`TryResolveDeploymentSiteOwnerReferenceAsync` alone does *not* fail it: the CR lookup and the owner-reference
write both take the same `ns`, so the lookup just moves to the platform namespace and finds nothing.
The guard is defence in depth — the load-bearing protection is that those two namespaces are one
variable. The regression the test does catch is repointing the lookup at `_options.DeploymentSiteNamespace`
(which the guard's own warning text invites) while the write stays on `ns`.

Without `OCTO_OPERATOR_E2E_KUBECONTEXT` all six tests report as **skipped**, never as passed — a green
run on a machine with no cluster would be a lie about what was verified. The context needs the
`deploymentsites.octo-mesh.meshmakers.io` CRD installed (the `octo-mesh-crds` chart) and
permission to create namespaces; everything is created in and cleaned up from `octo-deployment-site-e2e` and
`octo-deployment-site-e2e-platform`.
Helm is deliberately not in the loop: a
directly created Deployment carrying the release's `app.kubernetes.io/instance` label is exactly
the shape the scale path selects on.

## Suites that run helm

Three suites run the real helm binary: `ScaledWorkloadRedeployKindE2ETests` (this section),
`ControllerRestartRedispatchKindE2ETests` (see [reconcilers.md](reconcilers.md), idempotent dispatch) and
`WorkloadAllowListKindE2ETests` (below).
`tests/CommunicationOperator.Tests/E2E/ScaledWorkloadRedeployKindE2ETests` needs it because of the defect itself: a server-side-apply field-ownership conflict exists only where there is
an apply, so a substituted helm cannot produce one. Two tests —
`ScaledWorkload_Redeploys_AndStaysAtItsScaledSize` (install → `ScaleAsync` → **reproduce** the
unpinned failure → deploy through the reconciler and require `deployed` with the scaled size intact)
and `HibernatedWorkload_Redeploys_AndStaysDown` (which fails if the hibernation branch stops coming
first, because the live rule declines to pin a live 0).

```bash
OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind \
  dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj \
  -c DebugL --no-build -- --treenode-filter "/*/*/ScaledWorkloadRedeployKindE2ETests/*"
```

What `ScaledWorkloadRedeployKindE2ETests` needs and does:

- Needs **helm ≥ 4** on PATH as well as the cluster, and skips otherwise: Helm 3 applies client-side,
  has no notion of field ownership, and would report this defect fixed on a build that still has it.
- Writes its own two-file chart to a temp directory — one Deployment whose `spec.replicas` comes from
  `replicaCount`, which is the entire collision — and wraps the real `HelmRunner` to skip the
  repository registration and point the chart reference at that directory. A repository is how a
  chart is fetched, not how it is applied, so neither substitution touches what is under test.
- Hands the kubectl context to helm through `HELM_KUBECONTEXT` (the reconciler's arguments carry no
  `--kube-context`), and uses `octo-scaled-redeploy-e2e` so it cannot collide with the suite above.
- No CRD needed: it deploys a workload, not a `DeploymentSite`.

`ControllerRestartRedispatchKindE2ETests` differs: it skips only without `OCTO_OPERATOR_E2E_KUBECONTEXT`
(`ControllerRestartRedispatchKindE2ETests.cs:60-65`, not on the helm version) and uses the namespace
`octo-redispatch-e2e`.

## Workload allow-list against real helm output

`tests/CommunicationOperator.Tests/E2E/WorkloadAllowListKindE2ETests` (AB#10274 piece C) runs the reconciler in mode
Enforce with the real helm 4 binary and real API discovery. Its chart composes the image from its own values, which
the controller's check of the values cannot see, and can render a ConfigMap into `kube-system` and a ClusterRole. An
allowed image deploys; a composed foreign image, a foreign namespace and a cluster-scoped object are each refused with
their rule, and leave no release and no workload Secret behind (the dry run only renders; nothing is created).

```bash
OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind \
  dotnet test --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj \
  -c DebugL -- --treenode-filter "/*/*/WorkloadAllowListKindE2ETests/*"
```

Everything lives in `octo-allowlist-e2e`. Without the variable the tests report as skipped.

## Generic app chart with a config file and secret values

`tests/CommunicationOperator.Tests/E2E/GenericAppChartKindE2ETests` deploys the `octo-mesh-app` chart of octo-helm-core
through the real reconciler and helm, with a config file and secret values in the shape the communication controller
sends for a workload's `ConfigFile`. Three tests:

| Test | What it shows |
|---|---|
| `SecretValues_AreInTheOperatorSecretOnly_AndThePodGetsConfigSecretsAndVolume` | Deployed with the validator, so the hook ConfigMap and Job run. The clear-text secret (and its plain SHA-256) is in no ConfigMap (also sampled while the hook runs, before helm deletes the hook ConfigMap), `helm get values --all`, `helm get manifest`, `helm get hooks`, `helm history` (the desired-state stamp), pod or Deployment, and in no log line of the reconciler, the helm runner or the helm process; the operator Secret holds it; the pod starts only with the config file, the secret env variable and the secret file present; the PVC exists and the strategy is `Recreate`. |
| `ChangedConfigOrSecret_RollsThePod_AnUnchangedRedeployDoesNot` | A redeploy with the same values keeps the pod; a changed config changes `checksum/config` and rolls the pod; a changed secret changes `checksum/secrets` and rolls it. |
| `ConfigTheValidatorRefuses_FailsTheRollout_AndThePreviousReleaseKeepsRunning` | The chart's pre-upgrade hook Job runs the validator on the new config and fails, so helm aborts before the Deployment changes and rolls back: the newest revision is `deployed`, the very same pod (same UID, also with persistence, strategy `Recreate`) still runs, the ConfigMap holds the earlier config and the failed hook Job is kept for diagnosis. |

```bash
OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind \
  dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj \
  -c DebugL --no-build -- --treenode-filter "/*/*/GenericAppChartKindE2ETests/*"
```

Needs helm 4, the image `busybox:1.36` and the chart: `OCTO_OPERATOR_E2E_APP_CHART`, else
`octo-helm-core/src/octo-mesh-app` found in a folder above the test assembly (a lane or the monorepo layout).
Everything lives in `octo-generic-app-e2e`. Without the variable or the chart the tests report as skipped.
