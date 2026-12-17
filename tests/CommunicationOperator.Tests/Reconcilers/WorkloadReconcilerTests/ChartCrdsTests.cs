using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Helm creates every object under <c>crds/</c> outside the manifest the account and Secret rules judge. An unlisted
///     chart gets none of them, a listed chart only CustomResourceDefinitions.
/// </summary>
internal class ChartCrdsTests : EveryWorkloadKindTestsBase
{
    private const string Definition =
        "---\napiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\nmetadata:\n  name: things.example.io\n";

    private static readonly string[] OtherObjects =
    [
        Definition + "---\n" + Deployment($"      serviceAccountName: {OperatorAccount}\n"),
        Definition + TokenSecretOf(OperatorAccount),
        Definition + "---\n" + Deployment("      volumes:\n        - name: v\n          secret:\n            secretName: foreign\n"),
    ];

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> OtherObjectsInCrds() =>
        EveryKindAndMode(OtherObjects);

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> DefinitionsInCrds() =>
        EveryKindAndMode([Definition]);

    private void ChartHoldsCrds(string crdFiles) =>
        Helm.ShowCrdsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(crdFiles);

    [Test]
    [MethodDataSource(nameof(OtherObjectsInCrds))]
    public async Task AnUnlistedChart_IsInstalledWithoutItsCrds_AndAWarningNamesIt(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string crdFiles)
    {
        var logger = new CapturingLogger<WorkloadReconciler>();
        var reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics,
            new ServiceCollection().AddSingleton(Hub).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), logger);
        ChartHoldsCrds(crdFiles);

        await Deploy(workloadKind, mode, Deployment(string.Empty), reconciler);

        await InstalledWith(skipCrds: true);
        var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning &&
                                                     entry.Message.Contains("crds/") &&
                                                     entry.Message.Contains(ChartOf(workloadKind))).ToList();
        await Assert.That(warnings.Count).IsEqualTo(1);
        await Assert.That(warnings[0].Message).DoesNotContain("never-shown-value");
    }

    [Test]
    [MethodDataSource(nameof(OtherObjectsInCrds))]
    public async Task AListedChart_WithAnotherObjectInCrds_IsRefusedBeforeSecretAndInstall(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string crdFiles)
    {
        ListForClusterScopedObjects(workloadKind);
        ChartHoldsCrds(crdFiles);

        var refusal = await Assert.That(async () => await Deploy(workloadKind, mode, Deployment(string.Empty)))
            .Throws<WorkloadChartCrdsException>();

        await Assert.That(refusal!.Message).Contains(ChartOf(workloadKind));
        await Assert.That(refusal.Message).DoesNotContain("never-shown-value");
        await NothingWasWritten();
    }

    [Test]
    [MethodDataSource(nameof(DefinitionsInCrds))]
    public async Task AListedChart_WithDefinitionsOnly_IsInstalledWithThem(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string crdFiles)
    {
        ListForClusterScopedObjects(workloadKind);
        ChartHoldsCrds(crdFiles);

        await Deploy(workloadKind, mode, Deployment(string.Empty));

        await InstalledWith(skipCrds: false);
    }

    [Test]
    public async Task DryRunChecksAndInstall_UseTheOneDownloadedArchive()
    {
        const string archive = "/pulled/some-app-1.0.0.tgz";
        Helm.PullAsync(Arg.Is<string>(chart => chart.EndsWith("/some-app")), "1.0.0", Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(archive);

        await Deploy(WorkloadTypeDto.Application, WorkloadAllowListMode.Audit, Deployment(string.Empty));

        await Helm.Received(1).PullAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallDryRunAsync(Arg.Any<string>(), archive, Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).ShowCrdsAsync(archive, Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), archive, Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }
}
