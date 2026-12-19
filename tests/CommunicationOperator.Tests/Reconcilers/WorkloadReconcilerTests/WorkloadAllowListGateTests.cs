using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
/// AB#10274 piece C: the operator's second gate inside <see cref="WorkloadReconciler.DeployAsync"/> - where it sits in
/// the deploy (before any secret, repository or helm step for the repository rule; between the dry run and the real
/// install for the manifest rules) and what Audit and Enforce do. Abuse cases 10 to 13 of comment 6717152.
/// </summary>
internal class WorkloadAllowListGateTests : WorkloadReconcilerTestsBase
{
    private const string AllowedRepository = "https://meshmakers.github.io/charts";

    private const string AllowedManifest =
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n      containers:\n        - name: c\n          image: docker.io/meshmakers/voest-app:1.2.3\n";

    private const string ForeignImageManifest =
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n      containers:\n        - name: c\n          image: evil.io/x:1\n";

    public WorkloadAllowListGateTests()
    {
        AllowList.HelmRepositories = [AllowedRepository];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        Gateway.IsNamespacedKindAsync("apps/v1", "Deployment", Arg.Any<CancellationToken>()).Returns(true);
    }

    private static WorkloadDeployedDto Dto(string repositoryUrl = AllowedRepository, string chartVersion = "1.2.3",
        bool isReconciliation = false) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId, WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = repositoryUrl,
        ChartName = "voest-app",
        ChartVersion = chartVersion,
        Values = [new ValueOverrideDto { Path = "db.password", Value = "p@ss", IsSecret = true }],
        IsReconciliation = isReconciliation,
    };

    private void RenderAs(string manifest, string? chartVersion = "1.2.3") =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease(chartVersion, manifest, []));

    private Task NoInstall() => Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!,
        default!, default!, default!, default, default, default);

    /// <summary>Abuse case 10: a foreign repository is refused before a secret is written or helm runs.</summary>
    [Test]
    public async Task Enforce_ForeignRepository_RefusedBeforeSecretRepoAddOrHelm()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;

        var ex = await Assert.That(async () =>
                await Reconciler.DeployAsync(Dto("https://attacker.example/charts"), CancellationToken.None))
            .Throws<WorkloadAllowListException>();

        await Assert.That(ex!.Message).Contains(WorkloadAllowList.HelmRepositoriesRule);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().EnsureRepoAsync(default!, default!, default, default, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await NoInstall();
    }

    /// <summary>Abuse case 12, Enforce: a rendered foreign image stops the deploy before the secret and the real install; the status names the rule.</summary>
    [Test]
    public async Task Enforce_ForeignRenderedImage_RefusedBeforeTheRealInstall()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        RenderAs(ForeignImageManifest);

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadAllowListException>();

        await Assert.That(ex!.Message).Contains("Workload allow-list (Enforce)");
        await Assert.That(ex.Message).Contains(WorkloadAllowList.ImageRegistriesRule);
        await Assert.That(ex.Message).Contains("evil.io/x:1");
        await Assert.That(ex.Message).DoesNotContain("p@ss");
        // The refused deploy writes nothing: the workload secret is materialized only after the check.
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await NoInstall();
    }

    /// <summary>Abuse case 12, Audit: the same deploy goes on (nothing changes before Enforce) and every rule is logged.</summary>
    [Test]
    public async Task Audit_ForeignRepositoryAndImage_DeployGoesOn_AndLogsEachRule()
    {
        var logger = new CapturingLogger<WorkloadReconciler>();
        var reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics,
            new ServiceCollection().AddSingleton(Hub).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), logger);
        RenderAs(ForeignImageManifest);

        await reconciler.DeployAsync(Dto("https://attacker.example/charts"), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "1.2.3", DeploymentSiteNamespace,
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), true);
        var warnings = logger.Entries.Where(e => e.Level == LogLevel.Warning &&
                                                 e.Message.StartsWith("Workload allow-list (Audit)", StringComparison.Ordinal) &&
                                                 e.Message.Contains("would be refused in Enforce", StringComparison.Ordinal))
            .Select(e => e.Message).ToList();
        await Assert.That(warnings.Count).IsEqualTo(2);
        await Assert.That(warnings.Any(w => w.Contains(WorkloadAllowList.HelmRepositoriesRule))).IsTrue();
        await Assert.That(warnings.Any(w => w.Contains(WorkloadAllowList.ImageRegistriesRule) && w.Contains("evil.io/x:1"))).IsTrue();
        await Assert.That(warnings.Any(w => w.Contains("p@ss"))).IsFalse();
    }

    /// <summary>Abuse case 8b: the operator never installs crds/ directories (sub-charts included) of an unlisted chart.</summary>
    [Test]
    [Arguments(WorkloadAllowListMode.Enforce, false, true)]
    [Arguments(WorkloadAllowListMode.Enforce, true, false)]
    [Arguments(WorkloadAllowListMode.Audit, false, true)]
    [Arguments(WorkloadAllowListMode.Audit, true, false)]
    public async Task SkipCrds_InEveryModeUnlessTheChartIsListed(WorkloadAllowListMode mode, bool listed, bool skip)
    {
        AllowList.Mode = mode;
        if (listed)
        {
            AllowList.ClusterScopedCharts =
                [new WorkloadAllowListChartOptions { RepositoryUrl = AllowedRepository, ChartName = "voest-app" }];
        }

        RenderAs(AllowedManifest);

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), skip);
    }

    [Test]
    public async Task Enforce_AllowedRepositoryAndManifest_Installs()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        RenderAs(AllowedManifest);

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "1.2.3", DeploymentSiteNamespace,
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), true);
    }

    /// <summary>Abuse case 11: an unpinned deploy installs exactly the chart version the dry run rendered and the check saw.</summary>
    [Test]
    public async Task UnpinnedDeploy_InstallsTheRenderedVersion()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        RenderAs(AllowedManifest, chartVersion: "2.4.0");

        await Reconciler.DeployAsync(Dto(chartVersion: ""), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), "", Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "2.4.0", DeploymentSiteNamespace,
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), true);
    }

    /// <summary>
    /// Abuse case 11b (Kassandra, full review): a version range resolves against the local repository index, which a
    /// concurrent deploy's <c>helm repo update</c> can move between the dry run and the install - the install uses
    /// the rendered version instead.
    /// </summary>
    [Test]
    public async Task VersionRange_InstallsTheRenderedVersion()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        RenderAs(AllowedManifest, chartVersion: "1.4.0");

        await Reconciler.DeployAsync(Dto(chartVersion: "^1.0"), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), "^1.0", Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "1.4.0", DeploymentSiteNamespace,
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), true);
    }

    /// <summary>Abuse case 13: a reconciliation re-dispatch (not yet deployed) is checked like a deploy.</summary>
    [Test]
    public async Task Enforce_ReconciliationRedispatch_IsCheckedLikeADeploy()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        RenderAs(ForeignImageManifest);

        await Assert.That(async () =>
                await Reconciler.DeployAsync(Dto(isReconciliation: true), CancellationToken.None))
            .Throws<WorkloadAllowListException>();

        await NoInstall();
    }

    /// <summary>Abuse case 8 through the reconciler: the scope comes from the gateway's discovery.</summary>
    [Test]
    public async Task Enforce_ClusterScopedObject_AsDiscoveryReportsIt_IsRefused()
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        Gateway.IsNamespacedKindAsync("rbac.authorization.k8s.io/v1", "ClusterRole", Arg.Any<CancellationToken>())
            .Returns(false);
        RenderAs(AllowedManifest + "---\napiVersion: rbac.authorization.k8s.io/v1\nkind: ClusterRole\nmetadata:\n  name: r\n");

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadAllowListException>();

        await Assert.That(ex!.Message).Contains(WorkloadAllowList.ClusterScopedChartsRule);
        await Gateway.DidNotReceiveWithAnyArgs().SetDeploymentOwnerReferenceByInstanceAsync(default!, default!,
            default(V1OwnerReference)!, default);
        await NoInstall();
    }
}
