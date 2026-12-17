using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

internal class WorkloadLiveServiceAccountsTests
{
    private const string Namespace = "octo";
    private const string OwnAccount = "---\napiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: own-account\n";

    private static string Workload(string kind, string podSpecLines) =>
        $"apiVersion: apps/v1\nkind: {kind}\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" + podSpecLines +
        "      containers:\n        - name: app\n          image: app:1\n";

    private static Task<IReadOnlyList<string>> Violations(string manifest, string kind, string? liveAccount) =>
        WorkloadLiveServiceAccounts.ViolationsAsync(new HelmRenderedRelease("1.0.0", manifest, []), Namespace,
            (liveNamespace, liveKind, liveName, _) => Task.FromResult(
                (liveNamespace, liveKind, liveName) == (Namespace, kind, "app") ? liveAccount : null),
            CancellationToken.None);

    [Test]
    [Arguments("Deployment", "")]
    [Arguments("StatefulSet", "")]
    [Arguments("ReplicaSet", "")]
    [Arguments("Deployment", "      serviceAccountName: \"\"\n")]
    [Arguments("Deployment", "      serviceAccountName: null\n")]
    [Arguments("Deployment", "      serviceAccount: default\n")]
    public async Task AForeignLiveAccountTheTemplateDoesNotReplace_IsRefused(string kind, string podSpecLines)
    {
        var violations = await Violations(Workload(kind, podSpecLines), kind, "former-account");

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains($"{kind}/app");
        await Assert.That(violations[0]).Contains("'former-account'");
        await Assert.That(violations[0]).Contains("serviceAccountName: default");
    }

    [Test]
    public async Task AForeignLiveAccountOfAListItem_IsRefused()
    {
        const string list = "apiVersion: v1\nkind: List\nitems:\n  - apiVersion: apps/v1\n    kind: Deployment\n" +
                            "    metadata:\n      name: app\n    spec:\n      template:\n        spec:\n          containers: []\n";

        await Assert.That(await Violations(list, "Deployment", "former-account")).IsNotEmpty();
    }

    [Test]
    [Arguments("      serviceAccountName: default\n", "former-account")]
    [Arguments("      serviceAccountName: own-account\n", "former-account")]
    [Arguments("", null)]
    [Arguments("", "")]
    [Arguments("", "default")]
    [Arguments("", "own-account")]
    public async Task AnExplicitAccountOrAnAcceptedLiveOne_Passes(string podSpecLines, string? liveAccount) =>
        await Assert.That(await Violations(Workload("Deployment", podSpecLines) + OwnAccount, "Deployment", liveAccount))
            .IsEmpty();
}
