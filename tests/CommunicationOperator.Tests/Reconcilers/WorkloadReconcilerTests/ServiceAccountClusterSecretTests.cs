using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     The openings of the cluster-secret value keys (AB#10774: <c>llmGatewayUrl</c> and an image repository the
///     cluster lists for the tenant) never open the ServiceAccount rule (AB#11233): a workload with cluster secrets
///     whose values pass is still refused when its chart names a foreign account, in both allow-list modes, before any
///     Secret or install (the dry run needs the repository); with <c>default</c> or an account of its own release it deploys.
/// </summary>
internal class ServiceAccountClusterSecretTests : EveryWorkloadKindTestsBase
{
    private const string ListedRepository = "meshmakers/fda-seen-adapter";

    /// <summary>The workload kinds that can receive cluster secrets (an agent host gets none).</summary>
    private static readonly WorkloadTypeDto[] ClusterSecretKinds =
        [WorkloadTypeDto.Adapter, WorkloadTypeDto.Application, WorkloadTypeDto.AdapterPool];

    private static readonly (string Name, ValueOverrideDto[] Overrides)[] OpenedValues =
    [
        ("llmGatewayUrl", [new ValueOverrideDto { Path = "llmGatewayUrl", Value = "http://llm-gateway.octo:8080/v1" }]),
        ("tenant image",
        [
            new ValueOverrideDto { Path = "image.repository", Value = ListedRepository },
            new ValueOverrideDto { Path = "image.tag", Value = "1.4.2" },
        ]),
    ];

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
        Deployment("      serviceAccountName: own-account\n") +
        "\n---\napiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: own-account\n",
    ];

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string, string)>> RefusedDeploys() =>
        Cases(ForeignAccountForms);

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string, string)>> AcceptedDeploys() =>
        Cases(AcceptedForms);

    private static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string, string)>> Cases(string[] manifests) =>
        from workloadKind in ClusterSecretKinds
        from mode in new[] { WorkloadAllowListMode.Audit, WorkloadAllowListMode.Enforce }
        from opened in OpenedValues
        from manifest in manifests
        select (Func<(WorkloadTypeDto, WorkloadAllowListMode, string, string)>)(() =>
            (workloadKind, mode, opened.Name, manifest));

    [Test]
    [MethodDataSource(nameof(RefusedDeploys))]
    public async Task OpenedValueKeys_DoNotOpenAForeignAccount(WorkloadTypeDto workloadKind, WorkloadAllowListMode mode,
        string openedValues, string manifest)
    {
        var refusal = await Assert.That(async () => await DeployWithClusterSecrets(workloadKind, mode, openedValues,
                manifest))
            .Throws<WorkloadServiceAccountException>();

        await Assert.That(refusal!.Message).Contains("Workload ServiceAccounts");
        await Assert.That(refusal.Message).Contains(OperatorAccount);
        await Assert.That(refusal.Message).DoesNotContain("never-shown-value");
        await NothingWasWritten();
    }

    [Test]
    [MethodDataSource(nameof(AcceptedDeploys))]
    public async Task OpenedValueKeysWithDefaultOrAnOwnAccount_Deploy(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string openedValues, string manifest)
    {
        await DeployWithClusterSecrets(workloadKind, mode, openedValues, manifest);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    /// <summary>The live pod template of the release is judged too, also for a workload whose values were opened.</summary>
    [Test]
    [Arguments(WorkloadAllowListMode.Audit)]
    [Arguments(WorkloadAllowListMode.Enforce)]
    public async Task OpenedValueKeys_DoNotOpenAForeignAccountOfTheLivePodTemplate(WorkloadAllowListMode mode)
    {
        Gateway.GetPodTemplateServiceAccountAsync(DeploymentSiteNamespace, "Deployment", "app",
            Arg.Any<CancellationToken>()).Returns(OperatorAccount);

        var refusal = await Assert.That(async () => await DeployWithClusterSecrets(WorkloadTypeDto.Adapter, mode,
                "tenant image", Deployment(string.Empty)))
            .Throws<WorkloadServiceAccountException>();

        await Assert.That(refusal!.Message).Contains("Deployment/app");
        await NothingWasWritten();
    }

    private Task DeployWithClusterSecrets(WorkloadTypeDto workloadKind, WorkloadAllowListMode mode,
        string openedValues, string manifest)
    {
        AllowList.Mode = mode;
        AllowList.HelmRepositories = [RepositoryUrl];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        AllowList.ClusterSecretTenantImages.Add(new WorkloadAllowListTenantImageOptions
        {
            TenantId = TenantId,
            Repository = ListedRepository,
        });
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.0.0", manifest, []));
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
            ReceivesClusterSecrets = true,
            ValuesYaml = string.Empty,
            Values = OpenedValues.Single(opened => opened.Name == openedValues).Overrides,
        };
        return Reconciler.DeployAsync(workload, CancellationToken.None);
    }
}
