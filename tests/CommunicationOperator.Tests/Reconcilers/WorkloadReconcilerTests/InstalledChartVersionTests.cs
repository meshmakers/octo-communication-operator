using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     AB#10273 (Tyr's condition 2): after a successful deploy the operator reports the chart version helm actually
///     installed for the workload's release, so a confirmed agent deploy of a workload with an empty ChartVersion
///     ("the newest chart") can record what ran. The lookup asks helm for exactly this release and chart and never
///     fails the report: an unreadable or empty answer is null.
/// </summary>
internal class InstalledChartVersionTests : WorkloadReconcilerTestsBase
{
    private const string ChartName = "octo-mesh-demo-app";

    private static WorkloadDeployedDto Dto() => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/helm-chart-build/",
        ChartName = ChartName,
        ChartVersion = string.Empty,
    };

    [Test]
    public async Task ReadsTheInstalledVersion_OfThisReleaseAndChart()
    {
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(" 0.1.261201005 ");

        var installed = await Reconciler.GetInstalledChartVersionAsync(Dto(), CancellationToken.None);

        await Assert.That(installed).IsEqualTo("0.1.261201005");
        await Helm.Received(1).GetInstalledChartVersionAsync(
            Meshmakers.Octo.Communication.Operator.Reconcilers.WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId),
            ChartName, DeploymentSiteNamespace, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task NothingInstalled_IsNull()
    {
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns("  ");

        await Assert.That(await Reconciler.GetInstalledChartVersionAsync(Dto(), CancellationToken.None)).IsNull();
    }

    [Test]
    public async Task Cancellation_Propagates()
    {
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException(canceled.Token));

        await Assert.That(async () => await Reconciler.GetInstalledChartVersionAsync(Dto(), canceled.Token))
            .Throws<OperationCanceledException>();
    }

    [Test]
    public async Task HelmFails_IsNull_AndDoesNotThrow()
    {
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("helm list failed"));

        await Assert.That(await Reconciler.GetInstalledChartVersionAsync(Dto(), CancellationToken.None)).IsNull();
    }
}
