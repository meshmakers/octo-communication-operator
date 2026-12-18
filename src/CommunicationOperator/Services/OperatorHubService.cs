using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
/// Background service that maintains a SignalR management connection to the Communication Controller.
/// Connects whenever <c>CommunicationControllerUri</c> is configured — required in both
/// central and edge modes so that deployment site register/unregister, workload deploys, and tenant
/// lifecycle events flow through the hub. The <c>AutoManageDeploymentSites</c> flag only gates the
/// secondary behavior of auto-creating/auto-deleting <c>DeploymentSite</c> CRs in
/// response to <c>DeploymentSiteDeployedAsync</c> / <c>DeploymentSiteUndeployedAsync</c> events — used by the
/// central operator, not by edge operators (which receive CRs manually).
/// </summary>
public class OperatorHubService : BackgroundService, IOperatorHubCallbacks, IOperatorHubInvoker
{
    private readonly ILogger<OperatorHubService> _logger;
    private readonly OperatorOptions _options;
    private readonly IOperatorHubClientFactory _clientFactory;
    private readonly IDeploymentSiteManager _deploymentSiteManager;
    private readonly IWorkloadReconciler _workloadReconciler;
    private readonly IServiceProvider _serviceProvider;

    // Set in ExecuteAsync once the client is constructed; consumed by the
    // workload-deploy callback to report success / failure back to the
    // controller, and by IOperatorHubInvoker for deployment site register / unregister.
    // Stays null when no CommunicationControllerUri is configured (the
    // service returns early without building a client).
    private IOperatorHubClient? _client;

    // AB#11118: completed once the current connection ran RegisterOperatorAsync and declared its workload kinds
    // (also when that failed). A DeploymentSite CR reconcile registers its site through RegisterDeploymentSiteAsync,
    // and the controller replays the site's queued workloads on that registration; registered before the
    // declaration, the controller would take this operator for one without agent host support. So the CR path waits
    // here, and so does the registration retry loop. Replaced by a pending gate when a connection is created and at the
    // start of every connect callback, before the callback resets the registration state.
    private volatile TaskCompletionSource _workloadTypesDeclared = NewDeclarationGate();

    // The host's stopping token, set at the start of ExecuteAsync; ends a held CR-path registration on shutdown.
    private CancellationToken _stoppingToken = CancellationToken.None;

    // Latches to 1 the first time a controller rejects
    // ReportWorkloadDeploymentProgressAsync with HubException (older
    // controller build that does not implement the method). Subsequent calls
    // are still attempted — they will keep throwing — but the warning log
    // fires only once so the watcher's 3-second pulse does not flood the log.
    private int _progressUnsupportedLogged;

    // Same once-only latch for ReportWorkloadScaleStatusAsync (AB#4917) —
    // rejected by controller builds that pre-date the on-demand lifecycle.
    private int _scaleStatusUnsupportedLogged;

    // AB#10423: the SignalR client runs the hub handlers of one connection one after the other.
    // Workload commands (helm installs, ~45 s each) therefore run in this queue - one at a time per
    // helm release, WorkloadCommandConcurrency releases in parallel - and their handlers return at
    // once, so site and tenant messages are never held back behind a burst of installs. Created on
    // first use, so the options are read when the first command arrives.
    private readonly Lazy<KeyedWorkQueue> _workloadQueue;

    // Tenant pre-update handling waits a few seconds between unregister and re-register; it runs
    // here, one at a time per tenant, instead of on the hub handler.
    private readonly Lazy<KeyedWorkQueue> _tenantQueue;

    // AB#10423: deployment sites the controller handed to this operator as new (DeploymentSiteDeployed, or a site
    // first seen on a reconnect) and when. Workload commands of such a site go into the priority lane of the
    // workload queue for NewSitePriorityWindow: a new tenant waiting for its first adapter must not queue behind
    // a rollout of upgrades to adapters that keep running meanwhile.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string TenantId, string DeploymentSiteRtId), DateTimeOffset>
        _newSites = new();

    /// <summary>How long the workload commands of a new deployment site take the priority lane (AB#10423).</summary>
    internal TimeSpan NewSitePriorityWindow { get; set; } = TimeSpan.FromMinutes(10);

    public OperatorHubService(
        ILogger<OperatorHubService> logger,
        IOptions<OperatorOptions> options,
        IOperatorHubClientFactory clientFactory,
        IDeploymentSiteManager deploymentSiteManager,
        IWorkloadReconciler workloadReconciler,
        IServiceProvider serviceProvider)
    {
        _logger = logger;
        _options = options.Value;
        _clientFactory = clientFactory;
        _deploymentSiteManager = deploymentSiteManager;
        _workloadReconciler = workloadReconciler;
        _workloadQueue = new Lazy<KeyedWorkQueue>(
            () => new KeyedWorkQueue(_logger, "workload", _options.WorkloadCommandConcurrency));
        _tenantQueue = new Lazy<KeyedWorkQueue>(
            () => new KeyedWorkQueue(_logger, "tenant pre-update", int.MaxValue));
        // IDeploymentSiteService is resolved lazily to break the DI cycle: DeploymentSiteService
        // depends on IOperatorHubInvoker (this class), and we depend on
        // IDeploymentSiteService here. Both are singletons; lazy resolution defers the
        // lookup until ExecuteAsync runs.
        _serviceProvider = serviceProvider;
    }

    /// <inheritdoc />
    public bool IsConnected => _client?.IsAlive ?? false;

