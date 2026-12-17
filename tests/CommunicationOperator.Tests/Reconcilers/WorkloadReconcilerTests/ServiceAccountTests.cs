using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Every workload kind, in both allow-list modes: a pod or a token Secret of a foreign account is refused before
///     the operator Secret and the install, <c>default</c> and an account of the own release deploy.
/// </summary>
internal class ServiceAccountTests : WorkloadReconcilerTestsBase
{
    private const string OperatorAccount = "communication-operator";
    private const string RepositoryUrl = "https://meshmakers.github.io/charts";
    private const string OwnAccount = "\n---\napiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: own-account\n";

    private static readonly WorkloadTypeDto[] WorkloadKinds =
        [WorkloadTypeDto.Adapter, WorkloadTypeDto.Application, WorkloadTypeDto.AdapterPool, WorkloadTypeDto.AgentHost];

    private static readonly string[] ForeignAccountForms =
    [
        Deployment($"      serviceAccountName: {OperatorAccount}\n"),
        Deployment($"      serviceAccount: {OperatorAccount}\n"),
        Deployment(string.Empty) + TokenSecretOf(OperatorAccount),
    ];

    private static readonly string[] AcceptedForms =
    [
        Deployment(string.Empty),
        Deployment("      serviceAccountName: default\n"),
        Deployment("      serviceAccountName: own-account\n") + OwnAccount,
        Deployment(string.Empty) + OwnAccount + TokenSecretOf("own-account"),
    ];

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> RefusedDeploys() =>
        EveryKindAndMode(ForeignAccountForms);

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> AcceptedDeploys() =>
        EveryKindAndMode(AcceptedForms);

    private static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> EveryKindAndMode(
        string[] manifests) =>
        from workloadKind in WorkloadKinds
        from mode in new[] { WorkloadAllowListMode.Audit, WorkloadAllowListMode.Enforce }
        from manifest in manifests
        select (Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>)(() => (workloadKind, mode, manifest));

    private static string Deployment(string podSpecLines) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" + podSpecLines +
        "      containers:\n        - name: app\n          image: docker.io/meshmakers/app:1\n          env:\n" +
        $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
        McpServerAllowListEnvironmentEntry();

    private static string TokenSecretOf(string accountName) =>
        "\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: account-token\n  annotations:\n" +
        $"    kubernetes.io/service-account.name: {accountName}\ntype: kubernetes.io/service-account-token\n" +
        "stringData:\n  extra: never-shown-value\n";

    private static string ChartOf(WorkloadTypeDto workloadKind) => workloadKind switch
    {
        WorkloadTypeDto.Application => "some-app",
        WorkloadTypeDto.AgentHost => "octo-mesh-agent-host",
        _ => "octo-mesh-adapter",
    };

    private Task Deploy(WorkloadTypeDto workloadKind, WorkloadAllowListMode mode, string manifest)
    {
        AllowList.Mode = mode;
        AllowList.HelmRepositories = [RepositoryUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.0.0", manifest, []));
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
        return Reconciler.DeployAsync(workload, CancellationToken.None);
    }

    [Test]
    [MethodDataSource(nameof(RefusedDeploys))]
    public async Task AForeignAccount_IsRefusedBeforeSecretAndInstall(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string manifest)
    {
        var refusal = await Assert.That(async () => await Deploy(workloadKind, mode, manifest))
            .Throws<WorkloadServiceAccountException>();

        await Assert.That(refusal!.Message).Contains("Workload ServiceAccounts");
        await Assert.That(refusal.Message).Contains(OperatorAccount);
        await Assert.That(refusal.Message).DoesNotContain("never-shown-value");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [MethodDataSource(nameof(AcceptedDeploys))]
    public async Task DefaultAndAnAccountOfTheRelease_Deploy(WorkloadTypeDto workloadKind, WorkloadAllowListMode mode,
        string manifest)
    {
        await Deploy(workloadKind, mode, manifest);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }
}
