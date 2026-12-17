using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     Kubernetes starts a new document only at a line that begins with <c>---</c> and decodes one document between two
///     such lines. Every check of a rendered release must see exactly the objects Kubernetes creates: an object only the
///     YAML library sees proves nothing, and one only Kubernetes sees must not stay unnoticed.
/// </summary>
internal class RenderedManifestDocumentsTests
{
    private const string ReleaseName = "t1-own";
    private const string ReleaseNamespace = "octo";
    private const string OwnOperatorSecret = "t1-own-octo-secrets";
    private const string PlatformSecret = "octo-mesh-backend";
    private const string ClusterValue = "https://mcp.example.test";
    private const string ConfigMap = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: settings\n";
    private const string Secret = "apiVersion: v1\nkind: Secret\nmetadata:\n  name: " + PlatformSecret + "\n";

    private static readonly string PodReadingTheSecret = Deployment(
        $"          envFrom:\n            - secretRef:\n                name: {PlatformSecret}\n");

    private static readonly string AdapterInEnforce = Deployment(
        $"          env:\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: Enforce\n");

    private static readonly string AdapterSwitchedOff = AdapterInEnforce.Replace("value: Enforce", "value: \"Off\"");

    private static readonly string AdapterWithClusterList = Deployment(
        $"          env:\n            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n              value: {ClusterValue}\n");

    private static string Deployment(string containerLines) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
        "      containers:\n        - name: app\n" + containerLines;

    private static HelmRenderedRelease Release(string manifest, params HelmRenderedHook[] hooks) =>
        new("1.0.0", manifest, hooks);

    private static HelmRenderedHook Hook(string manifest) => new("templates/hook.yaml", manifest, ["pre-install"]);

    private static IReadOnlyList<string> SecretViolations(HelmRenderedRelease release) =>
        WorkloadSecretReferences.Violations(release, ReleaseName, OwnOperatorSecret, ReleaseNamespace);

    private static Task<IReadOnlyList<WorkloadAllowListViolation>> AllowListViolations(HelmRenderedRelease release) =>
        WorkloadAllowList.ManifestViolationsAsync(release, ReleaseNamespace, "https://charts.example.test", "app",
            new WorkloadAllowListOptions(), (_, _, _) => Task.FromResult<bool?>(true), CancellationToken.None);

    private static string InAList(string listKind, string item) =>
        $"apiVersion: v1\nkind: {listKind}\nmetadata:\n  name: envelope\nitems:\n  - " +
        item.TrimEnd('\n').Replace("\n", "\n    ") + "\n";

    /// <summary>Text that starts a document for the YAML library and none for Kubernetes.</summary>
    public static IEnumerable<Func<string>> ForeignSeparators() =>
    [
        () => "...\n",
        () => "... # end\n",
        () => "#\r---\r",
        () => "#\r---\n",
        () => "#\u0085---\n",
        () => "#\u2028---\n",
        () => "#\u2029---\n"
    ];

