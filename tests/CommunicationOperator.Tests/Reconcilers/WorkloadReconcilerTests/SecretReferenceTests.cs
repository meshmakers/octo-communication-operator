using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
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
                $"                  name: {secretName}\n                  key: databaseAdmin\n",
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

    [Test]
    public async Task ItsOwnOperatorSecret_Deploys()
    {
        RenderWithSecretReference(WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId)));

        await Reconciler.DeployAsync(ApplicationDto(), CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }
}
