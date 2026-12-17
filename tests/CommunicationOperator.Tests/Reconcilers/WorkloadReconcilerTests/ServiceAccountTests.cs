using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Every workload kind, in both allow-list modes: a pod or a token Secret of a foreign account is refused before
///     the operator Secret and the install, <c>default</c> and an account of the own release deploy.
/// </summary>
internal class ServiceAccountTests : EveryWorkloadKindTestsBase
{
    private const string OwnAccount = "\n---\napiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: own-account\n";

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

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> DeploysWithoutAnAccount() =>
        EveryKindAndMode([Deployment(string.Empty)]);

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
        await NothingWasWritten();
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

    [Test]
    [MethodDataSource(nameof(DeploysWithoutAnAccount))]
    public async Task AForeignAccountOfTheLivePodTemplate_IsRefusedBeforeSecretAndInstall(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string manifest)
    {
        Gateway.GetPodTemplateServiceAccountAsync(DeploymentSiteNamespace, "Deployment", "app",
            Arg.Any<CancellationToken>()).Returns(OperatorAccount);

        var refusal = await Assert.That(async () => await Deploy(workloadKind, mode, manifest))
            .Throws<WorkloadServiceAccountException>();

        await Assert.That(refusal!.Message).Contains("Deployment/app");
        await Assert.That(refusal.Message).Contains("serviceAccountName: default");
        await NothingWasWritten();
    }
}
