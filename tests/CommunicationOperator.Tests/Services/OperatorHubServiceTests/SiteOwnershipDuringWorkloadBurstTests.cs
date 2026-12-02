using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Communication.Operator.Entities;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services.OperatorHubServiceTests;

/// <summary>
/// AB#10423 integration test: a new tenant's deployment site arrives while the central operator works through a
/// burst of Mesh Adapter installs (test-2, 2026-12-02: 27 installs of ~45 s held DeploymentSiteDeployed back for
/// 6.5 min). The site must be owned and its adapter installing within 30 s - on a live connection, and when the site
/// is created while the operator reconnects.
///
/// <para>
/// Real <see cref="OperatorHubService"/>, real <see cref="DeploymentSiteService"/>, real workload queue. Simulated:
/// the controller and the SignalR client by the behaviour that caused the bug - the client runs the handlers of a
/// connection one after the other, awaiting each (<see cref="SerialHubConnection"/>); the CR reconcile that
/// registers a site (KubeOps, independent of the hub handlers); helm, as installs that take
/// <see cref="InstallDuration"/>. With the old handlers (helm awaited inside the hub handler) the burst below takes
/// 24 x 3 s = 72 s before the site message is even read.
/// </para>
/// </summary>
public sealed class SiteOwnershipDuringWorkloadBurstTests : IDisposable
{
    private const int BurstSize = 24;
    private static readonly TimeSpan InstallDuration = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan OwnedWithin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AdapterInstallingWithin = TimeSpan.FromSeconds(30);

    private const string NewTenant = "ab10423new";
    private const string NewSiteRtId = "65d5c447b420da3fb1240001";
    private const string NewAdapterRtId = "65d5c447b420da3fb1240002";

    private readonly Meshmakers.Octo.Communication.Operator.Options.OperatorOptions _options = new()
    {
        AutoManageDeploymentSites = true,
        CommunicationControllerUri = "https://controller",
    };

    private readonly IOperatorHubClientFactory _clientFactory = Substitute.For<IOperatorHubClientFactory>();
    private readonly IDeploymentSiteManager _siteManager = Substitute.For<IDeploymentSiteManager>();
    private readonly IWorkloadReconciler _reconciler = Substitute.For<IWorkloadReconciler>();
    private readonly IOperatorHubClient _client = Substitute.For<IOperatorHubClient>();
    private readonly OperatorHubService _service;
    private readonly DeploymentSiteService _siteService;
    private readonly SerialHubConnection _connection = new();

    private readonly ConcurrentDictionary<string, DateTime> _deployStarted = new();
    private readonly ConcurrentDictionary<(string, string), DateTime> _registered = new();
    private readonly ConcurrentDictionary<(string, string), DateTime> _crCreated = new();
    private readonly List<DeployedDeploymentSiteDto> _controllerSites = new();
    private readonly CancellationTokenSource _cts = new();
    private Func<bool, Task>? _reconnect;

    public SiteOwnershipDuringWorkloadBurstTests()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDeploymentSiteService>(_ => _siteService!);
        var provider = services.BuildServiceProvider();

        _service = new OperatorHubService(NullLogger<OperatorHubService>.Instance,
            Microsoft.Extensions.Options.Options.Create(_options), _clientFactory, _siteManager, _reconciler, provider);
        _siteService = new DeploymentSiteService(NullLogger<DeploymentSiteService>.Instance, _service);

        _clientFactory.Create(Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>()).Returns(_client);
        _client.IsAlive.Returns(true);
        _client.StartAsync(Arg.Any<Func<bool, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ci.Arg<Func<bool, Task>>()(false));
        _client.When(c => c.EnableReconnect(Arg.Any<Func<bool, Task>>()))
            .Do(ci => _reconnect = ci.Arg<Func<bool, Task>>());
        _client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(_ =>
        {
            lock (_controllerSites)
            {
                return Task.FromResult<IEnumerable<DeployedDeploymentSiteDto>>(_controllerSites.ToArray());
            }
        });

        // The controller: a site registration makes the operator its owner and flushes the workload notifications
        // it had to queue meanwhile ("No operator currently owns deployment site ... queueing").
        _client.RegisterDeploymentSiteAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(ci =>
        {
            var key = (ci.ArgAt<string>(0), ci.ArgAt<string>(1));
            if (_registered.TryAdd(key, DateTime.UtcNow) && key == (NewTenant, NewSiteRtId))
            {
                _connection.Send(() => _service.WorkloadDeployedAsync(Adapter(NewTenant, NewSiteRtId, NewAdapterRtId)));
            }

            return Task.CompletedTask;
        });