    /// <inheritdoc />
    public async Task<bool> RegisterDeploymentSiteAsync(string tenantId, string deploymentSiteRtId,
        CancellationToken cancellationToken = default)
    {
        var client = _client;
        if (client == null || !client.IsAlive)
        {
            _logger.LogDebug(
                "Operator-hub not connected; skipping RegisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId} (will be replayed on reconnect)",
                tenantId, deploymentSiteRtId);
            return false;
        }
        if (!await WaitForWorkloadTypeDeclarationAsync(tenantId, deploymentSiteRtId, cancellationToken))
        {
            return false;
        }

        try
        {
            await client.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
            return true;
        }
        catch (InvalidOperationException ex) when (IsConnectionNotActive(ex))
        {
            // AB#6418: IsAlive is true while the connection is Connecting/Reconnecting, but invoking a
            // hub method then throws "The 'InvokeCoreAsync' method cannot be called if the connection
            // is not active". That is the same "hub is down" case as above, not a failed reconcile:
            // the connect callback registers every owned site once the connection is back.
            _logger.LogDebug(ex,
                "Operator-hub connection not active; deferring RegisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId} (will be replayed on reconnect)",
                tenantId, deploymentSiteRtId);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task UnregisterDeploymentSiteAsync(string tenantId, string deploymentSiteRtId)
    {
        var client = _client;
        if (client == null || !client.IsAlive)
        {
            _logger.LogDebug(
                "Operator-hub not connected; skipping UnregisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
            return;
        }
        try
        {
            await client.UnregisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
        }
        catch (InvalidOperationException ex) when (IsConnectionNotActive(ex))
        {
            _logger.LogDebug(ex,
                "Operator-hub connection not active; skipping UnregisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
        }
    }

    // SignalR's HubConnection throws a plain InvalidOperationException with this wording when a hub
    // method is invoked while the connection is not Connected.
    private static bool IsConnectionNotActive(InvalidOperationException ex) =>
        ex.Message.Contains("connection is not active", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task ReportDeployedDeploymentSiteAsync(string tenantId, string deploymentSiteRtId)
    {
        // Edge operators must NOT call ReportDeployedStateAsync — the
        // controller-side handler rejects them with a HubException. Skip at
        // the source so every CR reconcile on an edge operator doesn't emit
        // an avoidable error audit event on the controller.
        if (!_options.AutoManageDeploymentSites)
        {
            return;
        }
        var client = _client;
        if (client == null || !client.IsAlive)
        {
            // Same contract as RegisterDeploymentSiteAsync: when the hub is down we
            // skip. The next bulk reverse-sync (fired from the reconnect
            // callback once the connection is restored) covers the gap as
            // long as the deployment site is in DeploymentSiteService.GetDeploymentSites() at that point.
            _logger.LogDebug(
                "Operator-hub not connected; skipping per-deployment-site reverse-sync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
            return;
        }
        try
        {
            await client.ReportDeployedStateAsync(new[]
            {
                new OperatorDeployedDeploymentSiteReportDto
                {
                    TenantId = tenantId,
                    DeploymentSiteRtId = deploymentSiteRtId,
                    DeploymentSiteName = string.Empty,
                    WorkloadRtIds = Array.Empty<string>(),
                },
            });
        }
        catch (Exception ex)
        {
            // Best-effort, same rationale as the bulk reverse-sync: a missing
            // / older controller-side contract must not break the per-CR
            // reconcile loop. Log so the drift is at least diagnosable.
            _logger.LogWarning(ex,
                "Failed to send per-deployment-site reverse-sync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
        }
    }

    /// <inheritdoc />
    public async Task ReportWorkloadDeploymentProgressAsync(WorkloadDeploymentProgressDto progress)
    {
        var client = _client;
        if (client == null || !client.IsAlive)
        {
            return;
        }

        try
        {
            await client.ReportWorkloadDeploymentProgressAsync(progress with
            {
                Message = OperatorSecretName.Redact(progress.Message),
            });
        }
        catch (HubException ex)
        {
            // Older controller builds reject the call with "Method does not
            // exist on the server". Log once and keep degrading silently —
            // the watcher fires every few seconds and we don't want every
            // tick to dump a stack trace.
            if (Interlocked.CompareExchange(ref _progressUnsupportedLogged, 1, 0) == 0)
            {
                _logger.LogWarning(ex,
                    "Controller does not accept ReportWorkloadDeploymentProgressAsync — falling back to terminal status reports. Upgrade the controller to enable live deploy feedback.");
            }
        }
        catch (Exception ex)
        {
            // Connection drop mid-call, serializer mismatch on an in-flight
            // upgrade, etc. — log at debug because the next tick will retry
            // and the terminal status report still goes through.
            _logger.LogDebug(ex,
                "ReportWorkloadDeploymentProgressAsync failed for tenant '{TenantId}', workload '{WorkloadName}'",
                progress.TenantId, progress.WorkloadName);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        if (string.IsNullOrWhiteSpace(_options.CommunicationControllerUri))
        {
            _logger.LogWarning(
                "CommunicationControllerUri is not configured, operator hub service will not start " +
                "(deployment site register/unregister and workload-deploy events will be unavailable)");
            return;
        }

        _logger.LogInformation(
            "Starting operator hub service in {Mode} mode, connecting to controller at {ControllerUri}",
            _options.AutoManageDeploymentSites ? "central (AutoManageDeploymentSites=true)" : "edge (AutoManageDeploymentSites=false)",
            _options.CommunicationControllerUri);

        var clientOptions = new OperatorHubClientOptions
        {
            EndpointUri = _options.CommunicationControllerUri
        };

        var client = _clientFactory.Create(clientOptions, this);
        _workloadTypesDeclared = NewDeclarationGate();
        _client = client;

        var onReconnect = async (bool isReconnect) =>
        {
            _logger.LogInformation("Registering operator with controller (reconnect: {IsReconnect})", isReconnect);

            // Flip every owned deployment site to unregistered before replaying the
            // registrations below. A deployment site that registered fine on a PREVIOUS
            // connection but fails now would otherwise keep a stale
            // IsRegistered=true and be invisible to the periodic retry loop.
            var deploymentSiteService = _serviceProvider.GetRequiredService<IDeploymentSiteService>();

            // Hold the CR-path registrations (RegisterDeploymentSiteAsync) and the registration retry loop until this
            // connection declared its workload kinds. The gate of the first connect is the pending one set when the
            // client was created; on a reconnect the previous connection's gate is completed, so a new pending one
            // replaces it here - before the reset below, so a retry tick never sees a reset site and a completed gate.
            var declaration = _workloadTypesDeclared;
            if (declaration.Task.IsCompleted)
            {
                declaration = NewDeclarationGate();
                _workloadTypesDeclared = declaration;
            }

            deploymentSiteService.ResetRegistrationState();

            // Declare our mode to the controller so it can validate that we
            // only register deployment sites whose Environment matches it (central op
            // → Cloud, edge op → Edge). Without this declaration the
            // controller treats us as legacy and skips enforcement.
            var deployedDeploymentSites = (await client.RegisterOperatorAsync(_options.AutoManageDeploymentSites)).ToArray();

            // Before any deployment site registers (its registration replays queued workloads), on this
            // callback's replay below and on the CR path held above: tell the controller which workload kinds
            // this operator deploys with their own handling, so it never sends one this build would deploy as
            // another kind. An older controller without the method is no failure (see the method).
            await DeclareSupportedWorkloadTypesAsync(client);

            // Released only after both calls succeeded. When RegisterOperatorAsync or the declaration throws, the
            // gate stays pending: the retry loop skips its ticks and a CR-path registration waits until the next
            // callback run (which reuses this pending gate, above) declared, or is deferred after
            // DeclarationWaitTimeout or when its reconcile or the host stops. No site registers on a connection that
            // did not declare its workload kinds.
            declaration.TrySetResult();

            if (_options.AutoManageDeploymentSites)
            {
                _logger.LogInformation("Registered with controller as central operator, {DeploymentSiteCount} deployed Cloud deployment sites to manage",
                    deployedDeploymentSites.Length);
            }
            else
            {
                // AB#6418: the line used to read "Registered with controller, 19 deployed Cloud
                // deployment sites" on an edge operator too, which looked like it owned them. An edge
                // operator never acts on Cloud sites (they belong to the central operator); current
                // controllers send it none, older ones send the full list, which is ignored below.
                _logger.LogInformation(
                    "Registered with controller as edge operator; the controller listed {DeploymentSiteCount} Cloud deployment site(s) of the central operator, ignored here",
                    deployedDeploymentSites.Length);
            }

            // Same gate as DeploymentSiteDeployedAsync: auto-CR-creation is the central
            // operator's job. Without this check an edge operator would
            // materialize CRs (and broker secrets) for every Cloud deployment site the
            // controller knows about on every (re)connect, then register them
            // as if it owned them — workload events would then route to the
            // edge cluster too.
            if (_options.AutoManageDeploymentSites)
            {
                foreach (var deploymentSite in deployedDeploymentSites)
                {
                    // AB#10423: one site whose CR cannot be created must not stop the CRs of the
                    // others nor the registration replay below.
                    // A CR created now belongs to a site that is new to this operator - created while the
                    // connection was down or while the operator restarted - so its workloads take the priority
                    // lane. A site whose CR survived the restart is not new. The mark is set BEFORE the create:
                    // the create starts the CR reconcile, which registers the site, and the controller then sends
                    // the queued workloads at once - they must find the mark (Ariadne, AB#10423). It is taken back
                    // when the CR existed already or the create failed.
                    var key = (deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
                    var hadMark = _newSites.TryGetValue(key, out var earlierMark);
                    MarkNewSite(deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
                    var created = false;
                    try
                    {
                        created = await _deploymentSiteManager.CreateDeploymentSiteAsync(deploymentSite.TenantId,
                            deploymentSite.DeploymentSiteRtId);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "Failed to create DeploymentSite CR for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId} on (re)connect",
                            deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
                    }

                    if (!created)
                    {
                        // Not new after all: restore what was there before (an earlier DeploymentSiteDeployed mark stays).
                        if (hadMark)
                        {
                            _newSites[key] = earlierMark;
                        }
                        else
                        {
                            _newSites.TryRemove(key, out _);
                        }
                    }
                }
            }
            else if (deployedDeploymentSites.Length > 0)
            {
                _logger.LogDebug(
                    "AutoManageDeploymentSites=false: skipping CR creation for {DeploymentSiteCount} deployed Cloud deployment sites returned by RegisterOperatorAsync",
                    deployedDeploymentSites.Length);
            }

            // Replay deployment site registrations for every DeploymentSite CR the
            // operator currently owns. On a fresh connect this is empty (CRs
            // arrive via DeploymentSiteDeployedAsync afterwards), on a reconnect this
            // is what flips every deployment site back to Online.
            var ownedDeploymentSites = deploymentSiteService.GetDeploymentSites().ToArray();
            foreach (var deploymentSite in ownedDeploymentSites)
            {
                try
                {
                    await client.RegisterDeploymentSiteAsync(deploymentSite.Entity.Spec.TenantId,
                        deploymentSite.Entity.Spec.DeploymentSiteRtId);
                    deploymentSite.IsRegistered = true;
                }
                catch (Exception ex)
                {
                    // Leave IsRegistered=false (reset above) so the periodic
                    // retry loop picks the deployment site up — the controller may have
                    // rejected the call transiently (e.g. CkCache still
                    // warming up during a parallel service startup, AB#4371).
                    _logger.LogWarning(ex,
                        "Failed to re-register deployment site rtId {DeploymentSiteRtId} for tenant '{TenantId}' on reconnect; " +
                        "the periodic registration retry will pick it up",
                        deploymentSite.Entity.Spec.DeploymentSiteRtId, deploymentSite.Entity.Spec.TenantId);
                }
            }

            // Reverse-sync: tell the controller which deployment sites we currently have
            // an active CR for so it can lift any DeploymentState that drifted
            // back to Pending (e.g. operator pod was restarted while the
            // controller stayed up, the CR survived in k8s but the controller's
            // in-memory tracking was lost). Cloud-only by hub contract — edge
            // operators would be rejected with a HubException. Workload-level
            // reverse-sync is NOT yet covered: the operator has no persistent
            // helm-release-to-workload-rtId mapping, so we report each deployment site
            // with an empty WorkloadRtIds list and rely on the controller's
            // own tracking + the existing DeploymentSiteDeployedAsync fan-out for
            // workloads. Documented as a follow-up in CLAUDE.md.
            if (_options.AutoManageDeploymentSites && ownedDeploymentSites.Length > 0)
            {
                var reports = ownedDeploymentSites
                    .Select(p => new OperatorDeployedDeploymentSiteReportDto
                    {
                        TenantId = p.Entity.Spec.TenantId,
                        DeploymentSiteRtId = p.Entity.Spec.DeploymentSiteRtId,
                        // CR doesn't carry the human-readable name (it lives on
                        // the controller's RtDeploymentSite.Name); the controller-side
                        // restore loads the name itself for log messages, so an
                        // empty value here is fine.
                        DeploymentSiteName = string.Empty,
                        WorkloadRtIds = Array.Empty<string>(),
                    })
                    .ToArray();

                try
                {
                    await client.ReportDeployedStateAsync(reports);
                    _logger.LogInformation(
                        "Reverse-sync sent to controller: {Count} deployment site(s)",
                        reports.Length);
                }
                catch (Exception ex)
                {
                    // Self-healing is best-effort. Failing the report does not
                    // break ongoing operations — the next deploy / undeploy
                    // event will write the state correctly anyway. Log so the
                    // partial drift is at least diagnosable.
                    _logger.LogWarning(ex,
                        "Failed to send reverse-sync to controller ({Count} deployment site(s) skipped)",
                        reports.Length);
                }
            }
        };

        var registrationRetryTask = RetryDeploymentSiteRegistrationLoopAsync(client, stoppingToken);

        var failedConnects = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await client.StartAsync(onReconnect, stoppingToken);
                client.EnableReconnect(onReconnect);
                failedConnects = 0;

                _logger.LogInformation("Operator hub connected, waiting for deployment site events");

                // Keep running until cancelled
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // AB#10423: 2 s, 4 s, 8 s … 30 s - a controller that restarts together with the
                // operator is usually back within seconds.
                failedConnects++;
                var delay = ConnectRetryDelay(failedConnects);
                _logger.LogError(ex, "Operator hub connection failed, retrying in {RetrySeconds} seconds",
                    delay.TotalSeconds);
                try
                {
                    await Task.Delay(delay, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        await registrationRetryTask;

        try
        {
            await client.StopAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error stopping operator hub client");
        }
    }

    /// <summary>
    /// Periodic self-heal for deployment site registrations that failed while the hub
    /// connection stayed alive. The reconnect callback re-registers every
    /// owned deployment site, but a registration the CONTROLLER rejects (e.g. a
    /// transient CkCache error while its tenant models are still importing
    /// during a parallel service startup) used to be logged and forgotten:
    /// the connection never drops, so no reconnect fires, and the deployment site
    /// stays orphaned — the controller then drops every workload
    /// deploy/undeploy for it ("No operator currently owns deployment site ...").
    /// Observed on prod-1, AB#4371. This loop retries every owned deployment site
    /// that is not flagged <c>IsRegistered</c> while the connection is
    /// alive; a recovered deployment site also gets the per-deployment-site reverse-sync so a
    /// drifted <c>DeploymentState</c> is restored.
    /// </summary>
    private async Task RetryDeploymentSiteRegistrationLoopAsync(IOperatorHubClient client, CancellationToken stoppingToken)
    {
        if (_options.DeploymentSiteRegistrationRetrySeconds <= 0)
        {
            _logger.LogWarning(
                "DeploymentSiteRegistrationRetrySeconds is {RetrySeconds}; deployment site-registration retry is disabled — " +
                "a registration rejected by the controller will not be re-attempted until the next reconnect",
                _options.DeploymentSiteRegistrationRetrySeconds);
            return;
        }

        var interval = TimeSpan.FromSeconds(_options.DeploymentSiteRegistrationRetrySeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!client.IsAlive)
            {
                // Connection is down: registration would no-op anyway and the
                // reconnect callback re-registers everything once it's back.
                continue;
            }

            if (!IsWorkloadTypeDeclarationCompleted)
            {
                // AB#11118: the current connection has not declared its workload kinds yet (its connect callback is still running, or
                // its RegisterOperatorAsync or declaration failed). A registration replays the site's queued workloads, so it must not reach the
                // controller before the declaration; the connect callback registers every owned site after it.
                continue;
            }

            var deploymentSiteService = _serviceProvider.GetRequiredService<IDeploymentSiteService>();
            var now = DateTimeOffset.UtcNow;
            foreach (var deploymentSite in deploymentSiteService.GetDeploymentSites()
                         .Where(p => !p.IsRegistered && p.NextRegistrationAttempt <= now))
            {
                if (!IsWorkloadTypeDeclarationCompleted)
                {
                    // A reconnect started while this tick ran: leave the rest to that connect callback.
                    break;
                }

                var tenantId = deploymentSite.Entity.Spec.TenantId;
                var deploymentSiteRtId = deploymentSite.Entity.Spec.DeploymentSiteRtId;
                var failuresBefore = deploymentSite.ConsecutiveRegistrationFailures;
                try
                {
                    await client.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
                    deploymentSite.IsRegistered = true;
                    deploymentSite.ResetRegistrationBackoff();
                    // AB#10423: this loop also registers sites that were never registered (first attempt
                    // on a connection that was still connecting) or that a tenant pre-update unregistered -
                    // not only rejected ones. The old text "after an earlier failure" sent a diagnosis the
                    // wrong way.
                    _logger.LogInformation(
                        "Registered deployment site rtId {DeploymentSiteRtId} (tenant '{TenantId}') from the registration retry loop " +
                        "({FailureCount} failed retry attempt(s) before)",
                        deploymentSiteRtId, tenantId, failuresBefore);
                    // Same follow-up as DeploymentSiteService.RegisterDeploymentSiteAsync: restore a
                    // DeploymentState that drifted while the deployment site was orphaned.
                    // Gated internally to Cloud mode; best-effort by contract.
                    await ReportDeployedDeploymentSiteAsync(tenantId, deploymentSiteRtId);
                }
                catch (Exception ex)
                {
                    // Exponential back-off per deployment site (AB#8160): a registration the
                    // controller keeps rejecting — e.g. the tenant was deleted while the
                    // DeploymentSite CR survived — must not hit the controller every tick
                    // forever. AB#10423: short first steps (seconds), capped at
                    // DeploymentSiteRegistrationRetryMaxSeconds.
                    deploymentSite.ConsecutiveRegistrationFailures++;
                    var backoff = RegistrationBackoff(deploymentSite.ConsecutiveRegistrationFailures,
                        _options.DeploymentSiteRegistrationRetrySeconds,
                        _options.DeploymentSiteRegistrationRetryMaxSeconds);
                    deploymentSite.NextRegistrationAttempt = DateTimeOffset.UtcNow + backoff;
                    _logger.LogWarning(ex,
                        "Registration retry failed for deployment site rtId {DeploymentSiteRtId} (tenant '{TenantId}'), " +
                        "{FailureCount} consecutive failure(s); next attempt in {RetrySeconds}s. " +
                        "If the tenant or the deployment site was deleted, delete the DeploymentSite CR",
                        deploymentSiteRtId, tenantId, deploymentSite.ConsecutiveRegistrationFailures, backoff.TotalSeconds);
                }
            }
        }
    }

    /// <summary>
    /// Back-off of the registration retry loop after <paramref name="consecutiveFailures"/> failed attempts
    /// (AB#8160, AB#10423): 1x, 2x, 4x … <paramref name="baseSeconds"/>, never more than
    /// <paramref name="maxSeconds"/> and never less than <paramref name="baseSeconds"/>.
    /// </summary>
    internal static TimeSpan RegistrationBackoff(int consecutiveFailures, double baseSeconds, double maxSeconds)
    {
        var cap = Math.Max(baseSeconds, maxSeconds);
        var exponent = Math.Clamp(consecutiveFailures - 1, 0, 30);
        return TimeSpan.FromSeconds(Math.Min(baseSeconds * Math.Pow(2, exponent), cap));
    }

    /// <summary>Delay before the next connect attempt after <paramref name="failedConnects"/> failed ones:
    /// 2 s, 4 s, 8 s, 16 s, then 30 s (AB#10423).</summary>
    internal static TimeSpan ConnectRetryDelay(int failedConnects) =>
        TimeSpan.FromSeconds(Math.Min(2 * Math.Pow(2, Math.Clamp(failedConnects - 1, 0, 10)), 30));

    public async Task DeploymentSiteDeployedAsync(DeployedDeploymentSiteDto deploymentSite)
    {
        _logger.LogInformation(
            "DeploymentSite deployed event received: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
            deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);

        // Auto-CR-creation is the central-operator's job. Edge operators
        // receive the same broadcast (the controller fans out to every
        // connected operator) but must ignore it — CRs there are managed
        // out-of-band (manually or by an external system).
        if (!_options.AutoManageDeploymentSites)
        {
            _logger.LogDebug(
                "AutoManageDeploymentSites=false: not auto-creating CR for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
            return;
        }

        // AB#10423: runs on the hub handler (never in the workload queue), so the CR is created - and the CR
        // reconcile registers the site - within seconds even while a burst of helm installs runs.
        MarkNewSite(deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
        try
        {
            await _deploymentSiteManager.CreateDeploymentSiteAsync(deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to create DeploymentSite CR for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                deploymentSite.TenantId, deploymentSite.DeploymentSiteRtId);
        }
    }

    public async Task DeploymentSiteUndeployedAsync(string tenantId, string deploymentSiteRtId)
    {
        _logger.LogInformation(
            "DeploymentSite undeployed event received: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
            tenantId, deploymentSiteRtId);

        if (!_options.AutoManageDeploymentSites)
        {
            _logger.LogDebug(
                "AutoManageDeploymentSites=false: not auto-deleting CR for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
            return;
        }

        try
        {
            await _deploymentSiteManager.DeleteDeploymentSiteAsync(tenantId, deploymentSiteRtId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to delete DeploymentSite CR for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                tenantId, deploymentSiteRtId);
        }
    }

    /// <summary>
    /// Hub handler: queues the deploy in the workload queue (one at a time per release) and returns at once, so
    /// the connection's next message is handled without waiting for helm (AB#10423).
    /// </summary>
    public Task WorkloadDeployedAsync(WorkloadDeployedDto workload)
    {
        _logger.LogInformation(
            "Workload deployed event received: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}, workload '{WorkloadName}', type '{WorkloadType}', chart '{ChartName}:{ChartVersion}'",
            workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadName,
            workload.WorkloadType, workload.ChartName, workload.ChartVersion);

        EnqueueWorkloadCommand(workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadRtId,
            $"deploy of workload '{workload.WorkloadName}' (tenant '{workload.TenantId}')",
            () => RunWorkloadDeployAsync(workload));
        return Task.CompletedTask;
    }

    /// <summary>Completes when every queued workload command has finished. For tests and diagnostics.</summary>
    internal Task WhenWorkloadCommandsIdleAsync() =>
        _workloadQueue.IsValueCreated ? _workloadQueue.Value.WhenIdleAsync() : Task.CompletedTask;

    /// <summary>Completes when every queued tenant pre-update has finished. For tests.</summary>
    internal Task WhenTenantCommandsIdleAsync() =>
        _tenantQueue.IsValueCreated ? _tenantQueue.Value.WhenIdleAsync() : Task.CompletedTask;

    private void EnqueueWorkloadCommand(string tenantId, string deploymentSiteRtId, string workloadRtId,
        string description, Func<Task> work)
    {
        // Key = the helm release: two helm operations on one release never run at once, and the
        // commands of a release keep the order the controller sent them in.
        var release = WorkloadReconciler.ReleaseName(tenantId, workloadRtId);
        var priority = IsNewSite(tenantId, deploymentSiteRtId);
        if (!_workloadQueue.Value.Enqueue(release, description, work, priority))
        {
            _logger.LogWarning("Operator is stopping; dropped {Description}", description);
        }
    }

    private void MarkNewSite(string tenantId, string deploymentSiteRtId)
    {
        var now = DateTimeOffset.UtcNow;
        _newSites[(tenantId, deploymentSiteRtId)] = now;
        foreach (var expired in _newSites.Where(e => now - e.Value > NewSitePriorityWindow).Select(e => e.Key).ToArray())
        {
            _newSites.TryRemove(expired, out _);
        }
    }

    /// <summary>
    /// AB#10423: whether the workload commands of a site take the priority lane - the controller handed the site to
    /// this operator as new within <see cref="NewSitePriorityWindow"/>, or its DeploymentSite CR was created within
    /// that window (also by a previous operator pod that was replaced right after).
    /// </summary>
    internal bool IsNewSite(string tenantId, string deploymentSiteRtId)
    {
        var now = DateTimeOffset.UtcNow;
        if (_newSites.TryGetValue((tenantId, deploymentSiteRtId), out var since) && now - since <= NewSitePriorityWindow)
        {
            return true;
        }

        var deploymentSiteService = _serviceProvider.GetService<IDeploymentSiteService>();
        var created = deploymentSiteService?.GetDeploymentSites()
            .FirstOrDefault(s => s.Entity.Spec.TenantId == tenantId && s.Entity.Spec.DeploymentSiteRtId == deploymentSiteRtId)
            ?.Entity.Metadata?.CreationTimestamp;
        if (!created.HasValue)
        {
            return false;
        }

        // The API server sends UTC; an unspecified kind is UTC as well.
        var createdUtc = created.Value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(created.Value, DateTimeKind.Utc)
            : created.Value.ToUniversalTime();
        return now - new DateTimeOffset(createdUtc) <= NewSitePriorityWindow;
    }

    private async Task RunWorkloadDeployAsync(WorkloadDeployedDto workload)
    {
        bool success;
        string? statusMessage;
        string? installedChartVersion = null;
        try
        {
            await _workloadReconciler.DeployAsync(workload, CancellationToken.None);
            success = true;
            statusMessage = null;
        }
        catch (Exception ex)
        {
            // Don't let a single bad workload crash the hub connection.
            _logger.LogError(ex,
                "Failed to deploy workload '{WorkloadName}' for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                workload.WorkloadName, workload.TenantId, workload.DeploymentSiteRtId);
            success = false;
            statusMessage = ex.Message;
        }

        // AB#10273: what helm actually installed - for an empty ChartVersion the version "the newest chart" resolved to.
        // Outside the deploy try/catch, so a failed or slow lookup can never turn a successful install into a failure
        // report; bounded, so a stalled API server cannot hold the report back.
        if (success)
        {
            installedChartVersion = await ReadInstalledChartVersionAsync(workload);
        }

        // Report the outcome back to the controller so the workload's
        // DeploymentState / StatusMessage on the runtime entity reflect what
        // actually happened in the cluster. Wrap the report in its own
        // try/catch — if the round-trip itself fails (e.g. the connection
        // dropped), the operator log already has the deploy outcome and the
        // next deploy attempt will set the state.
        try
        {
            await ReportDeploymentStatusAsync(workload, success, statusMessage, installedChartVersion);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to report deployment status for workload '{WorkloadName}' (tenant '{TenantId}')",
                workload.WorkloadName, workload.TenantId);
        }
    }

    /// <summary>How long the operator waits for <c>helm list</c> after a successful deploy before it reports without a version.</summary>
    internal static readonly TimeSpan InstalledChartVersionTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// AB#10273: the installed chart version for the deploy report, or <c>null</c> - never throws: a timeout,
    /// cancellation or any failure of the lookup only means the report carries no version.
    /// </summary>
    private async Task<string?> ReadInstalledChartVersionAsync(WorkloadDeployedDto workload)
    {
        using var timeout = new CancellationTokenSource(InstalledChartVersionTimeout);
        try
        {
            return await _workloadReconciler.GetInstalledChartVersionAsync(workload, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Could not read the installed chart version of workload '{WorkloadName}' (tenant '{TenantId}'); the report carries none",
                workload.WorkloadName, workload.TenantId);
            return null;
        }
    }

    private async Task ReportDeploymentStatusAsync(WorkloadDeployedDto workload, bool success, string? statusMessage,
        string? installedChartVersion = null)
    {
        var client = _client;
        if (client == null)
        {
            // No active hub connection (service never started or already
            // stopped); nothing to report to.
            return;
        }

        await client.ReportWorkloadDeploymentStatusAsync(new WorkloadDeploymentStatusDto
        {
            TenantId = workload.TenantId,
            WorkloadName = workload.WorkloadName,
            WorkloadRtId = workload.WorkloadRtId,
            Success = success,
            StatusMessage = OperatorSecretName.RedactOptional(statusMessage),
            InstalledChartVersion = success ? installedChartVersion : null,
        });
    }

    /// <summary>Hub handler: queues the scale behind the earlier commands of the release (AB#10423).</summary>
    public Task ScaleWorkloadAsync(ScaleWorkloadDto workload)
    {
        _logger.LogInformation(
            "Workload scale event received: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}, workload '{WorkloadName}', replicas {Replicas}",
            workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadName, workload.Replicas);

        EnqueueWorkloadCommand(workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadRtId,
            $"scale of workload '{workload.WorkloadName}' to {workload.Replicas} (tenant '{workload.TenantId}')",
            () => RunWorkloadScaleAsync(workload));
        return Task.CompletedTask;
    }

    private async Task RunWorkloadScaleAsync(ScaleWorkloadDto workload)
    {
        bool success;
        string? statusMessage;
        try
        {
            var patched = await _workloadReconciler.ScaleAsync(workload, CancellationToken.None);
            success = patched > 0;
            statusMessage = success
                ? $"Scaled {patched} deployment(s) to {workload.Replicas} replica(s)."
                : "No Deployments found for the workload's helm release; nothing scaled.";
        }
        catch (Exception ex)
        {
            // Same rule as deploy/undeploy: one bad workload must not crash
            // the hub connection.
            _logger.LogError(
                "Failed to scale workload '{WorkloadName}' for tenant '{TenantId}' to {Replicas} replica(s) ({ExceptionType}): {Reason}",
                workload.WorkloadName, workload.TenantId, workload.Replicas, ex.GetType().FullName,
                OperatorSecretName.Redact(ex.ToString()));
            success = false;
            statusMessage = ex.Message;
        }

        try
        {
            await ReportScaleStatusAsync(workload, success, statusMessage);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to report scale status for workload '{WorkloadName}' (tenant '{TenantId}')",
                workload.WorkloadName, workload.TenantId);
        }
    }

    private async Task ReportScaleStatusAsync(ScaleWorkloadDto workload, bool success, string? statusMessage)
    {
        var client = _client;
        if (client == null)
        {
            return;
        }

        try
        {
            await client.ReportWorkloadScaleStatusAsync(new WorkloadScaleStatusDto
            {
                TenantId = workload.TenantId,
                WorkloadRtId = workload.WorkloadRtId,
                WorkloadName = workload.WorkloadName,
                Replicas = workload.Replicas,
                Success = success,
                StatusMessage = OperatorSecretName.RedactOptional(statusMessage),
            });
        }
        catch (HubException ex)
        {
            // Older controller builds reject the method — log once, degrade
            // silently (same pattern as the deploy-progress channel). In
            // practice controller and operator ship together, so this only
            // covers a skewed rolling upgrade window.
            if (Interlocked.CompareExchange(ref _scaleStatusUnsupportedLogged, 1, 0) == 0)
            {
                _logger.LogWarning(ex,
                    "Controller does not accept ReportWorkloadScaleStatusAsync — scale acks are dropped. Upgrade the controller to enable the on-demand lifecycle state machine.");
            }
        }
    }

    /// <summary>
    /// The workload kinds this operator declares to the controller: <see cref="WorkloadReconciler.SupportedWorkloadTypes"/>,
    /// the same list the reconciler's deploy gate checks, so the declaration and the gate cannot drift apart.
    /// </summary>
    internal static IReadOnlyList<WorkloadTypeDto> SupportedWorkloadTypes => WorkloadReconciler.SupportedWorkloadTypes;

    /// <summary>How long a CR-path registration waits for the declaration of the current connection.</summary>
    internal TimeSpan DeclarationWaitTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private static TaskCompletionSource NewDeclarationGate() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Waits until the current connection declared its workload kinds (AB#11118). After
    /// <see cref="DeclarationWaitTimeout"/> the registration is deferred (false): the site stays unregistered and the
    /// connect callback's replay or the retry loop registers it after the declaration.
    /// </summary>
    private async Task<bool> WaitForWorkloadTypeDeclarationAsync(string tenantId, string deploymentSiteRtId,
        CancellationToken cancellationToken)
    {
        var declaration = _workloadTypesDeclared.Task;
        if (declaration.IsCompleted)
        {
            return true;
        }

        // The hold ends with the caller's reconcile and with the host's shutdown, not only after the timeout.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stoppingToken);
        try
        {
            await declaration.WaitAsync(DeclarationWaitTimeout, linked.Token);
            return true;
        }
        catch (TimeoutException)
        {
            _logger.LogDebug(
                "Workload kinds not declared on the operator-hub connection yet; deferring RegisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId} (will be replayed after the declaration)",
                tenantId, deploymentSiteRtId);
            return false;
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            _logger.LogDebug(
                "Canceled while waiting for the workload kind declaration; deferring RegisterDeploymentSiteAsync for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId} (will be replayed after the declaration)",
                tenantId, deploymentSiteRtId);
            return false;
        }
    }

    /// <summary>True once the current connection declared its workload kinds (an older controller without the method counts as declared).</summary>
    private bool IsWorkloadTypeDeclarationCompleted => _workloadTypesDeclared.Task.IsCompleted;

    /// <summary>
    /// Declares <see cref="SupportedWorkloadTypes"/> on the current connection. Only a controller that pre-dates the
    /// method counts as declared: SignalR answers its missing hub method with a <see cref="HubException"/> whose message
    /// carries <c>Method does not exist.</c> or <c>Unknown hub method</c> (<see cref="IsMissingHubMethod"/>); that is
    /// logged and the registration goes on (such a controller sends no agent host either). Every other
    /// <see cref="HubException"/> - a server-side failure of a current controller's handler arrives as one too - and
    /// every other failure propagates like a failed <c>RegisterOperatorAsync</c>, so the declaration gate stays pending.
    /// </summary>
    internal async Task DeclareSupportedWorkloadTypesAsync(IOperatorHubClient client)
    {
        try
        {
            await client.DeclareSupportedWorkloadTypesAsync(SupportedWorkloadTypes);
            _logger.LogInformation("Declared supported workload types to the controller: {WorkloadTypes}",
                string.Join(", ", SupportedWorkloadTypes));
        }
        catch (HubException ex) when (IsMissingHubMethod(ex))
        {
            _logger.LogWarning(ex,
                "Controller does not accept DeclareSupportedWorkloadTypesAsync; it treats this operator as supporting adapters, applications and adapter pools only. Upgrade the controller to deploy agent hosts.");
        }
    }

    /// <summary>
    /// True when <paramref name="exception"/> is SignalR's answer to a hub method the server does not have: the
    /// binding failure <c>Failed to invoke '…' due to an error on the server. HubException: Method does not exist.</c>
    /// or the dispatcher's <c>Unknown hub method '…'</c> (AB#11118). Any other server-side error is a real failure.
    /// </summary>
    internal static bool IsMissingHubMethod(HubException exception)
    {
        var message = exception.Message;
        return message.Contains("HubException: Method does not exist.", StringComparison.Ordinal) ||
               message.Equals("Method does not exist.", StringComparison.Ordinal) ||
               message.StartsWith("Unknown hub method '", StringComparison.Ordinal);
    }

    /// <summary>Hub handler: queues the undeploy behind the earlier commands of the release (AB#10423).</summary>
    public Task WorkloadUndeployedAsync(WorkloadUndeployedDto workload)
    {
        _logger.LogInformation(
            "Workload undeployed event received: tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}, workload '{WorkloadName}', type '{WorkloadType}'",
            workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadName, workload.WorkloadType);

        EnqueueWorkloadCommand(workload.TenantId, workload.DeploymentSiteRtId, workload.WorkloadRtId,
            $"undeploy of workload '{workload.WorkloadName}' (tenant '{workload.TenantId}')",
            () => RunWorkloadUndeployAsync(workload));
        return Task.CompletedTask;
    }

    private async Task RunWorkloadUndeployAsync(WorkloadUndeployedDto workload)
    {
        try
        {
            await _workloadReconciler.UndeployAsync(workload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to undeploy workload '{WorkloadName}' for tenant '{TenantId}', deployment site rtId {DeploymentSiteRtId}",
                workload.WorkloadName, workload.TenantId, workload.DeploymentSiteRtId);
        }
    }

    /// <summary>
    /// Hub handler: the pre-update unregisters the tenant's sites, waits a few seconds and registers them again.
    /// It runs in the tenant queue (one at a time per tenant) so the wait never holds back the connection's
    /// next message (AB#10423).
    /// </summary>
    public Task PreUpdateTenantAsync(string tenantId)
    {
        _logger.LogInformation("Pre-update tenant event received: tenant '{TenantId}'", tenantId);
        if (!_tenantQueue.Value.Enqueue(tenantId, $"pre-update of tenant '{tenantId}'",
                () => RunPreUpdateTenantAsync(tenantId)))
        {
            _logger.LogWarning("Operator is stopping; dropped the pre-update of tenant '{TenantId}'", tenantId);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override void Dispose()
    {
        if (_workloadQueue.IsValueCreated)
        {
            _workloadQueue.Value.Dispose();
        }

        if (_tenantQueue.IsValueCreated)
        {
            _tenantQueue.Value.Dispose();
        }

        base.Dispose();
        GC.SuppressFinalize(this);
    }

    private async Task RunPreUpdateTenantAsync(string tenantId)
    {
        try
        {
            var deploymentSiteService = _serviceProvider.GetRequiredService<IDeploymentSiteService>();
            if (deploymentSiteService is IOperatorHubCallbacks_PreUpdateTenantHandler handler)
            {
                await handler.PreUpdateTenantAsync(tenantId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to handle pre-update event for tenant '{TenantId}'", tenantId);
        }
    }
}
