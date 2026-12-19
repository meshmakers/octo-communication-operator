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

    public static IEnumerable<Func<(WorkloadTypeDto, WorkloadAllowListMode, string)>> PodsOutsideTheReleaseNamespace() =>
        EveryKindAndMode(
        [
            InNamespace("cattle-system", Deployment("      serviceAccountName: cattle\n")) +
            "\n---\napiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: cattle\n",
            InNamespace("cattle-system", Deployment("      serviceAccountName: default\n")),
            InNamespace("kube-system", Deployment(string.Empty)),
        ]);

    private static string InNamespace(string namespaceName, string manifest) =>
        manifest.Replace("metadata:\n  name: app\n", $"metadata:\n  name: app\n  namespace: {namespaceName}\n");

    /// <summary>
    ///     AB#11233 (Kassandra round 1 of the recut): in Audit the namespace rule of the allow-list only warns; a pod
    ///     outside the release namespace is still refused before the Secret and the install, in both modes.
    /// </summary>
    [Test]
    [MethodDataSource(nameof(PodsOutsideTheReleaseNamespace))]
    public async Task APodOutsideTheReleaseNamespace_IsRefusedBeforeSecretAndInstall(WorkloadTypeDto workloadKind,
        WorkloadAllowListMode mode, string manifest)
    {
        var refusal = await Assert.That(async () => await Deploy(workloadKind, mode, manifest))
            .Throws<Exception>();

        // In Audit the Secret-reference rule refuses such a pod first, and the ServiceAccount rule refuses it on its
        // own as well (WorkloadServiceAccountsTests.APodOutsideTheReleaseNamespace_IsRefused); in Enforce the
        // namespace rule of the allow-list may come first.
        await Assert.That(refusal is WorkloadSecretReferenceException or WorkloadServiceAccountException ||
                          mode == WorkloadAllowListMode.Enforce).IsTrue();
        if (mode == WorkloadAllowListMode.Audit)
        {
            await Assert.That(refusal!.Message).Contains("outside the release namespace");
        }
        await NothingWasWritten();
    }
}