        // The CR reconcile (KubeOps): runs on its own, registers the site through the hub.
        _siteManager.CreateDeploymentSiteAsync(Arg.Any<string>(), Arg.Any<string>()).Returns(ci =>
        {
            var tenantId = ci.ArgAt<string>(0);
            var siteRtId = ci.ArgAt<string>(1);
            if (tenantId.StartsWith("broken", StringComparison.Ordinal))
            {
                return Task.FromException<bool>(new InvalidOperationException("API server refused the CR"));
            }

            // CRs of the existing (burst) sites survived any restart; only a missing CR is created.
            if (tenantId.StartsWith("burst", StringComparison.Ordinal) || _preexistingCrs.ContainsKey((tenantId, siteRtId)))
            {
                return Task.FromResult(false);
            }

            if (_crCreated.TryAdd((tenantId, siteRtId), DateTime.UtcNow))
            {
                _ = Task.Run(() => _siteService.RegisterDeploymentSiteAsync(Entity(tenantId, siteRtId, _reconciledCrCreatedUtc.Value),
                    CancellationToken.None));
                return Task.FromResult(true);
            }

            return Task.FromResult(false);
        });

        // Helm: every install takes InstallDuration.
        _reconciler.DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            _deployStarted.TryAdd(ci.Arg<WorkloadDeployedDto>().WorkloadRtId, DateTime.UtcNow);
            await Task.Delay(InstallDuration);
        });
    }

    private static WorkloadDeployedDto Adapter(string tenantId, string siteRtId, string workloadRtId) => new()
    {
        TenantId = tenantId,
        DeploymentSiteRtId = siteRtId,
        WorkloadRtId = workloadRtId,
        WorkloadName = $"{tenantId}-mesh-adapter",
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "octo-mesh-adapter",
        ChartVersion = "0.1.261202024",
        IsReconciliation = true,
    };

    private static V1DeploymentSiteEntity Entity(string tenantId, string siteRtId, DateTime? createdUtc = null) => new()
    {
        Metadata = new k8s.Models.V1ObjectMeta { CreationTimestamp = createdUtc ?? DateTime.UtcNow },
        Spec = new V1DeploymentSiteEntity.V1DeploymentSiteEntitySpec { TenantId = tenantId, DeploymentSiteRtId = siteRtId },
    };

    private readonly ConcurrentDictionary<(string, string), bool> _preexistingCrs = new();

    // Creation time the simulated CR reconcile hands the site service (null = now).
    private readonly System.Runtime.CompilerServices.StrongBox<DateTime?> _reconciledCrCreatedUtc = new();

    /// <summary>
    /// The operator restarts (first connect, no reconnect): the controller lists the existing sites and the new one,
    /// and re-dispatches the interrupted upgrades of the existing sites as they register.
    /// </summary>
    private async Task StartAfterRestartWithAsync(DeployedDeploymentSiteDto newSite)
    {
        lock (_controllerSites)
        {
            for (var i = 0; i < BurstSize; i++)
            {
                _controllerSites.Add(new DeployedDeploymentSiteDto
                {
                    TenantId = $"burst{i:00}", DeploymentSiteRtId = $"65d5c447b420da3fb12300{i:00}",
                });
            }

            _controllerSites.Add(newSite);
        }

        _connection.Start(_cts.Token);
        SendBurst();
        await ((IHostedService)_service).StartAsync(CancellationToken.None);
    }

    private async Task StartAsync()
    {
        await ((IHostedService)_service).StartAsync(CancellationToken.None);
        var started = Stopwatch.StartNew();
        while (_reconnect == null && started.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(10);
        }

        await Assert.That(_reconnect).IsNotNull();
        _connection.Start(_cts.Token);
    }

    private void SendBurst()
    {
        // 24 existing tenants, each with its site owned long ago, get a new adapter chart.
        for (var i = 0; i < BurstSize; i++)
        {
            var dto = Adapter($"burst{i:00}", $"65d5c447b420da3fb12300{i:00}", $"65d5c447b420da3fb12310{i:00}");
            _connection.Send(() => _service.WorkloadDeployedAsync(dto));
        }
    }

    private async Task<TimeSpan> WaitForAsync(Func<bool> condition, TimeSpan limit, DateTime since)
    {
        while (!condition() && DateTime.UtcNow - since < limit + TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        return DateTime.UtcNow - since;
    }

    [Test]
    public async Task NewSite_SentBehindABurstOfInstalls_IsOwnedAndItsAdapterInstallsWithin30Seconds()
    {
        await StartAsync();
        SendBurst();
        await Task.Delay(200); // the burst is being worked on

        var siteCreated = DateTime.UtcNow;
        lock (_controllerSites)
        {
            _controllerSites.Add(new DeployedDeploymentSiteDto { TenantId = NewTenant, DeploymentSiteRtId = NewSiteRtId });
        }

        _connection.Send(() => _service.DeploymentSiteDeployedAsync(
            new DeployedDeploymentSiteDto { TenantId = NewTenant, DeploymentSiteRtId = NewSiteRtId }));

        var owned = await WaitForAsync(() => _registered.ContainsKey((NewTenant, NewSiteRtId)), OwnedWithin, siteCreated);
        var installing = await WaitForAsync(() => _deployStarted.ContainsKey(NewAdapterRtId), AdapterInstallingWithin, siteCreated);

        await Assert.That(owned).IsLessThan(OwnedWithin);
        await Assert.That(installing).IsLessThan(AdapterInstallingWithin);
        // The burst is still running: the adapter did not simply come after it.
        await Assert.That(_deployStarted.Count).IsLessThan(BurstSize + 1);
    }

    [Test]
    public async Task NewSite_CreatedWhileTheOperatorReconnects_IsOwnedAndItsAdapterInstallsWithin30Seconds()
    {
        await StartAsync();
        SendBurst();
        await Task.Delay(200);

        // The connection dropped; the controller created the site meanwhile (its broadcast reached no central
        // operator). The reconnect hands the operator the deployed site list.
        var siteCreated = DateTime.UtcNow;
        lock (_controllerSites)
        {
            _controllerSites.Add(new DeployedDeploymentSiteDto { TenantId = NewTenant, DeploymentSiteRtId = NewSiteRtId });
        }

        await _reconnect!(true);

        var owned = await WaitForAsync(() => _registered.ContainsKey((NewTenant, NewSiteRtId)), OwnedWithin, siteCreated);
        var installing = await WaitForAsync(() => _deployStarted.ContainsKey(NewAdapterRtId), AdapterInstallingWithin, siteCreated);

        await Assert.That(owned).IsLessThan(OwnedWithin);
        await Assert.That(installing).IsLessThan(AdapterInstallingWithin);
        await Assert.That(_service.IsNewSite(NewTenant, NewSiteRtId)).IsTrue();
        await Assert.That(_deployStarted.Count).IsLessThan(BurstSize + 1);
    }

    [Test]
    public async Task NewSite_CreatedWhileTheOperatorRestarts_IsOwnedAndItsAdapterInstallsWithin30Seconds()
    {
        // Kassandra round 1, finding 1: the CD replaces the operator pod during the burst; the new tenant's site
        // exists at the controller, its CR does not. On the first connect the CR is created - the site is new.
        // Round 2: the reconcile cache reports an old creation time, so only the "CR created now" mark can make the
        // site new - the CR-age fallback cannot.
        _reconciledCrCreatedUtc.Value = DateTime.UtcNow - TimeSpan.FromHours(1);
        var siteCreated = DateTime.UtcNow;
        await StartAfterRestartWithAsync(new DeployedDeploymentSiteDto { TenantId = NewTenant, DeploymentSiteRtId = NewSiteRtId });

        var owned = await WaitForAsync(() => _registered.ContainsKey((NewTenant, NewSiteRtId)), OwnedWithin, siteCreated);
        var installing = await WaitForAsync(() => _deployStarted.ContainsKey(NewAdapterRtId), AdapterInstallingWithin, siteCreated);

        await Assert.That(owned).IsLessThan(OwnedWithin);
        await Assert.That(installing).IsLessThan(AdapterInstallingWithin);
        await Assert.That(_deployStarted.Count).IsLessThan(BurstSize + 1);
        await Assert.That(_service.IsNewSite(NewTenant, NewSiteRtId)).IsTrue();
    }

    [Test]
    public async Task NewSite_WhoseCrThePreviousPodCreated_StillTakesThePriorityLane()
    {
        // The old pod created the CR just before it was replaced; the new pod finds the CR (KubeOps hands it the
        // existing CR at its start) - the CR's age says the site is new.
        _preexistingCrs[(NewTenant, NewSiteRtId)] = true;
        await _siteService.RegisterDeploymentSiteAsync(Entity(NewTenant, NewSiteRtId, DateTime.UtcNow - TimeSpan.FromMinutes(1)),
            CancellationToken.None);
        _registered.Clear();

        var siteCreated = DateTime.UtcNow;
        await StartAfterRestartWithAsync(new DeployedDeploymentSiteDto { TenantId = NewTenant, DeploymentSiteRtId = NewSiteRtId });

        var installing = await WaitForAsync(() => _deployStarted.ContainsKey(NewAdapterRtId), AdapterInstallingWithin, siteCreated);

        await Assert.That(installing).IsLessThan(AdapterInstallingWithin);
        await Assert.That(_service.IsNewSite(NewTenant, NewSiteRtId)).IsTrue();
        await Assert.That(_deployStarted.Count).IsLessThan(BurstSize + 1);
    }

    [Test]
    public async Task Restart_SitesWhoseCrExistsOrCannotBeCreated_AreNotMarkedNew()
    {
        // The mark is set before the create (so the controller's immediate re-send finds it) and taken back when
        // the CR existed already or the create failed.
        await StartAfterRestartWithAsync(new DeployedDeploymentSiteDto
        {
            TenantId = "broken1", DeploymentSiteRtId = "65d5c447b420da3fb1240008",
        });
        await Task.Delay(200);

        await Assert.That(_service.IsNewSite("burst00", "65d5c447b420da3fb1230000")).IsFalse();
        await Assert.That(_service.IsNewSite("broken1", "65d5c447b420da3fb1240008")).IsFalse();
    }

    [Test]
    public async Task ExistingSite_WithAnOldCr_IsNotANewSite()
    {
        await _siteService.RegisterDeploymentSiteAsync(Entity("old", "65d5c447b420da3fb1240009", DateTime.UtcNow - TimeSpan.FromHours(3)),
            CancellationToken.None);

        await Assert.That(_service.IsNewSite("old", "65d5c447b420da3fb1240009")).IsFalse();
    }

    [Test]
    public async Task Burst_NeverRunsTwoHelmOperationsOnOneRelease_AndKeepsTheConcurrencyBound()
    {
        _options.WorkloadCommandConcurrency = 4;
        var running = new ConcurrentDictionary<string, int>();
        var concurrent = 0;
        var maxConcurrent = 0;
        var overlapOnOneRelease = false;
        _reconciler.DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>()).Returns(async ci =>
        {
            var rtId = ci.Arg<WorkloadDeployedDto>().WorkloadRtId;
            if (running.AddOrUpdate(rtId, 1, (_, n) => n + 1) > 1)
            {
                overlapOnOneRelease = true;
            }

            var now = Interlocked.Increment(ref concurrent);
            lock (running)
            {
                maxConcurrent = Math.Max(maxConcurrent, now);
            }

            await Task.Delay(50);
            Interlocked.Decrement(ref concurrent);
            running.AddOrUpdate(rtId, 0, (_, n) => n - 1);
        });

        await StartAsync();
        for (var round = 0; round < 3; round++)
        {
            for (var i = 0; i < 8; i++)
            {
                var dto = Adapter($"burst{i:00}", $"65d5c447b420da3fb12300{i:00}", $"65d5c447b420da3fb12310{i:00}");
                _connection.Send(() => _service.WorkloadDeployedAsync(dto));
            }
        }

        await _connection.WhenDrainedAsync();
        await _service.WhenWorkloadCommandsIdleAsync();

        await Assert.That(overlapOnOneRelease).IsFalse();
        await Assert.That(maxConcurrent).IsLessThanOrEqualTo(4);
        await Assert.That(maxConcurrent).IsGreaterThan(1);
        await _reconciler.Received(24).DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>());
    }

    public void Dispose()
    {
        _cts.Cancel();
        _service.Dispose();
        _cts.Dispose();
    }

    /// <summary>
    /// The SignalR client's dispatch of one connection: handlers run one after the other, each awaited before the
    /// next message is read.
    /// </summary>
    private sealed class SerialHubConnection
    {
        private readonly Channel<Func<Task>> _messages = Channel.CreateUnbounded<Func<Task>>();
        private int _pending;

        public void Send(Func<Task> handler)
        {
            Interlocked.Increment(ref _pending);
            _messages.Writer.TryWrite(handler);
        }

        public void Start(CancellationToken cancellationToken) => _ = Task.Run(async () =>
        {
            await foreach (var handler in _messages.Reader.ReadAllAsync(cancellationToken))
            {
                try
                {
                    await handler();
                }
                finally
                {
                    Interlocked.Decrement(ref _pending);
                }
            }
        }, cancellationToken);

        public async Task WhenDrainedAsync()
        {
            while (Volatile.Read(ref _pending) > 0)
            {
                await Task.Delay(10);
            }
        }
    }
}
