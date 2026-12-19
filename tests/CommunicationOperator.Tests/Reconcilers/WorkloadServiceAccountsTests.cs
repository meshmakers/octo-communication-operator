using System.Diagnostics;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     A workload shares its namespace with the accounts of the operator and of other releases. Its pods and its token
///     Secrets may therefore name only accounts its own release renders; a pod may also run as <c>default</c>.
/// </summary>
internal class WorkloadServiceAccountsTests
{
    private const string ReleaseNamespace = "octo";
    private const string OperatorAccount = "communication-operator";
    private const string TokenSecretType = "kubernetes.io/service-account-token";

    private static string Account(string name, string header = "apiVersion: v1\nkind: ServiceAccount\n",
        string metadataLines = "", string footer = "") =>
        $"{header}metadata:\n  name: {name}\n{metadataLines}{footer}";

    private static string Deployment(string podSpecLines) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
        $"      containers:\n        - name: app\n{podSpecLines}";

    private static string TokenSecret(string metadataLines) =>
        $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: token\n{metadataLines}type: {TokenSecretType}\n";

    private static string TokenSecretOf(string accountName) =>
        TokenSecret($"  annotations:\n    kubernetes.io/service-account.name: {accountName}\n");

    private static string Join(params string[] documents) => string.Join("\n---\n", documents);

    private static IReadOnlyList<string> Judge(string manifest, params HelmRenderedHook[] hooks) =>
        WorkloadServiceAccounts.Violations(new HelmRenderedRelease("1.0.0", manifest, hooks), ReleaseNamespace);

    private static HelmRenderedHook Hook(string manifest, string hookEvent = "pre-install") =>
        new("templates/hook.yaml", manifest, [hookEvent]);

    [Test]
    [Arguments("")]
    [Arguments("      serviceAccountName: default\n")]
    [Arguments("      serviceAccount: default\n")]
    [Arguments("      serviceAccountName: \"\"\n")]
    [Arguments("      serviceAccountName:\n")]
    [Arguments("      serviceAccountName: null\n")]
    public async Task APodWithoutAnAccountOfItsOwn_IsAccepted(string podSpecLines) =>
        await Assert.That(Judge(Deployment(podSpecLines))).IsEmpty();

    [Test]
    [Arguments("      serviceAccountName: communication-operator\n")]
    [Arguments("      serviceAccount: communication-operator\n")]
    [Arguments("      \"serviceAccountName\": communication-operator\n")]
    [Arguments("      serviceAccountName: default\n      serviceAccount: communication-operator\n")]
    [Arguments("      serviceAccountName: communication-operator\n      serviceAccount: default\n")]
    public async Task APodNamingAForeignAccount_IsRefused(string podSpecLines)
    {
        var violations = Judge(Deployment(podSpecLines));

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("Deployment/app");
        await Assert.That(violations[0]).Contains($"'{OperatorAccount}'");
    }

    [Test]
    [Arguments("      serviceAccountName: \"null\"\n")]
    [Arguments("      serviceAccountName: Default\n")]
    [Arguments("      serviceAccountName: [communication-operator]\n")]
    public async Task AnAccountNameThatOnlyLooksLikeNone_IsRefused(string podSpecLines) =>
        await Assert.That(Judge(Deployment(podSpecLines)).Count).IsEqualTo(1);

    [Test]
    [Arguments("serviceAccountName", "")]
    [Arguments("serviceAccount", "")]
    [Arguments("serviceAccountName", "  namespace: octo\n")]
    public async Task AnAccountTheReleaseRenders_IsAccepted(string podSpecKey, string metadataLines)
    {
        var manifest = Join(Deployment($"      {podSpecKey}: app\n"), Account("app", metadataLines: metadataLines));

        await Assert.That(Judge(manifest)).IsEmpty();
    }

    [Test]
    public async Task AnAccountRenderedAsAListItem_IsAccepted()
    {
        const string accountList =
            "apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: ServiceAccount\n    metadata:\n      name: app\n";

        await Assert.That(Judge(Join(Deployment("      serviceAccountName: app\n"), accountList))).IsEmpty();
    }

