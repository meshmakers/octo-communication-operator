using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>Deploys a rendered manifest as every workload kind, in both allow-list modes.</summary>
internal abstract class EveryWorkloadKindTestsBase : WorkloadReconcilerTestsBase
{
    protected const string OperatorAccount = "communication-operator";
    protected const string RepositoryUrl = "https://meshmakers.github.io/charts";

    private static readonly WorkloadTypeDto[] WorkloadKinds =
        [WorkloadTypeDto.Adapter, WorkloadTypeDto.Application, WorkloadTypeDto.AdapterPool, WorkloadTypeDto.AgentHost];

    protected static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> EveryKindAndMode(
        string[] texts) =>
        from workloadKind in WorkloadKinds
        from mode in new[] { WorkloadAllowListMode.Audit, WorkloadAllowListMode.Enforce }
        from text in texts
        select (Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>)(() => (workloadKind, mode, text));

    protected static IEnumerable<WorkloadTypeDto> EveryKind() => WorkloadKinds;

    protected static string Deployment(string podSpecLines) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" + podSpecLines +
        "      containers:\n        - name: app\n          image: docker.io/meshmakers/app:1\n          env:\n" +
        $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
        McpServerAllowListEnvironmentEntry();

    protected static string TokenSecretOf(string accountName) =>
        "\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: account-token\n  annotations:\n" +
        $"    kubernetes.io/service-account.name: {accountName}\ntype: kubernetes.io/service-account-token\n" +
        "stringData:\n  extra: never-shown-value\n";

    protected static string ChartOf(WorkloadTypeDto workloadKind) => workloadKind switch
    {
        WorkloadTypeDto.Application => "some-app",
        WorkloadTypeDto.AgentHost => "octo-mesh-agent-host",
        _ => "octo-mesh-adapter",
    };

    protected void ListForClusterScopedObjects(WorkloadTypeDto workloadKind) =>
        AllowList.ClusterScopedCharts =
            [new WorkloadAllowListChartOptions { RepositoryUrl = RepositoryUrl, ChartName = ChartOf(workloadKind) }];

    protected Task Deploy(WorkloadTypeDto workloadKind, WorkloadAllowListMode mode, string manifest,
        WorkloadReconciler? reconciler = null, IReadOnlyList<string>? ownCrdFiles = null)
    {
        AllowList.Mode = mode;
        AllowList.HelmRepositories = [RepositoryUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.0.0", manifest, [], ownCrdFiles));
        var isAgentHost = workloadKind == WorkloadTypeDto.AgentHost;
        var workload = new WorkloadDeployedDto
        {
            TenantId = TenantId,
            DeploymentSiteRtId = DeploymentSiteRtId,
            WorkloadRtId = WorkloadRtId,
            WorkloadName = WorkloadName,
            WorkloadType = workloadKind,
            RepositoryUrl = RepositoryUrl,
            ChartName = ChartOf(workloadKind),
            ChartVersion = "1.0.0",
            ReceivesClusterSecrets = false,
            ValuesYaml = string.Empty,
            Values = isAgentHost
                ? []
                : [new ValueOverrideDto { Path = "secrets.serviceAccountClientSecret", Value = "s", IsSecret = true }],
        };
        return (reconciler ?? Reconciler).DeployAsync(workload, CancellationToken.None);
    }

    protected async Task NothingWasWritten()
    {
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    protected Task InstalledWith(bool skipCrds) =>
        Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), skipCrds);
}
