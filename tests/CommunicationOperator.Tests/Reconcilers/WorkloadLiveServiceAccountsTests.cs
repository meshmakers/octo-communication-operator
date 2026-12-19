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
        await Assert.That(violations[0]).DoesNotContain("former-account");
        await Assert.That(violations[0]).Contains("runs under a ServiceAccount outside the release");
        await Assert.That(violations[0]).Contains("serviceAccountName: default");
    }

    [Test]
    [Arguments("v1", "List")]
    [Arguments("apps/v1", "DeploymentList")]
    [Arguments("v1", "ConfigMap")]
    [Arguments("apps/v1", "Deployment")]
    public async Task AForeignLiveAccountOfAnItem_IsRefusedWhateverTheKindOfTheList(string apiVersion, string listKind)
    {
        var list = ListOf(apiVersion, listKind, Item(string.Empty));

        await Assert.That((await Violations(list, "Deployment", "former-account")).Count).IsEqualTo(1);
    }

    [Test]
    public async Task AForeignLiveAccountOfANestedItem_IsRefused()
    {
        const string innerList = "apiVersion: v1\nkind: ConfigMap\nitems:\n";
        var list = ListOf("v1", "List", innerList + Indented(Item(string.Empty), "    "));

        await Assert.That((await Violations(list, "Deployment", "former-account")).Count).IsEqualTo(1);
    }

    [Test]
    public async Task AnItemWithAnExplicitAccount_Passes()
    {
        var list = ListOf("v1", "ConfigMap", Item("      serviceAccountName: default\n"));

        await Assert.That(await Violations(list, "Deployment", "former-account")).IsEmpty();
    }

    [Test]
    public async Task AQuotedKey_CountsLikeAPlainOne()
    {
        var explicitAccount = Workload("Deployment", "      \"serviceAccountName\": default\n");
        var quotedList = ListOf("v1", "ConfigMap", Item(string.Empty)).Replace("items:", "'items':");

        await Assert.That(await Violations(explicitAccount, "Deployment", "former-account")).IsEmpty();
        await Assert.That((await Violations(quotedList, "Deployment", "former-account")).Count).IsEqualTo(1);
    }

    [Test]
    public async Task AnAccountKubernetesDoesNotCreate_DoesNotCountForALiveOne()
    {
        var manifest = Workload("Deployment", string.Empty) +
                       OwnAccount.Replace("---\n", "---\napiVersion: v1\nkind: ConfigMap\n...\n");

        await Assert.That(await Violations(manifest, "Deployment", "own-account")).IsNotEmpty();
    }

    private static string Item(string podSpecLines) => Workload("Deployment", podSpecLines);

    private static string ListOf(string apiVersion, string listKind, string item) =>
        $"apiVersion: {apiVersion}\nkind: {listKind}\nmetadata:\n  name: list\nitems:\n" + Indented(item, "    ");

    private static string Indented(string item, string indentation)
    {
        var lines = item.TrimEnd('\n').Split('\n').Select(line => indentation + line);
        return "  - " + string.Join('\n', lines)[indentation.Length..] + "\n";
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

    /// <summary>The live read looks in the release namespace only; an object elsewhere is left to the rendered check.</summary>
    [Test]
    public async Task AnObjectOutsideTheReleaseNamespace_IsNotReadLive()
    {
        var read = false;
        var manifest = "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\n  namespace: cattle-system\n" +
                       "spec:\n  template:\n    spec:\n      containers:\n        - name: app\n          image: app:1\n";

        var violations = await WorkloadLiveServiceAccounts.ViolationsAsync(new HelmRenderedRelease("1.0.0", manifest, []),
            Namespace, (_, _, _, _) =>
            {
                read = true;
                return Task.FromResult<string?>("former-account");
            }, CancellationToken.None);

        await Assert.That(violations).IsEmpty();
        await Assert.That(read).IsFalse();
    }
}
