using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     The account rule must judge the objects Kubernetes creates from the manifest and from every hook: an account only
///     the YAML library sees proves nothing, and a use of an account only Kubernetes sees must not stay unnoticed.
/// </summary>
internal class WorkloadServiceAccountsReadingTests
{
    private const string ReleaseNamespace = "octo";
    private const string ConfigMap = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: settings\n";
    private const string OwnAccount = "apiVersion: v1\nkind: ServiceAccount\nmetadata:\n  name: app\n";

    private const string ForeignTokenSecret =
        "apiVersion: v1\nkind: Secret\nmetadata:\n  name: token\n  annotations:\n" +
        "    kubernetes.io/service-account.name: communication-operator\ntype: kubernetes.io/service-account-token\n";

    private static readonly string PodOfOwnAccount = PodOf("app");
    private static readonly string PodOfForeignAccount = PodOf("communication-operator");

    private static string PodOf(string accountName) =>
        $"apiVersion: v1\nkind: Pod\nmetadata:\n  name: runner\nspec:\n  serviceAccountName: {accountName}\n" +
        "  containers:\n    - name: app\n";

    private static IReadOnlyList<string> Judge(string manifest, params string[] hookManifests)
    {
        var hooks = hookManifests
            .Select(hookManifest => new HelmRenderedHook("templates/hook.yaml", hookManifest, ["pre-install"]))
            .ToList();
        return WorkloadServiceAccounts.Violations(new HelmRenderedRelease("1.0.0", manifest, hooks), ReleaseNamespace);
    }

    private static string InAList(string listKind, string item, string itemsKey = "items") =>
        $"apiVersion: v1\nkind: {listKind}\nmetadata:\n  name: envelope\n{itemsKey}:\n  - " +
        item.TrimEnd('\n').Replace("\n", "\n    ") + "\n";

    public static IEnumerable<Func<string>> ForeignSeparators() => RenderedManifestDocumentsTests.ForeignSeparators();

    /// <summary>A hook may not render an account at all, so its own one is refused like a foreign one.</summary>
    public static IEnumerable<Func<string>> RefusedInAHook() =>
    [
        () => PodOfForeignAccount,
        () => ForeignTokenSecret,
        () => OwnAccount
    ];

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task AnAccountKubernetesDoesNotCreate_DoesNotCount(string separator)
    {
        var manifest = ConfigMap + separator + OwnAccount;

        await Assert.That(Judge(manifest + "---\n" + PodOfOwnAccount)).IsNotEmpty();
        await Assert.That(Judge(manifest, PodOfOwnAccount)).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(RefusedInAHook))]
    public async Task AUseBehindAKeptFirstLineOfAHook_IsRefused(string refusedObject)
    {
        foreach (var firstLine in new[] { "---#: '", "---\u00A0#: '", "---\u3000#: '" })
        {
            var hook = $"{firstLine}\na: '\n{refusedObject}b: '\n{ConfigMap}# '\n";

            await Assert.That(Judge(ConfigMap, hook)).IsNotEmpty();
        }
    }

    [Test]
    [MethodDataSource(nameof(RefusedInAHook))]
    public async Task AUseInALaterDocumentOfAHook_IsRefused(string refusedObject)
    {
        foreach (var separator in new[] { "---\n", "--- # next\n", "...\n", "#\u0085---\n", "---#\n", "---\u00A0\n" })
        {
            await Assert.That(Judge(ConfigMap, ConfigMap + separator + refusedObject)).IsNotEmpty();
        }
    }

    [Test]
    [Arguments("List", "items")]
    [Arguments("ConfigMap", "items")]
    [Arguments("ConfigMap", "\"items\"")]
    [Arguments("Secret", "'items'")]
    public async Task AUseInAnItemsListOfAHook_IsRefused(string listKind, string itemsKey)
    {
        foreach (var refusedObject in new[] { PodOfForeignAccount, ForeignTokenSecret, OwnAccount })
        {
            var list = InAList(listKind, refusedObject, itemsKey);

            await Assert.That(Judge(ConfigMap, list)).IsNotEmpty();
            await Assert.That(Judge(ConfigMap, InAList("List", list))).IsNotEmpty();
        }
    }

    [Test]
    [Arguments("\"items\"")]
    [Arguments("'items'")]
    public async Task AnAccountWithAQuotedItemsKey_IsNotCreatedAndDoesNotCount(string itemsKey) =>
        await Assert.That(Judge(PodOfOwnAccount + "---\n" + OwnAccount + itemsKey + ": []\n")).IsNotEmpty();

    [Test]
    [Arguments("serviceAccountName", "\"serviceAccountName\"")]
    [Arguments("serviceAccountName", "'serviceAccount'")]
    [Arguments("  containers", "  \"containers\"")]
    public async Task AQuotedKeyOfAHookPod_CountsLikeAPlainOne(string plainKey, string quotedKey)
    {
        await Assert.That(Judge(OwnAccount, PodOfForeignAccount.Replace(plainKey, quotedKey))).HasSingleItem();
        await Assert.That(Judge(OwnAccount, PodOfOwnAccount.Replace(plainKey, quotedKey))).IsEmpty();
    }

    [Test]
    [Arguments("\ntype:", "\n\"type\":")]
    [Arguments("  annotations:", "  'annotations':")]
    [Arguments("kubernetes.io/service-account.name:", "\"kubernetes.io/service-account.name\":")]
    public async Task AQuotedKeyOfAHookTokenSecret_CountsLikeAPlainOne(string plainKey, string quotedKey)
    {
        var tokenSecret = ForeignTokenSecret.Replace(plainKey, quotedKey);

        await Assert.That(Judge(OwnAccount, tokenSecret)).HasSingleItem();
        await Assert.That(Judge(OwnAccount, tokenSecret.Replace("communication-operator", "app"))).IsEmpty();
    }

    [Test]
    public async Task AnAccountNameWithAnAnchorOrAnAlias_IsRefused()
    {
        const string aliasedHook =
            "apiVersion: v1\nkind: Pod\nmetadata:\n  name: &account app\nspec:\n  serviceAccountName: *account\n" +
            "  containers:\n    - name: app\n";

        await Assert.That(Judge(OwnAccount, aliasedHook)).IsNotEmpty();
        await Assert.That(Judge(OwnAccount, PodOf("&account app"))).IsNotEmpty();
    }
}
