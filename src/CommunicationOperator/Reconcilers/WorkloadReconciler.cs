using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Common;
using Meshmakers.Octo.Communication.Operator.Diagnostics;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Services;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
/// Drives the per-workload Helm lifecycle. Owns three side effects on each
/// deploy: the operator-managed Kubernetes <c>Secret</c> for secret-flagged
/// overrides, the Helm chart repository registration, and the
/// <c>helm upgrade --install</c> call itself.
/// </summary>
public sealed class WorkloadReconciler : IWorkloadReconciler
{
    /// <summary>
    /// Charts whose templates read <c>secrets.rabbitmq</c> for the controller command bus. Only they get
    /// <see cref="OperatorOptions.BrokerPassword"/>, and a workload that gets it is judged by
    /// <see cref="WorkloadTenantValueKeys"/>. Add a chart here in the change that makes it read the value: without
    /// the entry its render fails on <c>secrets.rabbitmq must be set</c>.
    /// </summary>
    internal static readonly IReadOnlySet<string> ChartsReadingBrokerPassword =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "octo-mesh-adapter",
            "octo-loxone-adapter",
            "octo-plug-simulation",
            "octo-eda-adapter",
            "octo-mqtt-adapter",
            "octo-finapi-adapter",
            "octo-weclapp-adapter",
            "octo-modbus-plug",
            "octo-modbus-socket",
            "octo-billbee-adapter",
            "octo-dilos-adapter",
            "maco-app",
            "till-adapter",
        };

    /// <summary>
    /// Charts that declare <c>secrets.ironOcrLicenseKey</c> and can therefore consume the
    /// operator's <see cref="OperatorOptions.IronOcrLicenseKey"/> (AB#5449). Only
    /// <c>PdfOcrExtraction@1</c> needs the licence and that node ships in the mesh adapter,
    /// so exactly one chart reads the value today. Kept as a named list rather than injected
    /// unconditionally so a commercial licence key is not materialised into the Secret of
    /// every Loxone / Modbus / Zenon pod that will never run OCR.
    /// <para>
    /// ⚠️ Add a chart here when it starts hosting an OCR-capable node — and add the value to
    /// that chart's <c>secrets</c> block in the same change, since Helm ignores a value the
    /// chart does not declare and the omission would be silent.
    /// </para>
    /// </summary>
    internal static readonly IReadOnlySet<string> ChartsReadingIronOcrLicense =
        new HashSet<string>(StringComparer.Ordinal) { "octo-mesh-adapter" };

    /// <summary>
    /// Charts that declare <c>secrets.dash0WebAuthToken</c> and can therefore consume the
    /// operator's <see cref="OperatorOptions.Dash0WebAuthToken"/> — the browser-facing frontends
    /// this operator rolls out as tenant workloads. Backend charts are absent on purpose: a
    /// browser-RUM token is of no use to an adapter, and the server-side telemetry of those pods
    /// already reaches Dash0 through the operator-injected auto-instrumentation.
    /// <para>
    /// ⚠️ Add a chart here when a new browser frontend ships — and add <c>dash0WebAuthToken</c>
    /// to that chart's <c>secrets</c> block in the same change. Helm ignores a value the chart
    /// does not declare, so the omission would be silent: the app would come up with an endpoint
    /// and no token and skip telemetry, which is indistinguishable from "Dash0 is not activated
    /// on this cluster".
    /// </para>
    /// </summary>
    internal static readonly IReadOnlySet<string> ChartsReadingDash0WebAuthToken =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "meshmakers-app",
            "energy-community-app",
            "energy-landing-page",
            "cra-landing-page",
            "accounting-landing-page",
            "octomesh-website",
        };

    /// <summary>Grace window for atomic rollback after a deploy cancel,
    /// before <see cref="UndeployAsync"/> proceeds with <c>helm uninstall</c>.
    /// Helm needs a moment to mark the release as failed and drop the
    /// release lock; jumping straight to uninstall while the kill is still
    /// being acknowledged would race with the in-flight rollback.</summary>
    internal static readonly TimeSpan CancelGracePeriod = TimeSpan.FromSeconds(2);

    /// <summary>How old a <c>pending-*</c> release revision must be before its lock is treated
    /// as an orphan and cleared (AB#4894). Must comfortably exceed helm's atomic timeout
    /// (default 5 min) so a legitimately running upgrade — e.g. on the outgoing pod during a
    /// rolling operator upgrade — is never robbed of its lock.</summary>
    internal static TimeSpan StaleHelmLockThreshold { get; set; } = TimeSpan.FromMinutes(10);

    private readonly IHelmRunner _helm;
    private readonly IDeploymentSiteKubernetesGateway _gateway;
    private readonly IWorkloadDiagnosticsCollector _diagnostics;
    private readonly IServiceProvider _serviceProvider;
    private readonly OperatorOptions _options;
    private readonly IOptionsMonitor<WorkloadAllowListOptions> _allowList;
    private readonly ILogger<WorkloadReconciler> _logger;
    private readonly OperatorSecretCleanup _secretCleanup;

    // Tracks the cancellation source of every in-flight DeployAsync so that
    // a concurrent UndeployAsync for the same release can abort the running
    // helm process instead of serializing behind it (which would otherwise
    // block on helm's --rollback-on-failure wait timeout, typically 5 min).
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _inFlightDeploys = new();

    // AB#6471: single-flight bookkeeping. One entry per release that has a deploy running right now;
    // a second request for the same release either joins it (same desired state) or waits for it
    // (different desired state) instead of racing it. Guarded by _flightsGate because the
    // check-then-register must be atomic.
    private readonly object _flightsGate = new();
    private readonly Dictionary<string, DeployFlight> _deployFlights = new();

    private sealed class DeployFlight(string fingerprint)
    {
        public string Fingerprint { get; } = fingerprint;

        public TaskCompletionSource Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Salt of the in-process fingerprint of <see cref="DeployAsync"/> (joining a running deploy); it never leaves
    /// the process and never reaches a log line or helm.
    /// </summary>
    private static readonly string ProcessSalt = OperatorSecretChecksum.NewSalt();

    /// <summary>Salted HMAC of the secret-flagged entries, or null when there are none.</summary>
    internal static string? SecretsChecksum(string salt, IEnumerable<ValueOverrideDto> values)
    {
        var secretEntries = values.Where(v => v.IsSecret).ToArray();
        return secretEntries.Length == 0 ? null : OperatorSecretChecksum.Compute(salt, secretEntries);
    }

    /// <summary>Prefix of the <c>helm --description</c> text that carries the desired-state fingerprint.</summary>
    internal const string DeployStampPrefix = "octo-deploy:";

    /// <summary>
    /// The workload kinds this operator deploys with their own handling (namespace, owner reference, secret tiers).
    /// The single source of both gates: <c>OperatorHubService</c> declares exactly these to the controller (which then
    /// sends a workload of any other kind to no operator of this build), and <see cref="DeployAsync"/> refuses any
    /// other kind before a helm run.
    /// </summary>
    internal static readonly IReadOnlyList<WorkloadTypeDto> SupportedWorkloadTypes =
    [
        WorkloadTypeDto.Adapter,
        WorkloadTypeDto.Application,
        WorkloadTypeDto.AdapterPool,
        WorkloadTypeDto.AgentHost,
    ];

    /// <summary>
    /// The kinds the deploy gate admits; <see cref="SupportedWorkloadTypes"/> in production. Tests narrow it to prove
    /// that the gate follows the declaration and not the enum.
    /// </summary>
    internal IReadOnlyList<WorkloadTypeDto> DeclaredWorkloadTypes { get; init; } = SupportedWorkloadTypes;

    public WorkloadReconciler(IHelmRunner helm, IDeploymentSiteKubernetesGateway gateway,
        IWorkloadDiagnosticsCollector diagnostics,
        IServiceProvider serviceProvider,
        IOptions<OperatorOptions> options, IOptionsMonitor<WorkloadAllowListOptions> allowList,
        ILogger<WorkloadReconciler> logger)
    {
        _helm = helm;
        _gateway = gateway;
        _diagnostics = diagnostics;
        // IOperatorHubInvoker is resolved lazily to break the DI cycle:
        // OperatorHubService (the IOperatorHubInvoker implementation) depends
        // on IWorkloadReconciler (this class). Constructor-injecting the
        // invoker here would create a singleton-to-singleton cycle. Both
        // services are singletons, so the lazy lookup is cheap and runs
        // only inside DeployAsync where the watcher actually needs it.
        _serviceProvider = serviceProvider;
        _options = options.Value;
        _allowList = allowList;
        _logger = logger;
        _secretCleanup = new OperatorSecretCleanup(gateway, logger);
    }

    /// <summary>
    /// Deploys the workload exactly once per desired state (AB#6471). The controller cannot know what
    /// the operator is still doing when it restarts: it re-dispatches every workload that is still
    /// <c>Pending</c> on re-registration (AB#4894), and a deploy that finished while the controller was
    /// down reported its result into the void. Dispatch is therefore idempotent here:
    /// <list type="bullet">
    ///   <item>same release and same desired state already <b>running</b> → join it and share its outcome,
    ///   so no second helm revision and no "already in progress" error;</item>
    ///   <item>same release, <b>different</b> desired state running → wait for it, then deploy ours;</item>
    ///   <item>a <see cref="WorkloadDeployedDto.IsReconciliation"/> whose desired state helm already runs
    ///   (newest revision <c>deployed</c>, stamped with the same fingerprint) → no helm run, report
    ///   success from the actual release state.</item>
    /// </list>
    /// </summary>
    public async Task DeployAsync(WorkloadDeployedDto workload, CancellationToken cancellationToken)
    {
        // Only a kind this operator declared to the controller is deployed (one list for the declaration and this
        // gate). Any other kind - a value appended after this build, or a defined one left out of the declaration -
        // is never deployed under a default: the namespace, owner reference and secret tiers below depend on the kind.
        if (!DeclaredWorkloadTypes.Contains(workload.WorkloadType))
        {
            throw new InvalidOperationException(
                $"Workload '{workload.WorkloadName}' has the workload type {(int)workload.WorkloadType}, which this operator does not support. Nothing was installed; update the operator.");
        }

        var release = ReleaseName(workload.TenantId, workload.WorkloadRtId);
        // The fingerprint that decides joining or waiting for a running deploy of this process keys the secret values
        // with a salt that never leaves the process; the one stamped into the helm description uses the salt of the
        // release's operator Secret (DeployCoreAsync).
        var fingerprint = DesiredStateFingerprint(workload, _options, SecretsChecksum(ProcessSalt, workload.Values));

        while (true)
        {
            DeployFlight flight;
            bool owner;
            lock (_flightsGate)
            {
                owner = !_deployFlights.TryGetValue(release, out flight!);
                if (owner)
                {
                    flight = new DeployFlight(fingerprint);
                    _deployFlights[release] = flight;
                }
            }

            if (owner)
            {
                try
                {
                    await DeployCoreAsync(workload, release, cancellationToken);
                    lock (_flightsGate)
                    {
                        _deployFlights.Remove(release);
                    }

                    flight.Completion.TrySetResult();
                }
                catch (Exception ex)
                {
                    lock (_flightsGate)
                    {
                        _deployFlights.Remove(release);
                    }

                    flight.Completion.TrySetException(ex);
                    throw;
                }

                return;
            }

            if (flight.Fingerprint == fingerprint)
            {
                _logger.LogInformation(
                    "A deploy of release '{Release}' with the same desired state ({Fingerprint}) is already running — joining it instead of starting a second helm run (AB#6471)",
                    release, fingerprint);
                await flight.Completion.Task.WaitAsync(cancellationToken);
                return;
            }

            _logger.LogInformation(
                "A deploy of release '{Release}' with a different desired state is running — waiting for it before deploying {Fingerprint} (AB#6471)",
                release, fingerprint);
            try
            {
                await flight.Completion.Task.WaitAsync(cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // The earlier deploy's outcome is its own request's business; ours starts from the
                // release as that deploy left it.
            }
        }
    }

    /// <summary>
    /// Hash of everything a deploy request asks for, minus the one flag that only says <em>why</em> it was
    /// sent (<see cref="WorkloadDeployedDto.IsReconciliation"/>) — plus the operator-managed context layer,
    /// so a changed cluster default is a different desired state. Written into the helm revision
    /// description on success (readable by everyone who may read the release), so no hash in it is ever computed
    /// over a clear-text secret (AB#10378): the values of secret-flagged overrides are blanked and the repository
    /// password is left out (it fetches the chart, it is not part of the release); instead the caller passes
    /// <paramref name="secretsChecksum"/>, the salted HMAC of the secret values (<see cref="OperatorSecretChecksum"/>),
    /// so a changed secret value is still a different desired state. Truncated SHA-256.
    /// </summary>
    /// <param name="workload">The deploy request.</param>
    /// <param name="options">The operator options (context layer and cluster bounds).</param>
    /// <param name="secretsChecksum">
    /// Keyed checksum of the secret-flagged values (never a plain hash), or null when the request has none.
    /// </param>
    internal static string DesiredStateFingerprint(WorkloadDeployedDto workload, OperatorOptions options,
        string? secretsChecksum)
    {
        var normalized = workload with
        {
            IsReconciliation = false,
            RepositoryPassword = null,
            Values = workload.Values
                .Select(v => v.IsSecret ? v with { Value = string.Empty } : v)
                .ToArray(),
        };
        var json = JsonSerializer.Serialize(normalized);
        var context = WorkloadContextValuesBuilder.Build(options, workload) ?? string.Empty;
        // AB#10093: the lower bound of the default writer mode travels with --set, outside the context file; it is part
        // of the desired state, so an operator that starts passing it redeploys each mesh adapter once.
        var minimumWriteMode = WorkloadContextValuesBuilder.MinimumWriteMode(options, workload.ChartName);
        var setPart = minimumWriteMode is null
            ? string.Empty
            : "\n--set--\n" + WorkloadContextValuesBuilder.MinimumWriteModePath + "=" + minimumWriteMode;
        // AB#10577: the same for the bound of the per-type writer sets; absent while the cluster sets no mode, so an
        // operator upgrade without operator.typeRolesMode keeps every fingerprint (no redeploy).
        var minimumTypeRolesMode = WorkloadContextValuesBuilder.MinimumTypeRolesMode(options, workload.ChartName);
        if (minimumTypeRolesMode is not null)
        {
            setPart += "\n--set--\n" + WorkloadContextValuesBuilder.MinimumTypeRolesModePath + "=" + minimumTypeRolesMode;
        }

        // The same for the lower bound of the node read guard mode; absent while the cluster sets no mode.
        var minimumReadMode = WorkloadContextValuesBuilder.MinimumReadMode(options, workload.ChartName);
        if (minimumReadMode is not null)
        {
            setPart += "\n--set--\n" + WorkloadContextValuesBuilder.MinimumReadModePath + "=" + minimumReadMode;
        }

        // The MCP server allow-list travels with --set for every mesh adapter, also when empty, so an operator that
        // starts passing it redeploys each mesh adapter once and a list a workload set itself is gone.
        var mcpServerAllowList = WorkloadContextValuesBuilder.McpServerAllowList(options, workload.ChartName);
        if (mcpServerAllowList is not null)
        {
            setPart += "\n--set--\n" + WorkloadContextValuesBuilder.McpServerAllowListPath + "=" + mcpServerAllowList;
        }

        // AB#10485: the octo-ondemand pin travels in its own values file after the workload layers; absent unless the
        // activator runs under Traefik, so an ingress-nginx cluster keeps every fingerprint (no redeploy).
        if (WorkloadOnDemandIngress.Resolve(options.Ingress) is { } onDemand)
        {
            setPart += "\n--ondemand--\n" + WorkloadOnDemandIngress.ClassName + "\n" +
                       string.Join("\n", onDemand.PinnedAnnotations.Select(entry => entry.Key + "=" + entry.Value));
        }

        // AB#10485 (Tyr F1): the body-size Middleware and its pinned reference; absent with ingress-nginx and while a valid
        // activator setting is in force, so those clusters keep every fingerprint. A Traefik cluster redeploys each workload once.
        if (WorkloadTraefikBodyLimit.Resolve(options.Ingress) is { } bodyLimit)
        {
            setPart += "\n--bodylimit--\n" + bodyLimit.MaxRequestBodyBytes.ToString(CultureInfo.InvariantCulture) + "\n" +
                       bodyLimit.IngressClass + "\n" + WorkloadTraefikBodyLimit.MiddlewareName(
                           ReleaseName(workload.TenantId, workload.WorkloadRtId));
            // AB#10485 (Tyr prod-1 condition 2): the in-memory part and the streamed response of the Middleware. Part of the
            // desired state, so a reconciliation after the upgrade does not skip and server-side apply updates every
            // existing Middleware once.
            setPart += "\n--bodylimit-stream--\nmemRequestBodyBytes=" +
                       bodyLimit.MemRequestBodyBytes.ToString(CultureInfo.InvariantCulture) + "\ndisableResponseBuffer=true";
        }

        // Absent without secret values, so a workload without secrets keeps its fingerprint across this change.
        if (secretsChecksum is not null)
        {
            setPart += "\n--secrets--\n" + secretsChecksum;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json + "\n--context--\n" + context + setPart));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }

    private async Task DeployCoreAsync(WorkloadDeployedDto workload, string release, CancellationToken cancellationToken)
    {
        var ns = ResolveNamespace(workload.WorkloadType);
        var usesRandomSecretName = GetsClusterSecrets(workload, _options);
        var secretName = usesRandomSecretName ? OperatorSecretName.NewRandom(release) : SecretName(release);

        _logger.LogInformation(
            "Deploying workload: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}, workload '{WorkloadName}' (rtId {WorkloadRtId}), chart '{ChartName}:{ChartVersion}', release '{Release}' in namespace '{Namespace}'",
            workload.TenantId, workload.DeploymentSiteRtId,
            workload.WorkloadName, workload.WorkloadRtId,
            workload.ChartName, workload.ChartVersion, release, ns);

        // Per-deploy cancellation source — linked to the incoming token so
        // upstream shutdown still cancels, but also reachable from
        // UndeployAsync via _inFlightDeploys to abort a stuck install
        // without waiting for helm's atomic timeout.
        using var deployCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var deployToken = deployCts.Token;

        // Refuse to start a second deploy for the same release while one is
        // already running. The current DeploymentSiteService path is serial per
        // workload, so this should not happen in practice; the explicit
        // guard turns "what if" into a controlled failure that points at the
        // bug (instead of two helm processes fighting for the same release
        // lock).
        if (!_inFlightDeploys.TryAdd(release, deployCts))
        {
            throw new InvalidOperationException(
                $"A deploy for release '{release}' is already in progress; refusing to start a second one.");
        }

        Task? watcherTask = null;

        try
        {
            // AB#6471: a reconciliation restores what should already be running. When helm says the
            // newest revision is deployed AND that revision was stamped with this very desired state,
            // there is nothing to restore — the dispatch was only re-sent because the report of the
            // earlier deploy never reached the controller. Running helm again would add a revision
            // (and a rollout) for no change; reporting success is the reconciliation.
            // The salt of the workload's operator Secret keys the secret values of the stamped fingerprint and the
            // checksum/secrets value below; a first deploy draws a new one, which the Secret then keeps.
            string? checksumSalt = null;
            if (workload.Values.Any(v => v.IsSecret))
            {
                checksumSalt = await FindChecksumSaltAsync(ns, release, secretName,
                    new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId), deployToken)
                    ?? OperatorSecretChecksum.NewSalt();
            }

            var fingerprint = DesiredStateFingerprint(workload, _options,
                checksumSalt is null ? null : SecretsChecksum(checksumSalt, workload.Values));

            if (workload.IsReconciliation && await IsDesiredStateAlreadyDeployedAsync(release, ns, fingerprint, deployToken))
            {
                _logger.LogInformation(
                    "Release '{Release}' is already deployed with the requested desired state ({Fingerprint}) — reconciliation needs no helm run (AB#6471)",
                    release, fingerprint);
                return;
            }

            // AB#10274 piece C, rule 1 (acceptance criterion 3): the repository is checked before anything of the
            // workload reaches the cluster - no secret, no `helm repo add`, no helm run from a foreign repository.
            var allowList = _allowList.CurrentValue;
            ApplyAllowList(WorkloadAllowList.RepositoryViolations(workload.RepositoryUrl, allowList), allowList,
                workload, release);

            // A workload with cluster secrets sets only the value keys of WorkloadTenantValueKeys, in every mode,
            // before its secrets are appended.
            RefuseDeniedTenantValueKeys(
                WorkloadTenantValueKeys.Violations(workload, _options, allowList), workload,
                release);

            // 0. If the workload opts in, append secret-flagged overrides for
            //    the cluster-internal credentials the operator knows about.
            //    The resulting overrides flow through the normal secret-flagged
            //    path: materialized into this deploy's operator Secret, referenced
            //    from the chart via valueFrom secretKeyRef.
            workload = workload with
            {
                Values = AppendClusterSecrets(workload.Values, workload.ReceivesClusterSecrets,
                    workload.WorkloadType, _options, workload.ChartName),
            };

            // AB#4924: a deployment site's resources belong to the tenant that lends it out, so that deleting
            // the tenant takes the deployment site with it even when the controller-driven undeploy cascade
            // never runs (controller down, operator restarted, tracking lost). Resolved before the
            // secret is written so both the secret and the release's Deployments carry it.
            var ownerReference = await TryResolveDeploymentSiteOwnerReferenceAsync(workload, ns, deployToken);

            // 1. The operator-owned secret is materialized right before the real install (below), after the
            //    allow-list check of the rendered manifest (AB#10274): a refused deploy writes nothing. The values
            //    files only name the secret, and the server-side dry run does not need it to exist.

            // 2. Make sure the chart repository is registered + index refreshed.
            var alias = RepoAlias(workload.RepositoryUrl);
            await _helm.EnsureRepoAsync(alias, workload.RepositoryUrl,
                workload.RepositoryUsername, workload.RepositoryPassword, deployToken);

            // 3. Assemble values files. Helm later args win — so order is:
            //    context (operator-managed cluster defaults) → workload
            //    ValuesYaml → structured overrides. Workload-side input always
            //    has the final say.
            var tempDir = Directory.CreateTempSubdirectory("octo-helm-").FullName;
            try
            {
                var valuesFiles = new List<string>();

                var contextYaml = WorkloadContextValuesBuilder.Build(_options, workload);
                if (!string.IsNullOrEmpty(contextYaml))
                {
                    var contextFile = Path.Combine(tempDir, "values-context.yaml");
                    await File.WriteAllTextAsync(contextFile, contextYaml, deployToken);
                    valuesFiles.Add(contextFile);
                }

                if (!string.IsNullOrWhiteSpace(workload.ValuesYaml))
                {
                    var baseFile = Path.Combine(tempDir, "values-base.yaml");
                    await File.WriteAllTextAsync(baseFile, workload.ValuesYaml, deployToken);
                    valuesFiles.Add(baseFile);
                }

                var overrideYaml = WorkloadOverrideYamlBuilder.Build(workload.Values, secretName);
                if (!string.IsNullOrEmpty(overrideYaml))
                {
                    var overrideFile = Path.Combine(tempDir, "values-overrides.yaml");
                    await File.WriteAllTextAsync(overrideFile, overrideYaml, deployToken);
                    valuesFiles.Add(overrideFile);
                }

                var chartRef = $"{alias}/{workload.ChartName}";
                var setValues = new Dictionary<string, string>();

                // The checksum of the secret values for the chart's checksum/secrets annotation: a salted HMAC, never a
                // plain hash (OperatorSecretChecksum). The salt of the workload's existing operator Secret is reused,
                // so an unchanged set of values keeps the checksum and the pod is not restarted. --set, so neither the
                // ValuesYaml nor a ValueOverride can pin it.
                var secretEntries = workload.Values.Where(v => v.IsSecret).ToArray();
                if (secretEntries.Length > 0)
                {
                    // Cluster secrets appended above may be the only secret values; then the salt is looked up here.
                    checksumSalt ??= await FindChecksumSaltAsync(ns, release, secretName,
                        new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId), deployToken)
                        ?? OperatorSecretChecksum.NewSalt();
                    setValues[OperatorSecretChecksum.ValuePath] =
                        OperatorSecretChecksum.Compute(checksumSalt, secretEntries);
                }

                // AB#10093 (Odin's decision 6720715): a workload may raise the default writer mode of its engine, never
                // lower it below the cluster's. --set beats every -f layer, so the workload's ValuesYaml and its
                // ValueOverrides cannot change the bound; the chart runs the higher of the bound and
                // dataPermissions.defaultWriteMode. The cluster value stays the only roll-back lever.
                var minimumWriteMode = WorkloadContextValuesBuilder.MinimumWriteMode(_options, workload.ChartName);
                if (minimumWriteMode is not null)
                {
                    setValues[WorkloadContextValuesBuilder.MinimumWriteModePath] = minimumWriteMode;
                }

                // AB#10577: the same lower bound for the mode of the per-type writer sets - only while the cluster sets
                // one (operator.typeRolesMode); without it nothing is passed and the chart keeps the engine default.
                var minimumTypeRolesMode = WorkloadContextValuesBuilder.MinimumTypeRolesMode(_options, workload.ChartName);
                if (minimumTypeRolesMode is not null)
                {
                    setValues[WorkloadContextValuesBuilder.MinimumTypeRolesModePath] = minimumTypeRolesMode;
                }

                // The lower bound of the node read guard mode - only while the cluster sets one
                // (operator.runtimeReadGuardMode) and only for the adapter charts that read it; a workload may raise
                // its mode (runtimeReadGuard.mode), never lower it below the cluster's.
                var minimumReadMode = WorkloadContextValuesBuilder.MinimumReadMode(_options, workload.ChartName);
                if (minimumReadMode is not null)
                {
                    setValues[WorkloadContextValuesBuilder.MinimumReadModePath] = minimumReadMode;
                }

                // AB#11745: a listed repository with its own registry host is the whole image name. --set beats every -f
                // layer and the chart's own default, so no chart can put a registry in front of the listed host.
                if (WorkloadTenantValueKeys.NamesListedHostRepository(workload, _options, allowList))
                {
                    setValues[WorkloadTenantValueKeys.ImagePrivateRegistryKey] = string.Empty;
                }

                // The cluster's MCP server allow-list, also when empty: --set beats every -f layer, so neither the
                // workload's ValuesYaml nor a ValueOverride can name a server that receives the adapter's tokens.
                var mcpServerAllowList = WorkloadContextValuesBuilder.McpServerAllowList(_options, workload.ChartName);
                if (mcpServerAllowList is not null)
                {
                    setValues[WorkloadContextValuesBuilder.McpServerAllowListPath] = mcpServerAllowList;
                }

                // AB#4917 + AB#5350: one decision, one --set. The replica count a deploy runs with
                // is either the hibernation pin or the live count of what is already running; two
                // --set replicaCount= values on one command line would be resolved by argument
                // order, which is not a rule anybody could read off the code.
                var replicaCount = await ResolveReplicaCountPinAsync(workload, release, ns, deployToken);
                if (replicaCount.HasValue)
                {
                    setValues["replicaCount"] = replicaCount.Value.ToString(CultureInfo.InvariantCulture);
                }

                // AB#4894: a helm process killed mid-upgrade (e.g. the operator
                // pod was replaced by a rollout while a deploy was in flight)
                // leaves the newest release revision in a pending-* status. That
                // lock blocks every later install/upgrade/rollback with "another
                // operation is in progress" and never clears itself — the only
                // remedy used to be a manual Undeploy→Deploy cycle. Clear a
                // provably stale lock before the pre-flight runs.
                await TryClearStaleHelmLockAsync(release, ns, deployToken);

                // AB#4955: an empty ChartVersion means "newest in the repository", resolved right
                // here by helm. That is what the user asked for on a deploy they triggered — but a
                // reconciliation is not a release decision, it restores what was already supposed to
                // be running. Resolving anew there let unrelated platform events (an operator
                // restart, a blueprint re-apply) silently move a customer's app to a newer version.
                var chartVersion = await ResolveChartVersionAsync(workload, release, ns, deployToken);

                // Pre-flight: helm upgrade --install --dry-run=server submits the
                // rendered manifests to the apiserver with dryRun=All. This
                // catches schema errors, admission-webhook rejections, RBAC
                // problems and missing required values in under 2s — instead of
                // letting the real install wait 5min for the atomic timeout
                // before reporting them as a generic "context deadline exceeded".
                // ImagePull / CrashLoop / probe failures are NOT caught here
                // (no pods are created) — those are surfaced by the post-failure
                // diagnostic collector below AND by the live watcher started
                // before the real install.
                // Dry run, checks and install use one downloaded archive, so the repository cannot serve other content
                // after the judgement.
                var chartArchive = await _helm.PullAsync(chartRef, chartVersion, tempDir, deployToken);

                // AB#10485: under Traefik with the activator, the operator's own values file comes after every workload
                // layer and pins ingress.className and the activator annotations; the octo-ondemand check below refuses
                // what it cannot pin. Written again whenever the archive changes, as it nulls the chart's own defaults.
                var onDemand = WorkloadOnDemandIngress.Resolve(_options.Ingress);
                var onDemandFile = Path.Combine(tempDir, "values-ondemand.yaml");
                await ApplyOnDemandPinAsync(valuesFiles, onDemandFile, onDemand, chartArchive, deployToken);

                // AB#10485 (Tyr F1): under Traefik without the activator, the operator's own values file comes after every
                // workload layer and pins the router.middlewares annotation to the release's body-size Middleware; the
                // body-limit check below refuses every Ingress that does not carry it.
                var bodyLimit = WorkloadTraefikBodyLimit.Resolve(_options.Ingress);
                var bodyLimitFile = Path.Combine(tempDir, WorkloadTraefikBodyLimit.ValuesFileName);
                await ApplyBodyLimitPinAsync(valuesFiles, bodyLimitFile, bodyLimit, ns, release, chartArchive,
                    deployToken);
                var rendered = await _helm.UpgradeInstallDryRunAsync(release, chartArchive,
                    chartVersion, ns, valuesFiles, setValues, deployToken);

                // The one exception to "a reconciliation lands on the installed version": an unpinned mesh adapter
                // whose installed chart is not proven to render the cluster's MCP server allow-list moves to the newest chart,
                // which is judged like any other; otherwise every adapter installed before the list would be refused
                // on its first reconciliation and keep running an image that ignores the list.
                var reconciledOnInstalledVersion = workload.IsReconciliation &&
                                                   string.IsNullOrWhiteSpace(workload.ChartVersion) &&
                                                   !string.IsNullOrWhiteSpace(chartVersion);
                if (mcpServerAllowList is not null && reconciledOnInstalledVersion &&
                    WorkloadMcpServerAllowListProof.Violations(rendered, mcpServerAllowList).Count > 0)
                {
                    _logger.LogWarning(
                        "MCP server allow-list: workload '{WorkloadName}' (release '{Release}') runs chart version {InstalledVersion}, which is not proven to render the cluster's list; reconciling it to the newest chart",
                        workload.WorkloadName, release, chartVersion);
                    chartVersion = workload.ChartVersion;
                    chartArchive = await _helm.PullAsync(chartRef, chartVersion, tempDir, deployToken);
                    await ApplyOnDemandPinAsync(valuesFiles, onDemandFile, onDemand, chartArchive, deployToken);
                    await ApplyBodyLimitPinAsync(valuesFiles, bodyLimitFile, bodyLimit, ns, release, chartArchive,
                        deployToken);
                    rendered = await _helm.UpgradeInstallDryRunAsync(release, chartArchive,
                        chartVersion, ns, valuesFiles, setValues, deployToken);
                }

                // AB#10274 piece C, rule 2: what the dry run rendered - manifest and hooks - is what the real install
                // applies; every image, namespace and scope in it is checked before helm upgrade runs. Catches what
                // the controller's check of the values cannot see: images a chart composes, sub-chart defaults,
                // objects in another namespace, cluster-scoped objects.
                ApplyAllowList(await WorkloadAllowList.ManifestViolationsAsync(rendered, ns, workload.RepositoryUrl,
                        workload.ChartName, allowList, _gateway.IsNamespacedKindAsync, deployToken),
                    allowList, workload, release);

                RefuseUnreadableOutput(rendered, workload, release);

                // AB#10485: every Ingress of class octo-ondemand carries exactly the pinned activator annotations, on every
                // cluster (without the activator under Traefik none may use the class); an IngressClass of the activator
                // is never a workload's. For every release: no Endpoints or EndpointSlice, and no other release's
                // app.kubernetes.io/instance value (O10, O11).
                RefuseOnDemandIngress(WorkloadOnDemandIngress.Violations(rendered, onDemand, ns, release), workload, release);

                // AB#10485 (Tyr F1): under Traefik without the activator, every Ingress uses the cluster's class and
                // references the release's body-size Middleware, every IngressRoute route lists it, and no object takes
                // its name.
                RefuseMissingBodyLimit(WorkloadTraefikBodyLimit.Violations(rendered, bodyLimit, ns, release), workload,
                    release);

                // AB#11118: an agent host shares the site namespace with other releases and their Secrets; it may only
                // reference its own (always enforced, before any Secret is written or helm installs anything).
                if (workload.WorkloadType == WorkloadTypeDto.AgentHost)
                {
                    ApplyAgentHostSecretReferences(
                        AgentHostSecretReferences.Violations(rendered, release, secretName), workload, release);
                }

                // AB#10093: the --set of the lower bound proves nothing by itself - a chart version that does not read
                // dataPermissions.minimumWriteMode (any octo-mesh-adapter chart before AB#10093, which a workload can
                // pin) drops it without an error. What the dry run rendered must run at least the bound.
                if (minimumWriteMode is not null)
                {
                    ApplyWriteModeBound(WorkloadWriteModeBound.Violations(rendered, minimumWriteMode), minimumWriteMode,
                        workload, release);
                }

                // AB#10577: the same proof for the per-type writer sets (a chart before AB#10577 drops the bound). Also
                // without a cluster mode: then the floor is the engine default AuditOnly, so a workload that sets its own
                // dataPermissions.minimumTypeRolesMode (or typeRolesMode) to Off is refused (Kassandra round 1).
                var typeRolesCheckBound = WorkloadContextValuesBuilder.TypeRolesModeCheckBound(_options, workload.ChartName);
                if (typeRolesCheckBound is not null)
                {
                    ApplyWriteModeBound(
                        WorkloadWriteModeBound.Violations(rendered, typeRolesCheckBound,
                            WorkloadWriteModeBound.TypeRolesEnvironmentVariable,
                            WorkloadContextValuesBuilder.MinimumTypeRolesModePath),
                        typeRolesCheckBound, workload, release, "Type roles mode (AB#10577)",
                        WorkloadContextValuesBuilder.MinimumTypeRolesModePath);
                }

                // The same proof for the node read guard (a chart before the adapter-chart story drops
                // runtimeReadGuard.minimumMode without an error). Only under a bound: without a cluster mode nothing is
                // passed and nothing is judged.
                if (minimumReadMode is not null)
                {
                    ApplyWriteModeBound(WorkloadWriteModeBound.ReadGuardViolations(rendered, minimumReadMode),
                        minimumReadMode, workload, release, "Read guard mode",
                        WorkloadContextValuesBuilder.MinimumReadModePath);
                }

                // Every workload: an adapter chart that does not render the cluster's MCP server allow-list drops the
                // --set without an error, and any chart built on the adapter SDK could render a list of its own.
                RefuseUnprovenMcpServerAllowList(
                    WorkloadMcpServerAllowListProof.Violations(rendered,
                        WorkloadContextValuesBuilder.ClusterMcpServerAllowList(_options),
                        WorkloadContextValuesBuilder.McpServerAllowListRule(workload.ChartName)), workload, release);

                // Every workload shares its namespace with the platform's Secrets and the other releases' operator
                // Secrets, so a pod may reference only what its own release renders and its own operator Secret.
                RefuseForeignSecretReferences(WorkloadSecretReferences.Violations(rendered, release, secretName, ns), workload, release);

                // The same namespace holds the operator's ServiceAccount and those of the other releases.
                RefuseForeignServiceAccounts(WorkloadServiceAccounts.Violations(rendered, ns), workload, release);
                RefuseForeignServiceAccounts(
                    await WorkloadLiveServiceAccounts.ViolationsAsync(rendered, ns,
                        _gateway.GetPodTemplateServiceAccountAsync, deployToken), workload, release);

                var skipCrds = !WorkloadAllowList.IsClusterScopedAllowed(workload.RepositoryUrl, workload.ChartName,
                    allowList);
                var crdFiles = await _helm.ShowCrdsAsync(chartArchive, deployToken);
                var onlySubChartsShipCrds = !string.IsNullOrWhiteSpace(crdFiles) &&
                                            rendered is not { CrdFileNames.Count: > 0 };
                if (skipCrds && onlySubChartsShipCrds)
                {
                    ApplyAllowList([WorkloadAllowList.SubChartCrdsViolation(workload.ChartName)], allowList, workload,
                        release);
                }

                JudgeChartCrds(crdFiles, skipCrds, workload, release);

                // Rule 3: the real install uses exactly the chart version the dry run rendered and the check saw -
                // for an unpinned deploy ("newest in the repository") and for a version range (`^1.0`) alike, so a
                // `helm repo update` of a concurrent deploy in between cannot bring in a version nobody checked.
                if (!string.IsNullOrWhiteSpace(rendered?.ChartVersion))
                {
                    chartVersion = rendered.ChartVersion;
                }

                // Materialize / refresh the operator-owned secret. We replace it every deploy so a value rotation
                // propagates without manual intervention. When no secret-flagged overrides exist, ensure any
                // leftover secret from a previous deploy is removed. Cluster secrets go into a Secret of a new
                // name instead, because the installed release, which nobody judged, can name the fixed one.
                // AB#10485 (Tyr F1): the Middleware exists before helm installs the Ingress that references it (Traefik
                // logs "middleware does not exist" otherwise). A refused write (no CRD, no RBAC) fails the deploy.
                await ApplyBodyLimitMiddlewareAsync(bodyLimit, ns, release, workload, ownerReference, deployToken);

                var earlierSecretNames = await _secretCleanup.FindEarlierAsync(ns, release,
                    new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId),
                    secretName, deployToken);
                await ReconcileSecretAsync(ns, release, secretName, workload, ownerReference, checksumSalt,
                    deployToken);

                // Start the live watcher BEFORE the real install begins. The
                // watcher polls the cluster every few seconds and pushes any
                // non-empty diagnostic snapshot to the controller so the UI
                // can show ImagePullBackOff (or similar) within seconds
                // instead of waiting for helm's atomic timeout to elapse.
                // The watcher shares the deploy's cancellation token so it
                // is automatically torn down when the deploy ends (success,
                // failure or external cancel).
                var hub = _serviceProvider.GetRequiredService<IOperatorHubInvoker>();
                // Shared cutoff for both diagnostics consumers below — the live watcher and the
                // post-failure snapshot. Captured before helm starts so nothing this deploy
                // produces is missed, and nothing the previous hour produced is re-reported.
                var deployStartedUtc = DateTime.UtcNow;
                watcherTask = WorkloadDeployWatcher.RunAsync(
                    _diagnostics, hub, ns, release, workload, _logger, deployToken);

                try
                {
                    try
                    {
                        await _helm.UpgradeInstallAsync(release, chartArchive,
                            chartVersion, ns, valuesFiles, setValues, DeployStampPrefix + fingerprint, deployToken,
                            skipCrds);
                    }
                    catch (HelmException) when (usesRandomSecretName)
                    {
                        await _secretCleanup.RemoveFailedAsync(ns, release,
                            new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId), secretName);
                        throw;
                    }

                    // Only after the install: the Deployments the reference is written to are
                    // created by helm, so there is nothing to stamp before this point.
                    await ApplyDeploymentSiteOwnerReferenceAsync(release, ns, ownerReference, deployToken);
                    // Until here a rollback needs them.
                    await _secretCleanup.RemoveAsync(ns, release, earlierSecretNames,
                        $"Release '{release}' is deployed, but an earlier operator Secret of it could not be removed; " +
                        "deploy the workload again", deployToken);
                }
                catch (HelmException ex) when (HelmFieldOwnershipConflict.IsFieldOwnershipConflict(ex.StdErr))
                {
                    // 🔴 AB#5325 — a field-ownership conflict, handled before the diagnostics path
                    // below, because that path has nothing to contribute here: no pod was ever
                    // created, so there are no events to collect and the ten-second budget would be
                    // spent proving that. What the operator needs is the cause and the way out.
                    var explanation = HelmFieldOwnershipConflict.Explain(release, ns, ex.StdErr);
                    _logger.LogError(ex, "Workload '{Release}' deploy refused by server-side apply. {Explanation}",
                        release, explanation);

                    // The explanation REPLACES helm's stderr rather than being appended to it: this
                    // text lands on the workload's LastDeploymentError, and helm's own account is a
                    // wall of rollback noise that repeats the conflict three times and names no
                    // remedy. The original is on the log line above, with its stack.
                    throw new HelmException(ex.Operation, ex.ExitCode, ex.StdOut, explanation);
                }
                catch (HelmException ex)
                {
                    // --rollback-on-failure leaves only an opaque helm-side error
                    // on its stderr (typically "context deadline exceeded"); the
                    // actual pod-level root cause is observable on the
                    // cluster but vanishes when helm rolls the release
                    // back. Events outlive the pods that produced them
                    // (default TTL 1h), so a post-failure snapshot still
                    // catches ImagePull / scheduling / mount errors — bounded
                    // to THIS deploy, or that same TTL would hand back the
                    // previous hour's failures as if they were current. Use a
                    // bounded token so a stuck apiserver doesn't make the
                    // failure path hang forever.
                    using var diagCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    string diagnostics;
                    try
                    {
                        diagnostics = OperatorSecretName.Redact(
                            await _diagnostics.CollectAsync(ns, release, deployStartedUtc, diagCts.Token));
                    }
                    catch (Exception diagEx)
                    {
                        _logger.LogWarning(diagEx, "Failed to collect diagnostics for release '{Release}'", release);
                        throw;
                    }

                    if (string.IsNullOrEmpty(diagnostics))
                    {
                        throw;
                    }

                    _logger.LogError("Workload '{Release}' deploy failed. Root-cause diagnostics:\n{Diagnostics}",
                        release, diagnostics);
                    throw new HelmException(ex.Operation, ex.ExitCode, ex.StdOut,
                        $"{ex.StdErr}\n\nPod diagnostics:\n{diagnostics}");
                }
            }
            finally
            {
                // Best-effort cleanup; if it fails it's not fatal — the values
                // contain decrypted secrets, but the directory is in the
                // operator's per-container tmp.
                try
                {
                    Directory.Delete(tempDir, recursive: true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to remove temp values directory '{Path}'", tempDir);
                }
            }
        }
        finally
        {
            // Cancel + drain the watcher first. The deploy is finished one
            // way or another at this point, so we don't want any more
            // progress reports racing with the terminal status report that
            // OperatorHubService.WorkloadDeployedAsync writes right after.
            deployCts.Cancel();
            if (watcherTask is not null)
            {
                try
                {
                    await watcherTask;
                }
                catch
                {
                    // Watcher catches its own exceptions; reaching here means
                    // a swallow path was missed — log but don't propagate, the
                    // deploy outcome is already being reported.
                }
            }

            _inFlightDeploys.TryRemove(release, out _);
        }
    }

    /// <summary>
    /// AB#10093: refuses the deploy - before any secret or the real install - when the rendered release does not run the
    /// cluster's lower bound of the default writer mode (<see cref="WorkloadWriteModeBound"/>). Always enforced: the bound
    /// is the cluster's own decision, and only an <c>Enforce</c> bound refuses a chart that renders no mode at all.
    /// </summary>
    private void ApplyWriteModeBound(IReadOnlyList<string> violations, string bound, WorkloadDeployedDto workload,
        string release, string guard = "Default writer mode (AB#10093)",
        string boundPath = WorkloadContextValuesBuilder.MinimumWriteModePath)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var text = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        _logger.LogError(
            "{Guard}: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') refused, lower bound {Bound} - {Violations}",
            guard, workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, bound, text);
        throw new WorkloadWriteModeBoundException(
            $"{guard} refused the deploy of '{workload.WorkloadName}': {text}. Deploy a chart " +
            $"version that reads {boundPath}, or raise the workload's own mode.");
    }

    /// <summary>
    /// Refuses the deploy of a workload with cluster secrets whose own values set a key outside
    /// <see cref="WorkloadTenantValueKeys.AllowedKeysOf"/>, naming every refused key (never a value).
    /// </summary>
    private void RefuseDeniedTenantValueKeys(IReadOnlyList<string> violations, WorkloadDeployedDto workload,
        string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        const int shownViolationCount = 10;
        var violationText = string.Join("; ", violations.Take(shownViolationCount));
        if (violations.Count > shownViolationCount)
        {
            violationText += $"; and {violations.Count - shownViolationCount} more";
        }

        _logger.LogError(
            "Workload value keys: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') receives cluster secrets and was refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, violationText);
        throw new WorkloadValuesRefusedException(
            $"Workload value keys refused the deploy of '{workload.WorkloadName}': {violationText}. A workload that " +
            "receives cluster secrets may set only " +
            string.Join(", ", WorkloadTenantValueKeys.AllowedKeysOf(workload)) +
            " in its own values, and image.repository and image.tag only where the cluster lists the repository for " +
            "its tenant (WorkloadAllowList:ClusterSecretTenantImages).");
    }

    private void RefuseForeignSecretReferences(IReadOnlyList<string> violations, WorkloadDeployedDto workload,
        string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        const int shownViolationCount = 10;
        var violationText = string.Join("; ", violations.Take(shownViolationCount));
        if (violations.Count > shownViolationCount)
        {
            violationText += $"; and {violations.Count - shownViolationCount} more";
        }

        violationText = OperatorSecretName.Redact(violationText);
        _logger.LogError(
            "Workload Secret references: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') was refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, violationText);
        throw new WorkloadSecretReferenceException(
            $"Workload Secret references refused the deploy of '{workload.WorkloadName}': {violationText}. A pod may " +
            "reference only the Secrets its release renders and its own operator Secret.");
    }

    /// <summary>
    ///     Writes the operator's octo-ondemand values file (AB#10485) for the pulled archive and keeps it the last values
    ///     file, or drops it when nothing is pinned (activator off, or a chart without an ingress section).
    /// </summary>
    private async Task ApplyOnDemandPinAsync(List<string> valuesFiles, string onDemandFile,
        WorkloadOnDemandIngress.Settings? onDemand, string chartArchive, CancellationToken cancellationToken)
    {
        valuesFiles.Remove(onDemandFile);
        if (onDemand is null)
        {
            return;
        }

        var pinned = WorkloadOnDemandIngress.PinnedValuesYaml(onDemand,
            await _helm.ShowValuesAsync(chartArchive, cancellationToken));
        if (pinned is null)
        {
            return;
        }

        await File.WriteAllTextAsync(onDemandFile, pinned, cancellationToken);
        valuesFiles.Add(onDemandFile);
    }

    /// <summary>
    ///     Writes the operator's body-size values file (AB#10485, Tyr F1) for the pulled archive and keeps it the last values
    ///     file, or drops it when nothing is pinned (not Traefik, activator configured, or a chart without an ingress
    ///     section).
    /// </summary>
    private async Task ApplyBodyLimitPinAsync(List<string> valuesFiles, string bodyLimitFile,
        WorkloadTraefikBodyLimit.Settings? bodyLimit, string ns, string release, string chartArchive,
        CancellationToken cancellationToken)
    {
        valuesFiles.Remove(bodyLimitFile);
        if (bodyLimit is null)
        {
            return;
        }

        var pinned = WorkloadTraefikBodyLimit.PinnedValuesYaml(bodyLimit, ns, release,
            await _helm.ShowValuesAsync(chartArchive, cancellationToken));
        if (pinned is null)
        {
            return;
        }

        await File.WriteAllTextAsync(bodyLimitFile, pinned, cancellationToken);
        valuesFiles.Add(bodyLimitFile);
    }

    /// <summary>
    ///     Applies the release's body-size Middleware (AB#10485, Tyr F1) under Traefik without the activator. A refused
    ///     write fails the deploy with <see cref="WorkloadTraefikBodyLimitException" />, before the operator Secret and the
    ///     real install, so no workload is installed without its limit.
    /// </summary>
    private async Task ApplyBodyLimitMiddlewareAsync(WorkloadTraefikBodyLimit.Settings? bodyLimit, string ns,
        string release, WorkloadDeployedDto workload, V1OwnerReference? ownerReference,
        CancellationToken cancellationToken)
    {
        if (bodyLimit is null)
        {
            return;
        }

        var name = WorkloadTraefikBodyLimit.MiddlewareName(release);
        var resource = WorkloadTraefikBodyLimit.MiddlewareResource(bodyLimit, ns, release,
            new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId).Labels, ownerReference);
        try
        {
            await _gateway.ApplyTraefikMiddlewareAsync(ns, name, resource, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.Forbidden)
        {
            // AB#10485 F2: the chart grants middlewares.traefik.io only by a Role in the deployment site namespace and
            // in each namespace of operator.ingress.middlewareNamespaces, never cluster-wide.
            _logger.LogError(ex,
                "Traefik body limit: writing the Middleware '{Middleware}' of release '{Release}' in namespace '{Namespace}' was forbidden; the deploy is refused",
                name, release, ns);
            throw new WorkloadTraefikBodyLimitException(
                $"The Traefik body-size Middleware '{name}' of '{workload.WorkloadName}' could not be written: the " +
                $"API server refused writing middlewares.traefik.io in namespace '{ns}' (403 Forbidden), so the " +
                "workload is not deployed without its request body limit. The likely cause is missing RBAC: add the " +
                "namespace to the chart value operator.ingress.middlewareNamespaces of the " +
                "octo-mesh-communication-operator chart (an admission policy or quota can also answer 403).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Traefik body limit: the Middleware '{Middleware}' of release '{Release}' in namespace '{Namespace}' could not be written; the deploy is refused",
                name, release, ns);
            throw new WorkloadTraefikBodyLimitException(
                $"The Traefik body-size Middleware '{name}' of '{workload.WorkloadName}' could not be written in " +
                $"namespace '{ns}' ({ex.GetType().Name}), so the workload is not deployed without its request body " +
                "limit. The operator needs get, create, patch and delete on middlewares.traefik.io in the workload " +
                "namespace (octo-mesh-communication-operator chart RBAC) and the Traefik CRDs installed.");
        }

        _logger.LogInformation(
            "Traefik body limit: Middleware '{Middleware}' in namespace '{Namespace}' limits release '{Release}' to {BodySize} ({MemRequestBodyBytes} bytes in memory, responses streamed)",
            name, ns, release, bodyLimit.BodySize, bodyLimit.MemRequestBodyBytes);
    }

    private void RefuseMissingBodyLimit(IReadOnlyList<string> violations, WorkloadDeployedDto workload, string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var violationText = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        if (violations.Count > 10)
        {
            violationText += $"; and {violations.Count - 10} more";
        }

        _logger.LogError(
            "Workload Traefik body limit: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') was refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, violationText);
        throw new WorkloadTraefikBodyLimitException(
            $"The Traefik body-limit check refused the deploy of '{workload.WorkloadName}': {violationText}. Under " +
            "Traefik every workload Ingress uses the cluster's Ingress class and keeps the operator's " +
            $"{WorkloadTraefikBodyLimit.RouterMiddlewaresAnnotation} (from ingress.annotations), and every IngressRoute " +
            "route lists the release's body-size Middleware; the limit is set only by Operator:Ingress:BodySize.");
    }

    private void RefuseOnDemandIngress(IReadOnlyList<string> violations, WorkloadDeployedDto workload, string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var violationText = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        if (violations.Count > 10)
        {
            violationText += $"; and {violations.Count - 10} more";
        }

        _logger.LogError(
            "Workload octo-ondemand Ingress: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') was refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, violationText);
        throw new WorkloadOnDemandIngressException(
            $"The octo-ondemand Ingress check refused the deploy of '{workload.WorkloadName}': {violationText}. An " +
            $"Ingress of class {WorkloadOnDemandIngress.ClassName} carries only the activator default-backend and the " +
            "cluster's timeouts and body size; remove the other nginx.ingress.kubernetes.io/*, " +
            "traefik.ingress.kubernetes.io/* and kubernetes.io/ingress.class annotations from the workload's values. " +
            "No workload renders Endpoints or EndpointSlice objects or labels its objects with another release's " +
            $"{WorkloadOnDemandIngress.InstanceLabel}.");
    }

    private void RefuseForeignServiceAccounts(IReadOnlyList<string> violations, WorkloadDeployedDto workload,
        string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var violationText = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        _logger.LogError(
            "Workload ServiceAccounts: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') was refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, violationText);
        throw new WorkloadServiceAccountException(
            $"Workload ServiceAccounts refused the deploy of '{workload.WorkloadName}': {violationText}. A pod may run " +
            "only as 'default' or as a ServiceAccount its release manifest renders, and a token Secret may name only " +
            "such a rendered account. To take an account away from a running workload, render serviceAccountName: default.");
    }

    private void JudgeChartCrds(string crdFiles, bool skipCrds, WorkloadDeployedDto workload, string release)
    {
        if (string.IsNullOrWhiteSpace(crdFiles))
        {
            return;
        }

        if (skipCrds)
        {
            _logger.LogWarning(
                "Workload chart crds/: chart '{ChartName}' of workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') is installed without its crds/ files, because it is not on ClusterScopedCharts",
                workload.ChartName, workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release);
            return;
        }

        var violations = WorkloadChartCrds.Violations(crdFiles);
        if (violations.Count == 0)
        {
            return;
        }

        var violationText = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        _logger.LogError(
            "Workload chart crds/: chart '{ChartName}' of workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') was refused - {Violations}",
            workload.ChartName, workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release,
            violationText);
        throw new WorkloadChartCrdsException(
            $"Workload chart crds/ refused the deploy of '{workload.WorkloadName}': {violationText}. The crds/ files of " +
            $"chart '{workload.ChartName}' and of its sub-charts may hold only CustomResourceDefinitions.");
    }

    /// <summary>
    /// Every check after this point judges what it can read; output it cannot read strictly is refused here, in every
    /// mode, so that the refusal names the cause and not the first check that stumbles over it.
    /// </summary>
    private void RefuseUnreadableOutput(HelmRenderedRelease? rendered, WorkloadDeployedDto workload, string release)
    {
        var problems = rendered is null ? [] : RenderedManifestDocuments.Problems(rendered);
        if (problems.Count == 0)
        {
            return;
        }

        var problemText = OperatorSecretName.Redact(string.Join("; ", problems.Take(10)));
        _logger.LogError(
            "Rendered output: chart '{ChartName}' of workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') cannot be read strictly - {Problems}",
            workload.ChartName, workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release,
            problemText);
        throw new RenderedOutputUnreadableException(
            $"Rendered output refused the deploy of '{workload.WorkloadName}': the output of chart " +
            $"'{workload.ChartName}' cannot be read strictly - {problemText}. The operator reads rendered output only " +
            "in the forms Kubernetes reads the same way, in every allow-list mode; write mappings and lists in block style.");
    }

    private void RefuseUnprovenMcpServerAllowList(IReadOnlyList<string> violations, WorkloadDeployedDto workload,
        string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var text = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        _logger.LogError(
            "MCP server allow-list: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, text);
        throw new WorkloadWriteModeBoundException(
            $"MCP server allow-list refused the deploy of '{workload.WorkloadName}': {text}. The list is the " +
            "cluster's operator.mcpServerAllowList and no workload value can set it; a mesh adapter needs a chart " +
            $"version that renders {WorkloadMcpServerAllowListProof.EnvironmentVariable} from " +
            $"{WorkloadContextValuesBuilder.McpServerAllowListPath}.");
    }

    /// <summary>
    /// AB#11118: refuses the deploy of an agent host - before any Secret or the real install - whose rendered release
    /// references a Secret other than its own (<see cref="AgentHostSecretReferences"/>). The message names objects and
    /// Secret names only, never a value; it becomes the workload's Error status.
    /// </summary>
    private void ApplyAgentHostSecretReferences(IReadOnlyList<string> violations, WorkloadDeployedDto workload,
        string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        var text = OperatorSecretName.Redact(string.Join("; ", violations.Take(10)));
        _logger.LogError(
            "Agent host Secret references: workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, text);
        throw new AgentHostSecretReferenceException(
            $"Agent host '{workload.WorkloadName}' refused: {text}. An agent host may only reference the Secret " +
            $"'{SecretName(release)}' and the Secrets its chart renders under the release name '{release}'.");
    }

    /// <summary>
    /// AB#10274 piece C: what the allow-list's mode does with <paramref name="violations"/>. Audit logs each one as a
    /// warning and lets the deploy go on; any other mode refuses the deploy with a
    /// <see cref="WorkloadAllowListException"/> naming every rule, which becomes the workload's status. Logs and the
    /// message carry rule, object, image and namespace names only - never values or the manifest.
    /// </summary>
    private void ApplyAllowList(IReadOnlyList<WorkloadAllowListViolation> violations,
        WorkloadAllowListOptions allowList, WorkloadDeployedDto workload, string release)
    {
        if (violations.Count == 0)
        {
            return;
        }

        if (allowList.Mode == WorkloadAllowListMode.Audit)
        {
            foreach (var violation in violations)
            {
                _logger.LogWarning(
                    "Workload allow-list (Audit): workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') would be refused in Enforce - {Violation}",
                    workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release,
                    OperatorSecretName.Redact(violation.ToString()));
            }

            return;
        }

        const int shown = 10;
        var text = OperatorSecretName.Redact(
            string.Join("; ", violations.Take(shown).Select(violation => violation.ToString())));
        if (violations.Count > shown)
        {
            text += $"; and {violations.Count - shown} more";
        }

        var message = $"Workload allow-list (Enforce) refused the deploy of '{workload.WorkloadName}': {text}";
        _logger.LogError(
            "Workload allow-list (Enforce): workload '{WorkloadName}' (rtId {WorkloadRtId}, tenant '{TenantId}', release '{Release}') refused - {Violations}",
            workload.WorkloadName, workload.WorkloadRtId.ToString(), workload.TenantId, release, text);
        throw new WorkloadAllowListException(message);
    }

    /// <summary>
    /// Replica count this deploy pins via <c>--set replicaCount=</c>, or <c>null</c> for "let the
    /// chart and the values layers decide" (AB#5350, generalising the AB#4917 hibernation pin).
    ///
    /// <para>
    /// 🔴 <b>Why a pin is needed at all.</b> Helm 4 applies <b>server-side</b>, and the AB#4917
    /// scale verb merge-patches <c>spec.replicas</c> outside helm — as field manager
    /// <c>octo-communication-operator</c> since AB#5325. The chart renders <c>spec.replicas</c>
    /// from <c>replicaCount</c>, so helm wants a field another manager owns and the apply is
    /// refused; helm's rollback applies the same way and fails identically, which leaves the
    /// release <c>failed</c>. Measured on the kind cluster on 2026-09-24:
    /// <c>Apply failed with 1 conflict: conflict with "octo-communication-operator" using
    /// apps/v1: .spec.replicas</c>, and the same line again for the rollback.
    /// </para>
    ///
    /// <para>
    /// The remedy is agreement rather than force: server-side apply reports a conflict only for a
    /// foreign-owned field the applier would <i>change</i>, so applying the value that is already
    /// there is accepted and makes helm a co-owner. Measured: with the live count pinned, the same
    /// upgrade succeeds and the release stays at its scaled size. The pin is needed on <i>every</i>
    /// deploy, not once — co-ownership does not survive the next scale, which is an Update and
    /// takes the field back.
    /// </para>
    ///
    /// <para>
    /// This also delivers what the controller's pool projection already claims: it sends
    /// <c>replicaCount = MinReplicas</c> as a value override on the grounds that "everything above
    /// that is a scaling decision … so a scaled-up pool is not reverted by the next unrelated
    /// reconcile". Without this method the next deploy did revert it — or, since Helm 4, failed
    /// outright.
    /// </para>
    ///
    /// <para>
    /// 🔴 <b>Consequence, deliberately accepted:</b> once a workload is running, a helm deploy no
    /// longer decides its replica count — the live value does. A raised <c>MinReplicas</c>
    /// therefore takes effect through the controller's scale path (which clamps every request into
    /// <c>MinReplicas..MaxReplicas</c>), not through a redeploy. That is the same reasoning as
    /// AB#4955 for the chart version and AB#5301 for <c>LifecycleMode</c>: a replica count is
    /// runtime state, and a deploy that silently resets runtime state is the defect, not the fix.
    /// </para>
    ///
    /// <para>
    /// The three cases with no single obvious answer:
    /// </para>
    /// <list type="bullet">
    ///   <item>
    ///     <b>No Deployments (first install, or an undeployed release).</b> No pin. There is no
    ///     live value to preserve and nothing owns <c>spec.replicas</c> yet, so the chart and the
    ///     values layers are the only opinion in existence — which is exactly what a first install
    ///     should honour.
    ///   </item>
    ///   <item>
    ///     <b>Several Deployments reporting different counts.</b> Pin the largest, and log that
    ///     they disagreed. <c>replicaCount</c> is one value for the whole release, so a single
    ///     number has to be chosen; the smallest would scale the busiest Deployment down as a side
    ///     effect of an unrelated deploy, which is the class of accident this method exists to
    ///     stop. A release with several Deployments rendered from one <c>replicaCount</c> is not
    ///     the shape the scale verb was built for, hence the warning rather than a silent choice.
    ///   </item>
    ///   <item>
    ///     <b>An <c>AdapterPool</c> with <c>MinReplicas</c>/<c>MaxReplicas</c>.</b> The live count
    ///     wins, and the entity's range is not consulted here at all. What is running is what the
    ///     lease scheduler scaled it to, which is somewhere in that range and almost never the
    ///     floor; pinning <c>MinReplicas</c> would hand every member above the floor back on the
    ///     next deploy — losing warm capacity the scheduler asked for, and doing it as a side
    ///     effect of a deploy nobody connected to scaling. The floor is enforced where scale
    ///     requests are (controller-side <c>WorkloadLifecycleService</c>), which is one place
    ///     rather than two that can disagree.
    ///   </item>
    /// </list>
    ///
    /// <para>
    /// Hibernation is the first branch and beats everything: <see cref="WorkloadDeployedDto.Hibernated"/>
    /// means the controller's lifecycle state machine has the workload down, and a deploy must not
    /// resurrect it even if a stray replica is currently running.
    /// </para>
    ///
    /// <para>
    /// ⚠️ That last sentence names the one case agreement cannot fix, by construction: a deploy with
    /// the flag set while replicas are still above 0 — one landing inside the
    /// <c>Draining → scale 0 → Hibernated</c> window — genuinely has to change a field another
    /// manager owns, and it conflicts (measured 2026-09-24). It is transient and self-correcting: the
    /// drain finishes in seconds and the next deploy lands on a release already at 0, which applies
    /// cleanly. Forcing it would need <c>--force-conflicts</c>, and that flag is a standing decision
    /// an operator makes (AB#5325), not one this path takes.
    /// </para>
    ///
    /// <para>
    /// A live count of <b>0</b> on a workload the controller does <i>not</i> consider hibernated is
    /// the one case where the live value is not honoured: pinning 0 would make every future deploy
    /// the thing that keeps the workload down, with no deploy able to undo it. Not pinning leaves
    /// the conflict in place for that case — visible, explained by AB#5325's message, and
    /// recoverable — which is the cheaper failure. It is also rare: hibernation is how a workload
    /// legitimately reaches 0, and the wake path scales rather than deploys.
    /// </para>
    ///
    /// <para>
    /// Everything but the hibernation branch is best effort: a failed read logs and returns no pin,
    /// so the deploy proceeds with the pre-AB#5350 behaviour. Recovering the workload matters more
    /// than pinning it.
    /// </para>
    /// </summary>
    private async Task<int?> ResolveReplicaCountPinAsync(WorkloadDeployedDto workload, string release, string ns,
        CancellationToken cancellationToken)
    {
        // AB#4917: a redeploy of a hibernated workload must not resurrect it. --set beats every -f
        // values layer, so this pins the release at 0 replicas regardless of what the chart or the
        // entity's values declare. A deploy that is supposed to wake the workload goes through the
        // controller's wake gate first, which clears the hibernated state (and wakes by scaling,
        // not by deploying) before the deploy event is sent.
        if (workload.Hibernated)
        {
            _logger.LogInformation(
                "Workload '{WorkloadName}' (release '{Release}') is hibernated; deploying with replicaCount=0",
                workload.WorkloadName, release);
            return 0;
        }

        IReadOnlyList<int> live;
        try
        {
            live = await _gateway.GetDeploymentReplicasByInstanceAsync(ns, release, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Could not read the live replica count of release '{Release}' — deploying without a replicaCount pin, which fails if the workload was scaled outside helm (AB#5350)",
                release);
            return null;
        }

        if (live.Count == 0)
        {
            _logger.LogDebug(
                "Release '{Release}' has no Deployments in namespace '{Namespace}' — first install, deploying with the chart's own replica count",
                release, ns);
            return null;
        }

        var pin = live.Max();
        if (live.Distinct().Count() > 1)
        {
            _logger.LogWarning(
                "Release '{Release}' has Deployments with differing replica counts ({LiveCounts}) in namespace '{Namespace}'; pinning the largest ({Replicas}) so the deploy cannot scale one of them down",
                release, string.Join(", ", live), ns, pin);
        }

        if (pin == 0)
        {
            _logger.LogInformation(
                "Release '{Release}' is running 0 replicas but workload '{WorkloadName}' is not hibernated; not pinning replicaCount=0, so this deploy can bring it back",
                release, workload.WorkloadName);
            return null;
        }

        _logger.LogInformation(
            "Release '{Release}' is running {Replicas} replica(s); pinning replicaCount to that value so server-side apply sees the value it already has (AB#5350)",
            release, pin);
        return pin;
    }

    /// <inheritdoc />
    public async Task<string?> GetInstalledChartVersionAsync(WorkloadDeployedDto workload,
        CancellationToken cancellationToken)
    {
        var release = ReleaseName(workload.TenantId, workload.WorkloadRtId);
        var ns = ResolveNamespace(workload.WorkloadType);
        try
        {
            var installed = await _helm.GetInstalledChartVersionAsync(release, workload.ChartName, ns,
                cancellationToken);
            return string.IsNullOrWhiteSpace(installed) ? null : installed.Trim();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Could not read the installed chart version of release '{Release}' after the deploy (AB#10273); the report carries none",
                release);
            return null;
        }
    }

    /// <summary>
    /// Decides which chart version this deploy runs with (AB#4955).
    ///
    /// A pinned <c>ChartVersion</c> is always honoured, and so is an empty one on a deploy a human
    /// triggered — there "newest in the repository" is the request. The case that needs a
    /// different answer is an unpinned workload on a <see cref="WorkloadDeployedDto.IsReconciliation"/>
    /// dispatch: that is the controller restoring what was supposed to be running (AB#4894), so it
    /// must land on the version already installed rather than on whatever happens to be newest at
    /// that moment. Reading it back from the installed release keeps "latest" meaning "latest when
    /// somebody deployed", not "latest whenever a pod restarts".
    ///
    /// Falls back to the workload's own (empty) version whenever there is nothing to read — a
    /// reconcile for a release that was never installed is a first install and legitimately resolves
    /// to newest.
    ///
    /// One exception is decided after the dry run: an unpinned mesh adapter whose installed chart does not render
    /// the cluster's MCP server allow-list is rendered again on the newest chart (see DeployAsync).
    /// </summary>
    private async Task<string> ResolveChartVersionAsync(WorkloadDeployedDto workload, string release, string ns,
        CancellationToken cancellationToken)
    {
        if (!workload.IsReconciliation || !string.IsNullOrWhiteSpace(workload.ChartVersion))
        {
            return workload.ChartVersion;
        }

        string? installed;
        try
        {
            installed = await _helm.GetInstalledChartVersionAsync(release, workload.ChartName, ns, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Best effort: a failed lookup must not fail the deploy. Falling through to the empty
            // version reproduces the pre-AB#4955 behaviour rather than blocking the reconcile.
            _logger.LogWarning(e,
                "Could not read the installed chart version of release '{Release}' — reconciling with the newest chart instead",
                release);
            return workload.ChartVersion;
        }

        if (string.IsNullOrWhiteSpace(installed))
        {
            _logger.LogInformation(
                "Reconciling unpinned workload '{WorkloadName}' (release '{Release}'): nothing installed to read a version from, resolving the newest chart",
                workload.WorkloadName, release);
            return workload.ChartVersion;
        }

        _logger.LogInformation(
            "Reconciling unpinned workload '{WorkloadName}' (release '{Release}'): keeping the installed chart version {ChartVersion} instead of resolving the newest chart (AB#4955)",
            workload.WorkloadName, release, installed);
        return installed;
    }

    /// <summary>
    /// Whether helm already runs exactly this desired state: the newest revision is <c>deployed</c> and
    /// carries this fingerprint in its description. Any doubt (history unreadable, no stamp, other stamp,
    /// a rollback revision) answers <c>false</c> — the deploy then runs as it always did.
    /// </summary>
    private async Task<bool> IsDesiredStateAlreadyDeployedAsync(string release, string ns, string fingerprint,
        CancellationToken cancellationToken)
    {
        try
        {
            var latest = await _helm.GetLatestReleaseRevisionAsync(release, ns, cancellationToken);
            return latest is { IsDeployed: true }
                   && string.Equals(latest.Description, DeployStampPrefix + fingerprint, StringComparison.Ordinal);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not read the helm history of release '{Release}' to check the desired state — deploying", release);
            return false;
        }
    }

    /// <summary>
    /// Clears an orphaned helm <c>pending-*</c> lock before a deploy (AB#4894). Best effort —
    /// any failure is logged and the deploy proceeds (and then fails on the lock exactly as it
    /// would have without this recovery). The lock is cleared when the pending release
    /// secret is older than <see cref="StaleHelmLockThreshold"/>: this operator runs one helm
    /// operation per release at a time (AB#10423 workload queue), so the only legitimate concurrent
    /// helm run is on another operator pod (the outgoing pod during a rolling upgrade) — and that one
    /// either finishes or dies well within the threshold. AB#10423: it is cleared sooner when it was
    /// created before this pod started and no other operator pod is alive
    /// (<see cref="WaitForLockOwnerGoneAsync"/>).
    /// </summary>
    private async Task TryClearStaleHelmLockAsync(string release, string ns, CancellationToken cancellationToken)
    {
        try
        {
            var latest = await _helm.GetLatestReleaseRevisionAsync(release, ns, cancellationToken);
            if (latest is not { IsPending: true })
            {
                return;
            }

            var lockSecret = $"sh.helm.release.v1.{release}.v{latest.Revision}";
            var createdAt = await _gateway.GetSecretCreationTimestampAsync(ns, lockSecret, cancellationToken);
            if (createdAt == null)
            {
                return;
            }

            var createdAtUtc = createdAt.Value.ToUniversalTime();
            var age = DateTime.UtcNow - createdAtUtc;
            if (age < StaleHelmLockThreshold)
            {
                // AB#10423: a lock from before this pod started cannot be ours (this pod runs one helm operation
                // per release at a time, and this is it). It is orphaned once no other operator pod is alive
                // that could still be running helm on it - typically the outgoing pod of a rolling update.
                // Every replica and every operator release of the chart in the namespace counts, so a second
                // replica or an edge operator next to us keeps its lock.
                if (createdAtUtc < ProcessStartedUtc
                    && await WaitForLockOwnerGoneAsync(release, ns, latest.Revision, cancellationToken))
                {
                    _logger.LogWarning(
                        "Release '{Release}' revision {Revision} is {Status} since before this operator pod started ({AgeMinutes:F1} min) and no other operator pod is alive (orphaned helm lock, AB#10423) — deleting release secret '{Secret}' to unblock the deploy",
                        release, latest.Revision, latest.Status, age.TotalMinutes, lockSecret);
                    await _gateway.DeleteSecretAsync(ns, lockSecret, cancellationToken);
                    return;
                }

                _logger.LogInformation(
                    "Release '{Release}' revision {Revision} is {Status} but only {AgeMinutes:F1} min old — assuming a live helm run, not touching the lock",
                    release, latest.Revision, latest.Status, age.TotalMinutes);
                return;
            }

            _logger.LogWarning(
                "Release '{Release}' revision {Revision} is stuck in {Status} for {AgeMinutes:F0} min (orphaned helm lock, AB#4894) — deleting release secret '{Secret}' to unblock the deploy",
                release, latest.Revision, latest.Status, age.TotalMinutes, lockSecret);
            await _gateway.DeleteSecretAsync(ns, lockSecret, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Stale-lock check for release '{Release}' failed — proceeding with the deploy", release);
        }
    }

    /// <summary>When this operator process started; a helm lock created before it was not created by it.</summary>
    internal DateTime ProcessStartedUtc { get; set; } = ProcessStartTimeUtc;

    private static readonly DateTime ProcessStartTimeUtc =
        System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime();

    /// <summary>How long a deploy waits for the other operator pods to go away before it falls back to
    /// <see cref="StaleHelmLockThreshold"/> (AB#10423). Covers the termination of the outgoing pod of a rolling update.</summary>
    internal TimeSpan LockOwnerGoneWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Poll interval of <see cref="LockOwnerGoneWait"/>.</summary>
    internal TimeSpan LockOwnerGonePoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// AB#10423: <c>true</c> when the pending revision <paramref name="revision"/> is still the newest one and no
    /// other operator pod is alive - waits up to <see cref="LockOwnerGoneWait"/> for the other pods to go away.
    /// <c>false</c> when another pod stays alive, when that cannot be told (fail closed) or when the lock went
    /// away by itself.
    /// </summary>
    private async Task<bool> WaitForLockOwnerGoneAsync(string release, string ns, int revision,
        CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + LockOwnerGoneWait;
        var loggedWait = false;
        while (true)
        {
            var otherAlive = await _gateway.IsAnotherOperatorPodAliveAsync(ns, cancellationToken);
            if (otherAlive == null)
            {
                return false;
            }

            if (otherAlive == false)
            {
                // Re-read: the other pod may have finished (and released the lock) just before it went away.
                var latest = await _helm.GetLatestReleaseRevisionAsync(release, ns, cancellationToken);
                return latest is { IsPending: true } && latest.Revision == revision;
            }

            if (DateTime.UtcNow + LockOwnerGonePoll > deadline)
            {
                return false;
            }

            if (!loggedWait)
            {
                _logger.LogInformation(
                    "Release '{Release}' revision {Revision} is locked since before this operator pod started and another operator pod is still alive — waiting up to {WaitSeconds:F0} s for it to go away",
                    release, revision, LockOwnerGoneWait.TotalSeconds);
                loggedWait = true;
            }

            await Task.Delay(LockOwnerGonePoll, cancellationToken);
        }
    }

    public async Task UndeployAsync(WorkloadUndeployedDto workload, CancellationToken cancellationToken)
    {
        var release = ReleaseName(workload.TenantId, workload.WorkloadRtId);
        var ns = ResolveNamespace(workload.WorkloadType);

        _logger.LogInformation(
            "Undeploying workload: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}, workload '{WorkloadName}' (rtId {WorkloadRtId}), release '{Release}'",
            workload.TenantId, workload.DeploymentSiteRtId,
            workload.WorkloadName, workload.WorkloadRtId, release);

        // If a deploy is currently in flight for this release, cancel it so
        // helm uninstall doesn't serialize behind helm's atomic timeout (up
        // to 5 min). A short grace window lets the cancelled deploy roll
        // back atomically before we touch the release again — without it
        // we'd race the in-flight Kill against the uninstall.
        if (_inFlightDeploys.TryGetValue(release, out var inFlightCts))
        {
            _logger.LogInformation(
                "Cancelling in-flight deploy for release '{Release}' before undeploy", release);
            try
            {
                inFlightCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The deploy finished and disposed its CTS between TryGetValue
                // and Cancel — that's exactly the outcome we wanted, proceed.
            }

            try
            {
                await Task.Delay(CancelGracePeriod, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Caller dropped the request — drop our work too.
                throw;
            }
        }

        await _helm.UninstallAsync(release, ns, cancellationToken);

        // AB#10485 (Tyr F1): the release's body-size Middleware goes with it (after the Ingress that referenced it).
        // Best effort: a Middleware left behind limits nothing that still exists.
        if (WorkloadTraefikBodyLimit.Resolve(_options.Ingress) is not null)
        {
            var middleware = WorkloadTraefikBodyLimit.MiddlewareName(release);
            try
            {
                await _gateway.DeleteTraefikMiddlewareAsync(ns, middleware, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Release '{Release}' is uninstalled, but its Traefik Middleware '{Middleware}' in namespace '{Namespace}' could not be removed",
                    release, middleware, ns);
            }
        }

        var secretNames = await _secretCleanup.FindEarlierAsync(ns, release,
            new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId),
            currentSecretName: null, cancellationToken);
        await _secretCleanup.RemoveAsync(ns, release, secretNames,
            $"Release '{release}' is uninstalled, but an operator Secret of it could not be removed", cancellationToken);
    }

    public async Task<int> ScaleAsync(ScaleWorkloadDto workload, CancellationToken cancellationToken)
    {
        var release = ReleaseName(workload.TenantId, workload.WorkloadRtId);
        var ns = ResolveNamespace(workload.WorkloadType);

        _logger.LogInformation(
            "Scaling workload: tenant '{TenantId}', workload '{WorkloadName}' (rtId {WorkloadRtId}), release '{Release}' to {Replicas} replica(s)",
            workload.TenantId, workload.WorkloadName, workload.WorkloadRtId, release, workload.Replicas);

        var patched = await _gateway.ScaleDeploymentsByInstanceAsync(ns, release, workload.Replicas,
            cancellationToken);
        if (patched == 0)
        {
            _logger.LogWarning(
                "No Deployments found for release '{Release}' (label app.kubernetes.io/instance) in namespace '{Namespace}'; nothing scaled",
                release, ns);
        }

        return patched;
    }

    private async Task ReconcileSecretAsync(string ns, string release, string secretName, WorkloadDeployedDto workload,
        V1OwnerReference? ownerReference, string? checksumSalt, CancellationToken cancellationToken)
    {
        try
        {
            await WriteSecretAsync(ns, release, secretName, workload, ownerReference, checksumSalt, cancellationToken);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or WorkloadSecretReferenceException))
        {
            throw OperatorSecretCleanup.Redacted($"The operator Secret of release '{release}' could not be written", ex);
        }
    }

    /// <summary>
    ///     The checksum salt of the workload's operator Secret: the current one, else an earlier one of the release
    ///     (a deploy with cluster secrets writes a Secret of a new name every time). Null when none has one.
    /// </summary>
    private async Task<string?> FindChecksumSaltAsync(string ns, string release, string secretName,
        OperatorSecretOwner owner, CancellationToken cancellationToken)
    {
        var salt = OperatorSecretChecksum.SaltOf(await _gateway.ReadSecretAsync(ns, secretName, cancellationToken),
            owner);
        if (salt is not null)
        {
            return salt;
        }

        foreach (var earlier in await _secretCleanup.FindEarlierAsync(ns, release, owner, secretName,
                     cancellationToken) ?? [])
        {
            salt = OperatorSecretChecksum.SaltOf(await _gateway.ReadSecretAsync(ns, earlier, cancellationToken), owner);
            if (salt is not null)
            {
                return salt;
            }
        }

        return null;
    }

    private async Task WriteSecretAsync(string ns, string release, string secretName, WorkloadDeployedDto workload,
        V1OwnerReference? ownerReference, string? checksumSalt, CancellationToken cancellationToken)
    {
        var secretEntries = workload.Values.Where(v => v.IsSecret).ToArray();
        var owner = new OperatorSecretOwner(workload.TenantId, workload.WorkloadRtId);

        var existingSecret = await _gateway.ReadSecretAsync(ns, secretName, cancellationToken);
        if (existingSecret is not null && !owner.Owns(existingSecret.Metadata))
        {
            var loggedSecretName = OperatorSecretName.Redact(secretName);
            _logger.LogError(
                "Secret '{Secret}' in namespace '{Namespace}' is not the operator Secret of workload '{WorkloadName}' (rtId {WorkloadRtId}); deploy refused",
                loggedSecretName, ns, workload.WorkloadName, workload.WorkloadRtId);
            throw new WorkloadSecretReferenceException(
                $"Secret '{loggedSecretName}' in namespace '{ns}' is not the operator Secret of '{workload.WorkloadName}'; " +
                "the operator neither replaces nor deletes it.");
        }

        if (secretEntries.Length == 0)
        {
            if (existingSecret is not null)
            {
                _logger.LogInformation("No secret values for release '{Release}'; removing stale secret", release);
                await _gateway.DeleteSecretAsync(ns, secretName, cancellationToken);
            }
            return;
        }

        // Always replace: simplest path that handles add / update / remove
        // of individual keys without per-key diffing.
        if (existingSecret is not null)
        {
            await _gateway.DeleteSecretAsync(ns, secretName, cancellationToken);
        }

        var data = new Dictionary<string, byte[]>(secretEntries.Length);
        foreach (var entry in secretEntries)
        {
            data[entry.Path] = Encoding.UTF8.GetBytes(entry.Value ?? string.Empty);
        }

        var secret = new V1Secret
        {
            Metadata = new V1ObjectMeta
            {
                Name = secretName,
                NamespaceProperty = ns,
                Labels = new Dictionary<string, string>(owner.Labels)
                {
                    ["octo-mesh.meshmakers.io/deployment-site-rt-id"] = workload.DeploymentSiteRtId,
                },
                Annotations = new Dictionary<string, string>
                {
                    ["octo-mesh.meshmakers.io/workload-name"] = workload.WorkloadName,
                    [OperatorSecretChecksum.SaltAnnotation] = checksumSalt ?? OperatorSecretChecksum.NewSalt(),
                },
                // Null for every non-adapter-pool workload — those are undeployed through the controller
                // cascade and have never needed a garbage-collection safety net (AB#4924).
                OwnerReferences = ownerReference is null ? null : [ownerReference],
            },
            Type = "Opaque",
            Data = data,
        };

        _logger.LogInformation(
            "Creating the operator Secret of release '{Release}' in namespace '{Namespace}' with {Count} entries",
            release, ns, data.Count);
        await _gateway.CreateSecretAsync(ns, secret, cancellationToken);
    }

    /// <summary>
    /// Whether the operator gives a workload of this kind any secret of its own. The one rule for both
    /// <see cref="AppendClusterSecrets"/> and <see cref="GetsClusterSecrets"/>; a new kind may until it is excluded here.
    /// </summary>
    internal static bool MayReceiveOperatorSecrets(WorkloadTypeDto workloadType) =>
        workloadType != WorkloadTypeDto.AgentHost;

    /// <summary>
    /// Whether the deploy hands out cluster secrets - the opt-in ones, the broker password or the OCR licence key:
    /// then the workload's own values are judged and its operator Secret takes a new random name. The Dash0 token
    /// does not count, because browsers receive it.
    /// </summary>
    internal static bool GetsClusterSecrets(WorkloadDeployedDto workload, OperatorOptions options) =>
        MayReceiveOperatorSecrets(workload.WorkloadType) &&
        (workload.ReceivesClusterSecrets ||
         SecretForChart(options.BrokerPassword, workload.ChartName, ChartsReadingBrokerPassword) is not null ||
         SecretForChart(options.IronOcrLicenseKey, workload.ChartName, ChartsReadingIronOcrLicense) is not null);

    private static string? SecretForChart(string? secret, string? chartName, IReadOnlySet<string> chartsReadingIt)
    {
        var readsTheSecret = chartName is not null && chartsReadingIt.Contains(chartName);
        return readsTheSecret && !string.IsNullOrEmpty(secret) ? secret : null;
    }

    /// <summary>
    /// Returns the workload's existing overrides plus any cluster-credential
    /// overrides the operator can supply, in three tiers. The broker
    /// password (<c>secrets.rabbitmq</c>) goes to the charts of
    /// <see cref="ChartsReadingBrokerPassword"/>, whatever the opt-in. The root CA
    /// (<c>secrets.rootCa</c>) is injected unconditionally whenever
    /// configured — every workload needs the same TLS trust anchor to reach
    /// the Communication Controller — but unlike every other entry here it
    /// is not secret-flagged, since the workload chart's own
    /// <c>secrets.rootCa</c> template requires a literal string to
    /// <c>b64enc</c> directly (see below). The data-store credentials
    /// (Mongo / CrateDB) are gated on the workload's
    /// <c>ReceivesClusterSecrets</c> opt-in and marked
    /// <c>IsSecret = true</c> so they flow through the per-release
    /// Kubernetes Secret rather than appearing as a plain value in the
    /// rendered manifest. Entries the operator does not have a value for
    /// are skipped silently.
    /// </summary>
    internal static IReadOnlyList<ValueOverrideDto> AppendClusterSecrets(
        IReadOnlyList<ValueOverrideDto> existing, bool receivesClusterSecrets,
        WorkloadTypeDto workloadType, OperatorOptions options, string? chartName = null)
    {
        var injected = new List<ValueOverrideDto>(6);

        // An agent host runs AI agent sessions, i.e. code the platform does not control, so its only identity is the
        // per-workload host client the controller puts on the request. It gets the TLS trust anchor (not secret, no
        // authority) and nothing else of the operator's: no broker password (it does not use the command bus), no
        // data-store credentials and no key ring whatever ReceivesClusterSecrets says, no licence or RUM token. The
        // controller forces the flag off as well; either gate alone is one edit away from a leak.
        if (!MayReceiveOperatorSecrets(workloadType))
        {
            if (string.IsNullOrEmpty(options.RootCaCertificate))
            {
                return existing;
            }

            return [new ValueOverrideDto { Path = "secrets.rootCa", Value = options.RootCaCertificate, IsSecret = false }, .. existing];
        }

        // IronOCR licence key (AB#5449). Gated on the CHART rather than on
        // ReceivesClusterSecrets: that opt-in means "this adapter talks to the
        // cluster's data stores", which has nothing to do with OCR, and reusing it
        // would hand the key to every Mongo-using adapter while withholding it from
        // an OCR-capable edge one. Only charts that actually declare
        // `secrets.ironOcrLicenseKey` can consume it — Helm silently ignores a value
        // a chart does not read, so injecting it everywhere would not break anything,
        // but it would materialise a commercial licence key into the Secret of every
        // Loxone, Modbus and Zenon pod in the estate for no purpose. Same reasoning
        // the data-store gate below is built on.
        if (SecretForChart(options.IronOcrLicenseKey, chartName, ChartsReadingIronOcrLicense) is { } ironOcrLicenseKey)
        {
            injected.Add(new ValueOverrideDto
                { Path = "secrets.ironOcrLicenseKey", Value = ironOcrLicenseKey, IsSecret = true });
        }

        // Dash0 browser-RUM ingest token. Gated on the chart for the same reason as the OCR
        // licence above, with one addition: the non-secret half of this (endpoint / dataset /
        // environment) goes to every workload via WorkloadContextValuesBuilder, so a frontend
        // chart that is missing from the allowlist gets an endpoint, no token, and silently
        // decides Dash0 is not activated. Keep the two lists in step.
        if (!string.IsNullOrEmpty(options.Dash0WebAuthToken)
            && chartName is not null
            && ChartsReadingDash0WebAuthToken.Contains(chartName))
        {
            injected.Add(new ValueOverrideDto
                { Path = "secrets.dash0WebAuthToken", Value = options.Dash0WebAuthToken, IsSecret = true });
        }

        // The RabbitMQ broker password is part of the basic controller↔adapter contract, so it does not depend on
        // ReceivesClusterSecrets: pure edge adapters (Modbus, Loxone) need the command bus too. It is one password for
        // the whole installation, so only charts that read it get it.
        if (SecretForChart(options.BrokerPassword, chartName, ChartsReadingBrokerPassword) is { } brokerPassword)
        {
            injected.Add(new ValueOverrideDto { Path = "secrets.rabbitmq", Value = brokerPassword, IsSecret = true });
        }

        // The root CA the operator itself was given trusts the same
        // private-CA cluster the workload's TLS connection to the
        // Communication Controller needs to validate. Unconditional: a workload with ReceivesClusterSecrets
        // false (e.g. the simulation adapter) still talks TLS to the
        // controller and would otherwise fail the handshake and never
        // register. Not secret-flagged: the workload chart's own
        // `secrets.rootCa` template (its `{fullname}-ca` Secret) `b64enc`s
        // `.Values.secrets.rootCa` directly and requires a plain string —
        // a `valueFrom.secretKeyRef` map there would break chart rendering.
        if (!string.IsNullOrEmpty(options.RootCaCertificate))
        {
            injected.Add(new ValueOverrideDto { Path = "secrets.rootCa", Value = options.RootCaCertificate, IsSecret = false });
        }

        // 🔴 AB#4924: an adapter POOL never receives them, whatever the entity says. These are the
        // cluster's SHARED data-store credentials — one Mongo user, one CrateDB user, every
        // tenant's data behind them. A pool member executes work for tenants other than the one
        // that owns it, and a lease is the mechanism that hands it exactly one tenant at a time;
        // a standing credential to all of them makes that mechanism decorative. What a member does
        // get is the tiers above (the RabbitMQ command bus by its chart and the TLS trust
        // anchor, neither of which carries tenant authority) plus its own per-release secret in
        // the platform namespace. The controller refuses to set ReceivesClusterSecrets on a deployment site as
        // well — two gates, one on each side of the wire, because either side alone is one edit
        // away from silence.
        //
        // 🔴 WHERE TENANT-SCOPED DATA ACCESS COMES FROM INSTEAD, precisely — this comment used to
        // assert it and the code did not yet provide it:
        //
        //   MONGO: the lease carries the borrowing tenant's database name, database user and
        //   database password (LeaseDto.DatabaseName/DatabaseUser/DatabasePassword, resolved by
        //   the controller's TenantDatabaseCredentialResolver). The member installs them for that
        //   one database through ITenantDatabaseCredentialSource and drops them — and the engine's
        //   cached, authenticated repository clients — on release. A lease whose credential cannot
        //   be resolved is refused, and a member handed a lease without one refuses to take it, so
        //   neither side can degrade into "use whatever this process happens to hold". The password
        //   itself is still installation-wide today; AB#5255 makes it per database and changes only
        //   that resolver.
        //
        //   CRATEDB: NOT covered, and deliberately. There is no per-tenant CrateDB principal to
        //   carry — one connection string per installation, tenants separated by schema — so a
        //   lease-carried stream-data credential would be time-scoped but not tenant-scoped, which
        //   is the shape of the Mongo mechanism without its substance. Withholding
        //   secrets.streamDataPassword therefore means a leased pipeline that writes an archive
        //   fails to connect rather than reaching another tenant's schema. Archive-writing
        //   pipelines stay on dedicated adapters until a per-tenant CrateDB user exists (the
        //   stream-data sibling of AB#5255).
        if (workloadType == WorkloadTypeDto.AdapterPool)
        {
            receivesClusterSecrets = false;
        }

        // Data-store credentials (Mongo / CrateDB) only matter for adapters
        // that actually open those connections. Gate on the explicit opt-in
        // so a Mongo-less Modbus pod doesn't carry Mongo creds in its Secret.
        if (receivesClusterSecrets)
        {
            if (!string.IsNullOrEmpty(options.ClusterSecrets.MongodbUserPassword))
            {
                injected.Add(new ValueOverrideDto { Path = "secrets.databaseUser", Value = options.ClusterSecrets.MongodbUserPassword, IsSecret = true });
            }
            if (!string.IsNullOrEmpty(options.ClusterSecrets.MongodbAdminPassword))
            {
                injected.Add(new ValueOverrideDto { Path = "secrets.databaseAdmin", Value = options.ClusterSecrets.MongodbAdminPassword, IsSecret = true });
            }
            if (!string.IsNullOrEmpty(options.ClusterSecrets.StreamDataPassword))
            {
                injected.Add(new ValueOverrideDto { Path = "secrets.streamDataPassword", Value = options.ClusterSecrets.StreamDataPassword, IsSecret = true });
            }

            // 🔴 E3b (AB#4924 × AB#5528): an adapter pool never reaches this line — its
            // receivesClusterSecrets is forced false above — so a pool member gets NO key ring.
            // Deliberate: a member runs work for several tenants, and a standing key ring would let
            // it reveal any tenant's SECRET values. Leased pipelines that need secrets are refused at
            // the controller's leased gate until the secret transport over the lease exists.
            AppendSecretEncryptionKeyRing(injected, options.ClusterSecrets);
        }

        if (injected.Count == 0)
        {
            return existing;
        }

        // Workload-supplied overrides win — operator-injected entries are
        // appended first so the same path coming from the entity overrides
        // the operator's value. WorkloadOverrideYamlBuilder.SetNested keeps
        // only the last value per path.
        var merged = new List<ValueOverrideDto>(existing.Count + injected.Count);
        merged.AddRange(injected);
        merged.AddRange(existing);
        return merged;
    }

    /// <summary>
    /// Kubernetes namespace a workload is deployed into (AB#4924).
    ///
    /// Everything except an adapter pool goes to <see cref="OperatorOptions.DeploymentSiteNamespace"/>,
    /// unchanged. A deployment site goes to <see cref="OperatorOptions.PlatformNamespace"/> when one is
    /// configured, because its members run work for tenants other than the one that owns it and
    /// must not sit among that tenant's own workloads (concept §4b, Q1). An unset platform
    /// namespace resolves to the deployment site namespace — see the option's documentation for why that is
    /// the correct default and not a fallback.
    /// </summary>
    internal string ResolveNamespace(WorkloadTypeDto workloadType) =>
        workloadType == WorkloadTypeDto.AdapterPool && !string.IsNullOrWhiteSpace(_options.PlatformNamespace)
            ? _options.PlatformNamespace!
            : _options.DeploymentSiteNamespace;

    /// <summary>
    /// Owner reference to the lending tenant's <c>DeploymentSite</c> CR for a deployment site workload,
    /// or <c>null</c> for anything else — and for a deployment site whose namespace is not the CR's
    /// namespace (AB#4924).
    ///
    /// 🔴 That last case is a refusal, not a gap. Kubernetes forbids cross-namespace owner
    /// references: a namespaced dependent whose owner lives elsewhere is treated as having a
    /// <i>missing</i> owner and is deleted by the garbage collector. Writing one anyway would not
    /// merely fail to clean up after a deleted tenant, it would delete a live tenant's deployment site within
    /// seconds of the deploy. So the reference is written only where it is valid, and its absence
    /// is logged where it is not.
    /// </summary>
    private async Task<V1OwnerReference?> TryResolveDeploymentSiteOwnerReferenceAsync(WorkloadDeployedDto workload,
        string ns, CancellationToken cancellationToken)
    {
        if (workload.WorkloadType != WorkloadTypeDto.AdapterPool)
        {
            return null;
        }

        if (!string.Equals(ns, _options.DeploymentSiteNamespace, StringComparison.Ordinal))
        {
            _logger.LogWarning(
                "Adapter pool '{WorkloadName}' is deployed to namespace '{Namespace}' but its tenant's DeploymentSite CR lives in '{CrNamespace}'. Kubernetes rejects cross-namespace owner references, so the pool will NOT be garbage-collected when tenant '{TenantId}' is deleted; it is removed by the controller's undeploy cascade only.",
                workload.WorkloadName, ns, _options.DeploymentSiteNamespace, workload.TenantId);
            return null;
        }

        try
        {
            var crName = DeploymentSiteManager.GetCrName(workload.TenantId, workload.DeploymentSiteRtId);
            var ownerReference =
                await _gateway.TryGetDeploymentSiteOwnerReferenceAsync(ns, crName, cancellationToken);
            if (ownerReference == null)
            {
                _logger.LogWarning(
                    "No DeploymentSite CR '{CrName}' in namespace '{Namespace}' to own adapter pool '{WorkloadName}'; deploying without an owner reference",
                    crName, ns, workload.WorkloadName);
            }

            return ownerReference;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            // Best effort, like every other cluster-state read on this path: garbage collection is
            // a safety net behind the controller's undeploy cascade, and losing the net is not a
            // reason to refuse the deploy.
            _logger.LogWarning(e,
                "Could not resolve the owner reference for adapter pool '{WorkloadName}'; deploying without one",
                workload.WorkloadName);
            return null;
        }
    }

    /// <summary>
    /// Stamps the resolved owner reference onto the Deployments helm just created (AB#4924).
    /// No-op when there is no reference to write. Best effort: the release is already installed
    /// and running at this point, and failing the deploy over a missing safety net would trade a
    /// working deployment site for a clean one.
    /// </summary>
    private async Task ApplyDeploymentSiteOwnerReferenceAsync(string release, string ns, V1OwnerReference? ownerReference,
        CancellationToken cancellationToken)
    {
        if (ownerReference == null)
        {
            return;
        }

        try
        {
            var patched = await _gateway.SetDeploymentOwnerReferenceByInstanceAsync(ns, release, ownerReference,
                cancellationToken);
            if (patched == 0)
            {
                _logger.LogWarning(
                    "Release '{Release}' has no Deployments to own in namespace '{Namespace}'; the adapter pool will not be garbage-collected with its tenant",
                    release, ns);
                return;
            }

            _logger.LogInformation(
                "Adapter pool release '{Release}': {Count} Deployment(s) now owned by DeploymentSite '{Owner}'",
                release, patched, ownerReference.Name);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(
                "Could not write the owner reference onto release '{Release}'; the adapter pool will not be garbage-collected with its tenant ({ExceptionType}): {Reason}",
                release, e.GetType().FullName, OperatorSecretName.Redact(e.ToString()));
        }
    }

    /// <summary>
    /// SECRET attribute key ring (AB#5536). Same gate as the data-store credentials: a workload
    /// that opts into <c>ReceivesClusterSecrets</c> runs the runtime engine against the cluster's
    /// MongoDB and therefore reads and writes SECRET attribute values, which need the ring. The
    /// keys are secret-flagged (they land in the operator Secret); the active key id is
    /// not a secret and renders as a plain value. Keys are emitted in ordinal kid order so the
    /// rendered values file — and with it the helm release — is stable across reconciles.
    /// </summary>
    private static void AppendSecretEncryptionKeyRing(List<ValueOverrideDto> injected, ClusterSecretsOptions clusterSecrets)
    {
        var keys = clusterSecrets.SecretEncryptionKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.Key) && !string.IsNullOrEmpty(k.Value))
            .OrderBy(k => k.Key, StringComparer.Ordinal)
            .ToList();

        foreach (var (kid, key) in keys)
        {
            injected.Add(new ValueOverrideDto { Path = $"secrets.secretEncryption.keys.{kid}", Value = key, IsSecret = true });
        }

        var activeKeyId = !string.IsNullOrWhiteSpace(clusterSecrets.SecretEncryptionActiveKeyId)
            ? clusterSecrets.SecretEncryptionActiveKeyId
            : keys.Count == 1 ? keys[0].Key : null;
        if (keys.Count > 0 && activeKeyId is not null)
        {
            injected.Add(new ValueOverrideDto { Path = "secrets.secretEncryption.activeKeyId", Value = activeKeyId, IsSecret = false });
        }

        if (!string.IsNullOrEmpty(clusterSecrets.SecretEncryptionLegacyV1Key))
        {
            injected.Add(new ValueOverrideDto { Path = "secrets.secretEncryption.legacyV1Key", Value = clusterSecrets.SecretEncryptionLegacyV1Key, IsSecret = true });
        }
    }

    /// <summary>
    /// Helm release name <c>{tenantId}-{workloadRtId}</c>. The workload's
    /// runtime entity id is a 24-char lowercase hex string and always
    /// RFC 1123 valid, so renaming the user-facing WorkloadName in the
    /// Studio does not orphan the helm release. Delegates to
    /// <see cref="K8sNaming.DnsName(int,string[])"/> so the reconciler
    /// and the DeploymentSiteManager produce identical names for
    /// matching CK identifiers.
    /// </summary>
    internal static string ReleaseName(string tenantId, string workloadRtId) =>
        K8sNaming.DnsName(K8sNaming.DefaultDnsNameMaxLength, tenantId, workloadRtId);

    internal static string SecretName(string release) => OperatorSecretName.Fixed(release);

    /// <summary>
    /// Coerces an arbitrary string into a valid Kubernetes label value.
    /// Thin wrapper around <see cref="K8sNaming.LabelValue"/> retained so
    /// existing call sites in this file and the test assembly continue to
    /// work; new code should call <see cref="K8sNaming.LabelValue"/>
    /// directly.
    /// </summary>
    internal static string SanitizeLabelValue(string value) => K8sNaming.LabelValue(value);

    /// <summary>
    /// Stable, DNS-safe alias derived from the repository URL. Same URL
    /// produces the same alias every time so repeated <c>helm repo add</c>
    /// calls are idempotent.
    /// </summary>
    internal static string RepoAlias(string repositoryUrl)
    {
        var hash = System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(repositoryUrl));
        var hex = Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
        return $"octo-{hex}";
    }
}