    [Test]
    [Arguments("apiVersion: v1\nkind: ServiceAccount\n", "  namespace: other\n", "")]
    [Arguments("apiVersion: example.io/v1\nkind: ServiceAccount\n", "", "")]
    [Arguments("apiVersion: v1\nkind: ConfigMap\n", "", "")]
    [Arguments("apiVersion: v1\nkind: ServiceAccount\n", "", "items: []\n")]
    public async Task ADocumentThatCreatesNoAccountInTheReleaseNamespace_DoesNotCount(string header,
        string metadataLines, string footer)
    {
        var manifest = Join(Deployment("      serviceAccountName: app\n"), Account("app", header, metadataLines, footer));

        await Assert.That(Judge(manifest).Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("apiVersion: v1\nkind: Pod\nmetadata:\n  name: carrier\nspec:\n  serviceAccountName: communication-operator\n  containers:\n    - name: x\n")]
    [Arguments("apiVersion: apps/v1\nkind: StatefulSet\nmetadata:\n  name: carrier\nspec:\n  template:\n    spec:\n      serviceAccountName: communication-operator\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: apps/v1\nkind: ReplicaSet\nmetadata:\n  name: carrier\nspec:\n  template:\n    spec:\n      serviceAccountName: communication-operator\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: apps/v1\nkind: DaemonSet\nmetadata:\n  name: carrier\nspec:\n  template:\n    spec:\n      serviceAccountName: communication-operator\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: batch/v1\nkind: Job\nmetadata:\n  name: carrier\nspec:\n  template:\n    spec:\n      serviceAccountName: communication-operator\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: batch/v1\nkind: CronJob\nmetadata:\n  name: carrier\nspec:\n  jobTemplate:\n    spec:\n      template:\n        spec:\n          serviceAccountName: communication-operator\n          containers:\n            - name: x\n")]
    [Arguments("apiVersion: v1\nkind: ReplicationController\nmetadata:\n  name: carrier\nspec:\n  template:\n    spec:\n      serviceAccountName: communication-operator\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: v1\nkind: PodTemplate\nmetadata:\n  name: carrier\ntemplate:\n  spec:\n    serviceAccountName: communication-operator\n    containers:\n      - name: x\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: carrier\n    spec:\n      serviceAccountName: communication-operator\n      initContainers:\n        - name: x\n")]
    [Arguments("apiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: carrier\nspec:\n  pod:\n    serviceAccountName: communication-operator\n    volumes: []\n")]
    [Arguments("apiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: carrier\nspec:\n  serviceAccountName: communication-operator\n")]
    [Arguments("apiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: carrier\nspec:\n  serviceAccount: communication-operator\n")]
    public async Task EveryObjectThatNamesAnAccount_IsJudged(string manifest) =>
        await Assert.That(Judge(manifest).Count).IsEqualTo(1);

    [Test]
    public async Task AHookPod_IsJudgedUnlessItRunsOnlyOnHelmTest()
    {
        var hookPod = Deployment("      serviceAccountName: communication-operator\n");

        await Assert.That(Judge(string.Empty, Hook(hookPod)).Count).IsEqualTo(1);
        await Assert.That(Judge(string.Empty, Hook(hookPod, "test"))).IsEmpty();
    }

    [Test]
    public async Task AHookPodNamingAnAccountOfTheManifest_IsAccepted() =>
        await Assert.That(Judge(Account("app"), Hook(Deployment("      serviceAccountName: app\n")))).IsEmpty();

    [Test]
    public async Task AnAccountRenderedByAHook_IsRefusedBecauseHelmWouldReplaceAnExistingOne()
    {
        var violations = Judge(string.Empty, Hook(Account(OperatorAccount)));

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains($"'{OperatorAccount}'");
    }

    [Test]
    [Arguments("communication-operator")]
    [Arguments("default")]
    [Arguments("\"\"")]
    public async Task ATokenSecretOfAnAccountTheReleaseDoesNotRender_IsRefused(string accountName)
    {
        var tokenSecret = TokenSecretOf(accountName);

        await Assert.That(Judge(tokenSecret).Count).IsEqualTo(1);
        await Assert.That(Judge(string.Empty, Hook(tokenSecret)).Count).IsEqualTo(1);
        await Assert.That(Judge(tokenSecret)[0]).Contains("Secret/token");
    }

    [Test]
    public async Task ATokenSecretWithoutAnAccount_IsRefused() =>
        await Assert.That(Judge(TokenSecret(string.Empty)).Count).IsEqualTo(1);

    [Test]
    public async Task ATokenSecretInAnotherNamespace_IsRefusedAlsoForAnAccountOfTheSameName()
    {
        var foreignTokenSecret =
            TokenSecret("  namespace: other\n  annotations:\n    kubernetes.io/service-account.name: app\n");

        await Assert.That(Judge(Join(Account("app"), foreignTokenSecret)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task ATokenSecretInAListOrATemplateOfAnotherObject_IsJudged()
    {
        const string listed =
            "apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Secret\n    metadata:\n      name: token\n" +
            $"      annotations:\n        kubernetes.io/service-account.name: {OperatorAccount}\n    type: {TokenSecretType}\n";
        const string templated =
            "apiVersion: example.io/v1\nkind: SecretFactory\nmetadata:\n  name: factory\nspec:\n  template:\n" +
            $"    type: {TokenSecretType}\n    metadata:\n      annotations:\n" +
            $"        kubernetes.io/service-account.name: {OperatorAccount}\n";

        await Assert.That(Judge(listed).Count).IsEqualTo(1);
        await Assert.That(Judge(templated).Count).IsEqualTo(1);
    }

    [Test]
    public async Task ATokenSecretOfAnAccountTheReleaseRenders_IsAccepted() =>
        await Assert.That(Judge(Join(Account("app"), TokenSecretOf("app")))).IsEmpty();

    [Test]
    public async Task ASecretOfAnotherTypeWithTheAccountAnnotation_IsAccepted()
    {
        var opaqueSecret = TokenSecretOf(OperatorAccount).Replace(TokenSecretType, "Opaque");

        await Assert.That(Judge(opaqueSecret)).IsEmpty();
    }

    /// <summary>A projected token is always one of the pod's own account, which the rule for pods already limits.</summary>
    [Test]
    public async Task AProjectedTokenVolume_IsJudgedByThePodsAccountAlone()
    {
        const string projectedToken =
            "      volumes:\n        - name: token\n          projected:\n            sources:\n" +
            "              - serviceAccountToken:\n                  path: token\n                  audience: api\n";

        await Assert.That(Judge(Deployment(projectedToken))).IsEmpty();
        await Assert.That(Judge(Deployment(projectedToken + "      serviceAccountName: communication-operator\n")).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task ARenderedReleaseThatCannotBeJudged_IsRefused()
    {
        await Assert.That(WorkloadServiceAccounts.Violations(null, ReleaseNamespace).Count).IsEqualTo(1);
        await Assert.That(Judge("a: [").Count).IsEqualTo(1);
        await Assert.That(Judge(Deployment("      <<: {serviceAccountName: communication-operator}\n")).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task ASchemaThatDescribesAnAccountField_IsNoUseOfAnAccount()
    {
        const string definition =
            "apiVersion: apiextensions.k8s.io/v1\nkind: CustomResourceDefinition\nmetadata:\n  name: runners.example.io\n" +
            "spec:\n  versions:\n    - schema:\n        openAPIV3Schema:\n          properties:\n" +
            "            serviceAccountName:\n              type: string\n            serviceAccount:\n              type: object\n";

        await Assert.That(WorkloadServiceAccounts.Violations(new HelmRenderedRelease("1.0.0", definition, []), "octo"))
            .IsEmpty();
    }

    [Test]
    public async Task ManyViolations_AreNamedWithTheirOwnersInOneWalk()
    {
        const int podCount = 3_000;
        var pods = Enumerable.Range(0, podCount).Select(index =>
            $"  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: pod-{index}\n" +
            $"    spec:\n      serviceAccountName: {OperatorAccount}\n");
        var manifest = "apiVersion: v1\nkind: List\nitems:\n" + string.Concat(pods);

        var duration = Stopwatch.StartNew();
        var violations = Judge(manifest);
        duration.Stop();

        await Assert.That(violations.Count).IsEqualTo(podCount);
        await Assert.That(violations[^1]).Contains($"Pod/pod-{podCount - 1} ");
        await Assert.That(duration.Elapsed).IsLessThan(TimeSpan.FromSeconds(15));
    }

    [Test]
    public async Task TheOwner_IsTheNearestObjectAroundTheAccount()
    {
        const string manifest =
            "apiVersion: example.io/v1\nkind: Bundle\nmetadata:\n  name: outer\nspec:\n" +
            "  serviceAccountName: communication-operator\n  inner:\n    apiVersion: v1\n    kind: Pod\n" +
            "    metadata:\n      name: runner\n    spec:\n      serviceAccountName: communication-operator\n";

        var violations = Judge(manifest);

        await Assert.That(violations.Count).IsEqualTo(2);
        await Assert.That(violations[0]).Contains("Bundle/outer");
        await Assert.That(violations[1]).Contains("Pod/runner");
    }

    private static string DeploymentIn(string namespaceLine, string podSpecLines) =>
        $"apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\n{namespaceLine}spec:\n  template:\n    spec:\n" +
        $"{podSpecLines}      containers:\n        - name: app\n";

    /// <summary>
    ///     AB#11233 (Kassandra round 1 of the recut): the rendered accounts and <c>default</c> are those of the release
    ///     namespace, so a pod of an object in another namespace is refused whatever account it names or leaves out.
    /// </summary>
    [Test]
    [Arguments("")]
    [Arguments("      serviceAccountName: default\n")]
    [Arguments("      serviceAccountName: cattle\n")]
    [Arguments("      serviceAccount: cattle\n")]
    [Arguments("      serviceAccountName: communication-operator\n")]
    public async Task APodOutsideTheReleaseNamespace_IsRefused(string podSpecLines)
    {
        var manifest = Join(Account("cattle"), Account(OperatorAccount),
            DeploymentIn("  namespace: cattle-system\n", podSpecLines));

        var violations = Judge(manifest);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("Deployment/app");
        await Assert.That(violations[0]).Contains("outside the release namespace");
    }

    [Test]
    [Arguments("  namespace: [cattle-system]\n")]
    [Arguments("  namespace: {name: cattle-system}\n")]
    public async Task ANamespaceThatIsNoText_CountsAsAnotherNamespace(string namespaceLine)
    {
        var violations = Judge(DeploymentIn(namespaceLine, "      serviceAccountName: default\n"));

        await Assert.That(violations.Any(violation => violation.Contains("outside the release namespace") ||
                                                       violation.Contains("cannot be read"))).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("  namespace: octo\n")]
    [Arguments("  namespace: \"\"\n")]
    public async Task APodInTheReleaseNamespace_KeepsTheAccountRule(string namespaceLine)
    {
        await Assert.That(Judge(DeploymentIn(namespaceLine, "      serviceAccountName: default\n"))).IsEmpty();
        await Assert.That(Judge(DeploymentIn(namespaceLine, $"      serviceAccountName: {OperatorAccount}\n")).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task AnItemOfAListOutsideTheReleaseNamespace_IsRefused()
    {
        var list = "apiVersion: v1\nkind: List\nitems:\n" +
                   "  - apiVersion: apps/v1\n    kind: Deployment\n    metadata:\n      name: app\n" +
                   "      namespace: kube-system\n    spec:\n      template:\n        spec:\n" +
                   "          containers:\n            - name: app\n";

        var violations = Judge(list);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("outside the release namespace");
    }
}
