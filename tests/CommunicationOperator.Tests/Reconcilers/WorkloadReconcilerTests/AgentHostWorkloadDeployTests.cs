using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     An agent host workload goes through the same deploy path as an adapter or application: tenant namespace,
///     chart-version keep on a reconciliation, replica pin, stale Helm lock recovery. Its host client reaches the pod
///     only through the per-release Secret, never as a plain value in a values file, and the operator adds none of
///     the cluster's credentials. A kind this operator does not know is never deployed.
/// </summary>
internal class AgentHostWorkloadDeployTests : WorkloadReconcilerTestsBase
{
    private const string ChartName = "octo-mesh-agent-host";
    private const string HostClientSecret = "host-client-secret-value";

    private string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);

    private static WorkloadDeployedDto Dto(string chartVersion = "1.0.0", bool isReconciliation = false,
        WorkloadTypeDto type = WorkloadTypeDto.AgentHost, bool receivesClusterSecrets = true) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = "agent-host",
        WorkloadType = type,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = ChartName,
        ChartVersion = chartVersion,
        IsReconciliation = isReconciliation,
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = "agentHost:\n  kind: Container\n",
        Values =
        [
            new ValueOverrideDto { Path = "secrets.hostClientId", Value = "octo-agent-host-workload-x", IsSecret = true },
            new ValueOverrideDto { Path = "secrets.hostClientSecret", Value = HostClientSecret, IsSecret = true },
        ],
    };

    [Test]
    public async Task Deploy_GoesToTheTenantNamespace_EvenWithAPlatformNamespace()
    {
        Options.PlatformNamespace = "octo-platform";

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
            DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deploy_HostClientGoesIntoTheReleaseSecret_NeverAsAPlainValue()
    {
        Options.BrokerPassword = "rabbit-pwd";
        Options.ClusterSecrets.MongodbUserPassword = "mongo-user-pwd";
        var valuesText = new List<string>();
        Helm.When(h => h.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>()))
            .Do(call => valuesText.AddRange(call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText)));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.Received(1).CreateSecretAsync(DeploymentSiteNamespace,
            Arg.Is<V1Secret>(s => s.Data.Count == 2 && s.Data.ContainsKey("secrets.hostClientId") &&
                                  s.Data.ContainsKey("secrets.hostClientSecret")),
            Arg.Any<CancellationToken>());
        await Assert.That(valuesText.Count).IsGreaterThan(0);
        foreach (var text in valuesText)
        {
            await Assert.That(text).DoesNotContain(HostClientSecret);
            await Assert.That(text).DoesNotContain("rabbit-pwd");
            await Assert.That(text).DoesNotContain("mongo-user-pwd");
        }
    }

    [Test]
    public async Task Reconcile_Unpinned_KeepsTheInstalledChartVersion()
    {
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), ChartName, DeploymentSiteNamespace,
            Arg.Any<CancellationToken>()).Returns("0.9.1");

        await Reconciler.DeployAsync(Dto(string.Empty, isReconciliation: true), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "0.9.1",
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deploy_ScaledRelease_PinsTheLiveReplicaCount()
    {
        Gateway.GetDeploymentReplicasByInstanceAsync(DeploymentSiteNamespace, Release, Arg.Any<CancellationToken>())
            .Returns(new[] { 1 });

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => set["replicaCount"] == "1"), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deploy_StalePendingLock_IsCleared()
    {
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(5, "pending-upgrade"));
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, $"sh.helm.release.v1.{Release}.v5",
            Arg.Any<CancellationToken>()).Returns(DateTime.UtcNow - TimeSpan.FromHours(1));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.Received(1).DeleteSecretAsync(DeploymentSiteNamespace, $"sh.helm.release.v1.{Release}.v5",
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deploy_UnknownWorkloadType_InstallsNothing()
    {
        await Assert.That(() => Reconciler.DeployAsync(Dto(type: (WorkloadTypeDto)99), CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
    }

    /// <summary>
    ///     O1 (AB#11118): the gate follows the declared kinds, not the enum. A kind that is defined in
    ///     <see cref="WorkloadTypeDto"/> but not declared by this operator is refused before any helm run.
    /// </summary>
    [Test]
    public async Task Deploy_ADefinedButUndeclaredWorkloadType_InstallsNothing()
    {
        var reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadReconciler>.Instance)
        {
            DeclaredWorkloadTypes = [WorkloadTypeDto.Adapter, WorkloadTypeDto.Application, WorkloadTypeDto.AdapterPool]
        };

        await Assert.That(() => reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
    }

    [Test]
    public async Task DeclarationAndDeployGate_UseOneList()
    {
        await Assert.That(ReferenceEquals(
                Meshmakers.Octo.Communication.Operator.Services.OperatorHubService.SupportedWorkloadTypes,
                WorkloadReconciler.SupportedWorkloadTypes)).IsTrue();
        await Assert.That(ReferenceEquals(Reconciler.DeclaredWorkloadTypes, WorkloadReconciler.SupportedWorkloadTypes))
            .IsTrue();
    }
}
