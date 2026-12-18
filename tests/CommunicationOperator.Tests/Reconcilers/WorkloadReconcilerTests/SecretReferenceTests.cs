using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     A workload without cluster secrets is not judged by its value keys, so its rendered release must not name a
///     platform Secret or another release's operator Secret: the deploy is refused before the Secret and the install.
/// </summary>
internal class SecretReferenceTests : WorkloadReconcilerTestsBase
{
    private static WorkloadDeployedDto ApplicationDto() => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "some-app",
        ChartVersion = "1.0.0",
        ReceivesClusterSecrets = false,
        ValuesYaml = "secrets:\n  mongoDbPassword:\n    valueFrom:\n      secretKeyRef:\n        name: octo-mesh-backend\n",
        Values = Array.Empty<ValueOverrideDto>(),
    };

    private void RenderWithSecretReference(string secretName) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.0.0",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: app\n          image: meshmakers/app:1\n          env:\n" +
                "            - name: DB\n              valueFrom:\n                secretKeyRef:\n" +
                $"                  name: {secretName}\n                  key: databaseAdmin\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry(),
                []));

    [Test]
    [Arguments("octo-mesh-backend")]
    [Arguments("t1-otherworkload-octo-secrets")]
    public async Task APlatformOrForeignOperatorSecret_IsRefusedBeforeSecretAndInstall(string secretName)
    {
        RenderWithSecretReference(secretName);

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(ApplicationDto(), CancellationToken.None))
            .Throws<WorkloadSecretReferenceException>();

        await Assert.That(refusal!.Message).Contains(secretName);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    private static WorkloadDeployedDto AdapterDto(WorkloadTypeDto workloadType, bool receivesClusterSecrets) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = workloadType,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = workloadType == WorkloadTypeDto.AgentHost ? "octo-mesh-agent-host" : "octo-mesh-adapter",
        ChartVersion = "1.0.0",
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = string.Empty,
        Values = [new ValueOverrideDto { Path = "secrets.serviceAccountClientSecret", Value = "s", IsSecret = true }],
    };

    private async Task AssertRandomSecretIsRefusedWithoutItsName<TRefusal>(WorkloadDeployedDto workload,
        string referencedRelease) where TRefusal : Exception
    {
        var logger = new CapturingLogger<WorkloadReconciler>();
        var reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), logger);
        var randomSecretName = OperatorSecretName.NewRandom(referencedRelease);
        var randomPart = randomSecretName[(referencedRelease.Length + 1)..^"-octo-secrets".Length];
        RenderWithSecretReference(randomSecretName);

        var refusal = await Assert.That(async () => await reconciler.DeployAsync(workload, CancellationToken.None))
            .Throws<TRefusal>();

        await Assert.That(refusal!.ToString()).Contains(referencedRelease);
        await Assert.That(refusal.ToString()).DoesNotContain(randomPart);
        var loggedTexts = logger.Entries.Where(entry => entry.Level > LogLevel.Debug).Select(entry => entry.Message);
        await Assert.That(loggedTexts.Any(text => text.Contains(randomPart))).IsFalse();
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments(true, WorkloadRtId)]
    [Arguments(false, WorkloadRtId)]
    [Arguments(true, "65d5c447b420da3fb12381ff")]
    [Arguments(false, "65d5c447b420da3fb12381ff")]
    public async Task ARandomSecretOfAnEarlierDeployOrAnotherRelease_IsRefusedWithoutItsName(
        bool receivesClusterSecrets, string referencedWorkloadRtId) =>
        await AssertRandomSecretIsRefusedWithoutItsName<WorkloadSecretReferenceException>(
            AdapterDto(WorkloadTypeDto.Adapter, receivesClusterSecrets),
            WorkloadReconciler.ReleaseName(TenantId, referencedWorkloadRtId));

    [Test]
    public async Task ARandomSecretAnAgentHostNames_IsRefusedWithoutItsName() =>
        await AssertRandomSecretIsRefusedWithoutItsName<AgentHostSecretReferenceException>(
            AdapterDto(WorkloadTypeDto.AgentHost, false),
            WorkloadReconciler.ReleaseName(TenantId, "65d5c447b420da3fb12381ff"));

    [Test]
    public async Task ItsOwnOperatorSecret_Deploys()
    {
        RenderWithSecretReference(WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId)));

        await Reconciler.DeployAsync(ApplicationDto(), CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }
}