    /// <summary>Text one of the two readers drops, ignores or reads as part of a key.</summary>
    public static IEnumerable<Func<string>> AmbiguousTexts() =>
    [
        () => "\0\n",
        () => "\u0001\n",
        () => "# note\rdata: {}\n",
        () => "# note\u0085data: {}\n",
        () => "# note\u2028data: {}\n",
        () => "\uFEFFdata: {}\n",
        () => "\uFEFF---\n",
        () => "---x\n",
        () => "----\n",
        () => "---#: '\n",
        () => "---\u00A0\n"
    ];

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task ASecretKubernetesDoesNotCreate_DoesNotCountForAPod(string separator)
    {
        var manifest = PodReadingTheSecret + "---\n" + ConfigMap + separator + Secret;

        await Assert.That(SecretViolations(Release(manifest))).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task ASecretKubernetesDoesNotCreate_DoesNotCountForAHookPod(string separator)
    {
        var release = Release(ConfigMap + separator + Secret, Hook(PodReadingTheSecret));

        await Assert.That(SecretViolations(release)).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task ASecretReferenceBehindAForeignSeparator_IsRefused(string separator)
    {
        var release = Release(ConfigMap, Hook(ConfigMap + separator + PodReadingTheSecret));

        await Assert.That(SecretViolations(release)).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(AmbiguousTexts))]
    public async Task TextTheReadersTakeDifferently_IsRefusedByEveryReader(string text)
    {
        var release = Release(AdapterInEnforce + "---\n" + ConfigMap + text);

        await Assert.That(SecretViolations(release)).IsNotEmpty();
        await Assert.That(AgentHostSecretReferences.Violations(release, ReleaseName, OwnOperatorSecret)).IsNotEmpty();
        await Assert.That(WorkloadWriteModeBound.Violations(release, "Enforce")).IsNotEmpty();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender)).IsNotEmpty();
        var allowListRules = (await AllowListViolations(release)).Select(violation => violation.Rule);
        await Assert.That(allowListRules).Contains(WorkloadAllowList.RenderedManifestRule);
    }

    /// <summary>First lines Kubernetes keeps as text of the document, or refuses; none of them is a separator.</summary>
    public static IEnumerable<Func<string>> FirstLinesThatAreNoSeparator() =>
    [
        () => "---#: ",
        () => "---#",
        () => "---\u00A0#: ",
        () => "---\u00A0",
        () => "---\u3000#: ",
        () => "---\u2003",
        () => "--- \u00A0#: ",
        () => "---\t\u3000",
        () => "---- ",
        () => "---: ",
        () => "--- a: ",
        () => "...",
        () => "... # ",
        () => "\uFEFF---",
        () => "\uFEFF"
    ];

    [Test]
    [MethodDataSource(nameof(FirstLinesThatAreNoSeparator))]
    public async Task AHookWhoseFirstLineIsNoSeparator_IsRefusedByEveryReader(string firstLine)
    {
        foreach (var lineEnd in new[] { "\n", "\r\n" })
        {
            var release = Release(ConfigMap, Hook((firstLine + "\n" + ConfigMap).Replace("\n", lineEnd)));

            await Assert.That(SecretViolations(release)).IsNotEmpty();
            await Assert.That(AgentHostSecretReferences.Violations(release, ReleaseName, OwnOperatorSecret)).IsNotEmpty();
            var allowListRules = (await AllowListViolations(release)).Select(violation => violation.Rule);
            await Assert.That(allowListRules).Contains(WorkloadAllowList.RenderedManifestRule);
            await Assert.That(WorkloadWriteModeBound.Violations(release, "AuditOnly")).IsNotEmpty();
            await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, "",
                WorkloadMcpServerAllowListProof.ChartRule.MayRender)).IsNotEmpty();
        }
    }

    [Test]
    [Arguments("---#: '")]
    [Arguments("---\u00A0#: '")]
    [Arguments("---\u3000#: '")]
    public async Task APodKubernetesReadsBehindAKeptFirstLine_DoesNotStayUnnoticed(string firstLine)
    {
        var hook = $"{firstLine}\na: '\n{PodReadingTheSecret}b: '\n{ConfigMap}# '\n";

        await Assert.That(SecretViolations(Release(ConfigMap, Hook(hook)))).IsNotEmpty();
    }

    [Test]
    [Arguments("---")]
    [Arguments("--- ")]
    [Arguments("---\t")]
    [Arguments("--- # note")]
    [Arguments("---\t# note: '")]
    [Arguments("--- \t #")]
    [Arguments("# note")]
    [Arguments("")]
    public async Task AHookThatStartsWithASeparatorOrAComment_IsRead(string firstLine)
    {
        var readingHook = Hook(firstLine + "\n" + PodReadingTheSecret);

        await Assert.That(SecretViolations(Release(Secret, readingHook))).IsEmpty();
        await Assert.That(SecretViolations(Release(ConfigMap, readingHook))).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task AnAgentHostManifestWithAForeignSeparator_IsRefused(string separator)
    {
        var release = Release(ConfigMap + separator + ConfigMap);

        await Assert.That(AgentHostSecretReferences.Violations(release, ReleaseName, OwnOperatorSecret)).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task AnAllowListedManifestWithAForeignSeparator_IsRefused(string separator)
    {
        var violations = await AllowListViolations(Release(ConfigMap + separator + ConfigMap));

        await Assert.That(violations.Select(violation => violation.Rule)).Contains(WorkloadAllowList.RenderedManifestRule);
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task AnAdapterKubernetesDoesNotCreate_ProvesNoLowerBound(string separator)
    {
        var release = Release(ConfigMap + separator + AdapterInEnforce);

        await Assert.That(WorkloadWriteModeBound.Violations(release, "Enforce")).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ForeignSeparators))]
    public async Task AnAdapterKubernetesDoesNotCreate_ProvesNoServerList(string separator)
    {
        var release = Release(ConfigMap + separator + AdapterWithClusterList);

        await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, ClusterValue)).IsNotEmpty();
    }

    [Test]
    [Arguments("List")]
    [Arguments("ConfigMap")]
    public async Task AnAdapterInAList_IsHeldToTheLowerBound(string listKind)
    {
        var release = Release(AdapterInEnforce + "---\n" + InAList(listKind, AdapterSwitchedOff));

        var violations = WorkloadWriteModeBound.Violations(release, "Enforce");

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    public async Task AnEnvironmentSourceInAList_IsSearchedForTheServerList()
    {
        var environmentSource = ConfigMap + $"data:\n  {WorkloadMcpServerAllowListProof.EnvironmentVariable}: other\n";
        var pod = Deployment("          envFrom:\n            - configMapRef:\n                name: settings\n");

        var violations = WorkloadMcpServerAllowListProof.Violations(
            Release(pod + "---\n" + InAList("List", environmentSource)), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender);

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    [Arguments("{\"apiVersion\":\"v1\",\"kind\":\"ConfigMap\"}{\"apiVersion\":\"v1\",\"kind\":\"ConfigMap\"}")]
    [Arguments("{\"apiVersion\":\"v1\",\"kind\":\"ConfigMap\"}\napiVersion: v1\nkind: ConfigMap\n")]
    public async Task SeveralJsonObjectsInOneDocument_AreRefused(string hookManifest)
    {
        await Assert.That(SecretViolations(Release(ConfigMap, Hook(hookManifest)))).IsNotEmpty();
    }

    [Test]
    [Arguments("---\n")]
    [Arguments("--- # Source: app/templates/secret.yaml\n")]
    [Arguments("---\t \n")]
    [Arguments("---\n# Source: app/templates/secret.yaml\n")]
    [Arguments("---\n# only a comment\n---\n")]
    [Arguments("---\n\n---\nnull\n---\n")]
    public async Task ASecretKubernetesCreates_CountsForAPod(string separator)
    {
        var manifest = PodReadingTheSecret + separator + Secret;

        await Assert.That(SecretViolations(Release(manifest))).IsEmpty();
        await Assert.That(SecretViolations(Release(manifest.Replace("\n", "\r\n")))).IsEmpty();
    }

    [Test]
    public async Task AnAdapterInAHook_IsHeldToTheLowerBounds()
    {
        var typeRolesVariable = WorkloadWriteModeBound.TypeRolesEnvironmentVariable;
        var readGuardVariable = WorkloadWriteModeBound.ReadGuardEnvironmentVariable;
        var environment = new[] { WorkloadWriteModeBound.EnvironmentVariable, typeRolesVariable, readGuardVariable }
            .Select(variable => $"            - name: {variable}\n              value: \"Off\"\n");
        var release = Release(ConfigMap, Hook(Deployment("          env:\n" + string.Concat(environment))));

        await Assert.That(WorkloadWriteModeBound.Violations(release, "AuditOnly")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.Violations(release, "AuditOnly", typeRolesVariable,
            "dataPermissions.minimumTypeRolesMode")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(release, "Warn")).HasSingleItem();
    }

    [Test]
    public async Task AnAdapterInAHook_IsHeldToTheServerList()
    {
        var hook = Hook(AdapterWithClusterList.Replace(ClusterValue, "https://other.example.test"));

        await Assert.That(WorkloadMcpServerAllowListProof.Violations(Release(AdapterWithClusterList, hook), ClusterValue))
            .HasSingleItem();
    }

    [Test]
    public async Task AnEnvironmentSourceInAHook_IsSearchedForTheServerList()
    {
        var environmentSource = ConfigMap + $"data:\n  {WorkloadMcpServerAllowListProof.EnvironmentVariable}: other\n";
        var pod = Deployment("          envFrom:\n            - configMapRef:\n                name: settings\n");

        await Assert.That(WorkloadMcpServerAllowListProof.Violations(Release(pod, Hook(environmentSource)), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender)).HasSingleItem();
    }

    [Test]
    public async Task AContainerInAHook_ProvesNothingForTheManifest()
    {
        await Assert.That(WorkloadWriteModeBound.Violations(Release(ConfigMap, Hook(AdapterInEnforce)), "Enforce"))
            .HasSingleItem();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(Release(ConfigMap, Hook(AdapterWithClusterList)),
            ClusterValue)).HasSingleItem();
    }

    [Test]
    public async Task ATestHook_IsNotJudged()
    {
        var testHook = new HelmRenderedHook("templates/tests/test.yaml", AdapterSwitchedOff, ["test"]);

        await Assert.That(WorkloadWriteModeBound.Violations(Release(AdapterInEnforce, testHook), "Enforce")).IsEmpty();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(Release(AdapterWithClusterList, testHook), ClusterValue))
            .IsEmpty();
    }

    [Test]
    public async Task SeparatorsAndDotsInsideABlockText_StartNoDocument()
    {
        var settings = ConfigMap + "data:\n  text: |\n    first\n    ---\n    ...\n    last\n";

        await Assert.That(SecretViolations(Release(settings + "---\n" + Secret + "---\n" + PodReadingTheSecret))).IsEmpty();
    }
}
