using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     Every workload shares its namespace with the platform's Secrets and with the operator Secrets of the other
///     releases, whose names are predictable. A pod may therefore reference only the Secrets its own release renders
///     and its own operator Secret.
/// </summary>
internal class WorkloadSecretReferencesTests
{
    private const string ReleaseName = "t1-own";
    private const string ReleaseNamespace = "octo";
    private const string OwnOperatorSecret = "t1-own-octo-secrets";

    private static HelmRenderedRelease Release(string podSpecYaml, string extraDocuments = "",
        IReadOnlyList<HelmRenderedHook>? hooks = null) =>
        new("1.0.0",
            "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
            podSpecYaml + extraDocuments, hooks ?? []);

    [Test]
    [Arguments("      containers:\n        - name: app\n          env:\n            - name: X\n              valueFrom:\n                secretKeyRef:\n                  name: t1-other-octo-secrets\n                  key: secrets.databaseAdmin\n")]
    [Arguments("      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n")]
    [Arguments("      initContainers:\n        - name: init\n          envFrom:\n            - secretRef:\n                name: octo-mesh-communication-operator-cluster-secrets\n      containers:\n        - name: app\n")]
    [Arguments("      containers:\n        - name: app\n      volumes:\n        - name: v\n          secret:\n            secretName: octo-mesh-signing-key\n")]
    [Arguments("      containers:\n        - name: app\n      volumes:\n        - name: v\n          projected:\n            sources:\n              - secret:\n                  name: octo-mesh-backend\n")]
    public async Task ASecretOutsideTheRelease_IsRefused(string podSpecYaml)
    {
        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task OwnOperatorSecretAndSecretsTheReleaseRenders_AreAllowed()
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: app-secrets\n" +
            "          env:\n            - name: X\n              valueFrom:\n                secretKeyRef:\n" +
            $"                  name: {OwnOperatorSecret}\n                  key: secrets.rabbitmq\n" +
            "      imagePullSecrets:\n        - name: registry\n";
        var ownSecretDocument = "\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: app-secrets\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, ownSecretDocument), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations).IsEmpty();
    }

    [Test]
    public async Task AHookPodNamingAnotherSecret_IsRefused()
    {
        var hook = new HelmRenderedHook("templates/job.yaml",
            "apiVersion: batch/v1\nkind: Job\nmetadata:\n  name: hook\nspec:\n  template:\n    spec:\n" +
            "      containers:\n        - name: hook\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n",
            ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [hook]), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: apps/v1\n    kind: Deployment\n    metadata:\n      name: x\n    spec:\n      template:\n        spec:\n          containers:\n            - name: x\n              envFrom:\n                - secretRef:\n                    name: t1-other-octo-secrets\n")]
    [Arguments("apiVersion: v1\nkind: ReplicationController\nmetadata:\n  name: x\nspec:\n  template:\n    spec:\n      containers:\n        - name: x\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n")]
    [Arguments("apiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: x\nspec:\n  pod:\n    volumes:\n      - name: v\n        secret:\n          secretName: octo-mesh-backend\n")]
    public async Task APodSpecInAnyObjectOrListItem_IsJudged(string manifest)
    {
        var violations = WorkloadSecretReferences.Violations(new HelmRenderedRelease("1.0.0", manifest, []),
            ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("          env:\n            - name: X\n              valueFrom:\n                <<:\n                  secretKeyRef:\n                    name: octo-mesh-backend\n                    key: databaseAdmin\n")]
    [Arguments("          env:\n            - name: X\n              valueFrom:\n                !!str secretKeyRef:\n                  name: octo-mesh-backend\n                  key: databaseAdmin\n")]
    [Arguments("          \"envFrom\":\n            - \"secretRef\":\n                \"name\": octo-mesh-backend\n")]
    public async Task MergeKeysTagsAndQuotedKeys_DoNotHideAReference(string containerYaml)
    {
        var podSpecYaml = "      containers:\n        - name: app\n" + containerYaml;

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task ASecretOnlyAHookRenders_DoesNotCountAsRendered()
    {
        var hook = new HelmRenderedHook("templates/hook.yaml",
            "apiVersion: v1\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\n---\n" +
            "apiVersion: batch/v1\nkind: Job\nmetadata:\n  name: hook\nspec:\n  template:\n    spec:\n" +
            "      containers:\n        - name: hook\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n",
            ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [hook]), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments("  namespace: kube-system\n", "v1")]
    [Arguments("", "example.io/v1")]
    public async Task ASecretOutsideTheReleaseNamespaceOrApi_DoesNotCountAsRendered(string namespaceLine,
        string apiVersion)
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n";
        var foreignSecretDocument =
            $"\n---\napiVersion: {apiVersion}\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\n{namespaceLine}";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, foreignSecretDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AHookSecretWithAForeignName_IsRefused_AndOneWithTheReleaseNameIsNot()
    {
        var foreignHook = new HelmRenderedHook("templates/a.yaml",
            "apiVersion: v1\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\n", ["pre-install"]);
        var ownHook = new HelmRenderedHook("templates/b.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {ReleaseName}\n", ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [foreignHook, ownHook]), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ASecretMappingNestedInAnotherObject_DoesNotCountAsRendered()
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n";
        var decoyDocument =
            "\n---\napiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: decoy\nspec:\n  payload:\n" +
            "    apiVersion: v1\n    kind: Secret\n    metadata:\n      name: octo-mesh-backend\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, decoyDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("v1", "ConfigMap")]
    [Arguments("example.io/v1", "Runner")]
    public async Task ItemsOfAnObjectThatIsNoList_DoNotCountAsRendered(string apiVersion, string kind)
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n";
        var decoyDocument =
            $"\n---\napiVersion: {apiVersion}\nkind: {kind}\nmetadata:\n  name: decoy\nitems:\n" +
            "  - apiVersion: v1\n    kind: Secret\n    metadata:\n      name: octo-mesh-backend\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, decoyDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\nitems: []\n")]
    [Arguments("\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\nitems: ~\n")]
    [Arguments("\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: octo-mesh-backend\nitems:\n  - a: b\n")]
    [Arguments("\n---\napiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Secret\n    metadata:\n" +
               "      name: octo-mesh-backend\n    items: []\n")]
    public async Task ASecretThatCarriesItems_DoesNotCountAsRendered(string secretDocument)
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, secretDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count(text => text.Contains("does not render"))).IsEqualTo(1);
    }

    [Test]
    public async Task ASecretInAListNestedInAList_DoesNotCountAsRendered()
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: octo-mesh-backend\n";
        var nestedListDocument =
            "\n---\napiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: List\n    items:\n" +
            "      - apiVersion: v1\n        kind: Secret\n        metadata:\n          name: octo-mesh-backend\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, nestedListDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task AListItemSecret_CountsAsRendered()
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n                name: app-secrets\n";
        var listDocument =
            "\n---\napiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Secret\n    metadata:\n      name: app-secrets\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, listDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations).IsEmpty();
    }

    [Test]
    public async Task AHookSecretNamedLikeALongerReleaseName_IsRefused()
    {
        var hook = new HelmRenderedHook("templates/a.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {ReleaseName}x-octo-secrets\n", ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [hook]), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments("t1-own-hook")]
    [Arguments("t1-own-0123456789abcdef01234567-octo-secrets")]
    [Arguments("t1-own-octo-secrets")]
    public async Task AHookSecretNamedOnlyWithTheReleaseNameAsPrefix_IsRefused(string hookSecretName)
    {
        var hook = new HelmRenderedHook("templates/a.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {hookSecretName}\n", ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [hook]), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AHookSecretUnderACutReleaseNameThatIsAnotherOperatorSecret_IsRefused(bool hasRandomSecretName)
    {
        const string victimTenantId = "salzburg-energy";
        const string victimWorkloadRtId = "65d5c447b420da3fb12381b1";
        const string attackerWorkloadRtId = "65d5c447b420da3fb12381ff";
        var victimOperatorSecretName =
            WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(victimTenantId, victimWorkloadRtId));
        var attackerTenantId = victimOperatorSecretName + "-x";
        var attackerReleaseName = WorkloadReconciler.ReleaseName(attackerTenantId, attackerWorkloadRtId);
        var operatorSecretName = hasRandomSecretName
            ? OperatorSecretName.NewRandom(attackerReleaseName)
            : WorkloadReconciler.SecretName(attackerReleaseName);
        var hook = new HelmRenderedHook("templates/a.yaml",
            $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {attackerReleaseName}\n", ["pre-install"]);

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", hooks: [hook]), attackerReleaseName,
            operatorSecretName, ReleaseNamespace);

        await Assert.That(attackerReleaseName).IsEqualTo(victimOperatorSecretName);
        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("operator Secret");
    }

    [Test]
    [Arguments("t1-other-octo-secrets")]
    [Arguments("octo-secrets-octo-secrets")]
    public async Task AManifestSecretNamedLikeAnotherOperatorSecret_IsRefused(string renderedSecretName)
    {
        var podSpecYaml =
            "      containers:\n        - name: app\n          envFrom:\n            - secretRef:\n" +
            $"                name: {renderedSecretName}\n";
        var secretDocument = $"\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: {renderedSecretName}\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, secretDocument), ReleaseName,
            OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(violations.Any(violation => violation.Contains("operator Secret"))).IsTrue();
    }

    [Test]
    public async Task AManifestSecretNamedLikeAnotherOperatorSecret_IsRefusedEvenWithoutAReference()
    {
        var secretDocument = "\n---\napiVersion: v1\nkind: Secret\nmetadata:\n  name: t1-other-octo-secrets\n";

        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", secretDocument), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    private static async Task AssertOneViolationInManifestAndHook(string document, string expectedText)
    {
        var podSpecYaml = "      containers:\n        - name: app\n";
        var hook = new HelmRenderedHook("templates/a.yaml", document, ["pre-install"]);

        var manifestViolations = WorkloadSecretReferences.Violations(
            Release(podSpecYaml, "\n---\n" + document), ReleaseName, OwnOperatorSecret, ReleaseNamespace);
        var hookViolations = WorkloadSecretReferences.Violations(
            Release(podSpecYaml, hooks: [hook]), ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(manifestViolations.Count).IsEqualTo(1);
        await Assert.That(manifestViolations[0]).Contains(expectedText);
        await Assert.That(hookViolations.Count).IsEqualTo(1);
        await Assert.That(hookViolations[0]).Contains(expectedText);
    }

    [Test]
    [Arguments("apiVersion: v1\nkind: SecretList\nitems:\n  - metadata:\n      name: t1-other-octo-secrets\n")]
    [Arguments("apiVersion: v1\nkind: Secret\nitems:\n  - metadata:\n      name: t1-other-octo-secrets\n")]
    [Arguments("apiVersion: v1\nkind: ConfigMapList\nitems:\n  - apiVersion: v1\n    metadata:\n      name: a\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - kind: ConfigMap\n    metadata:\n      name: a\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: \"\"\n    metadata:\n      name: a\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - a\n")]
    [Arguments("apiVersion: v1\nkind: ConfigMapList\nitems:\n  - apiVersion: v1\n    kind: ~\n    metadata:\n      name: a\n")]
    [Arguments("apiVersion: v1\nkind: SecretList\nitems:\n  - apiVersion: v1\n    kind: null\n    metadata:\n      name: t1-other-octo-secrets\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: SecretList\n    items:\n      - metadata:\n          name: t1-other-octo-secrets\n")]
    public async Task AListItemWithoutItsOwnApiVersionAndKind_IsRefused(string document) =>
        await AssertOneViolationInManifestAndHook(document, "list item without its own apiVersion and kind");

    [Test]
    public async Task ItemsBelowAPodSpec_AreNoListItems()
    {
        var podSpecYaml = "      containers:\n        - name: app\n      volumes:\n        - name: v\n          configMap:\n" +
                          "            name: app\n            items:\n              - key: a\n                path: a\n";

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml), ReleaseName, OwnOperatorSecret,
            ReleaseNamespace);

        await Assert.That(violations).IsEmpty();
    }

    [Test]
    [Arguments("apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: x\n  namespace: other\nspec:\n  template:\n    spec:\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: v1\nkind: Pod\nmetadata:\n  name: x\n  namespace: [\"other\"]\nspec:\n  containers:\n    - name: x\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: Pod\n    metadata:\n      name: x\n      namespace: other\n    spec:\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: v1\nkind: List\nitems:\n  - apiVersion: v1\n    kind: List\n    items:\n      - apiVersion: v1\n        kind: Pod\n        metadata:\n          name: x\n          namespace: other\n        spec:\n          containers:\n            - name: x\n")]
    [Arguments("apiVersion: example.io/v1\nkind: Runner\nmetadata:\n  name: x\n  namespace: other\nspec:\n  pod:\n    volumes: []\n")]
    public async Task APodOutsideTheReleaseNamespace_IsRefused(string document) =>
        await AssertOneViolationInManifestAndHook(document, "outside the release namespace");

    [Test]
    [Arguments("apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: x\n  namespace: octo\nspec:\n  template:\n    spec:\n      containers:\n        - name: x\n")]
    [Arguments("apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: x\n  namespace: other\n")]
    public async Task APodInTheReleaseNamespaceOrAnObjectWithoutAPod_IsNotRefusedHere(string document)
    {
        var violations = WorkloadSecretReferences.Violations(
            Release("      containers:\n        - name: app\n", "\n---\n" + document), ReleaseName, OwnOperatorSecret,
            ReleaseNamespace);

        await Assert.That(violations).IsEmpty();
    }

    [Test]
    public async Task NoRenderedRelease_IsRefused()
    {
        var violations = WorkloadSecretReferences.Violations(null, ReleaseName, OwnOperatorSecret, ReleaseNamespace);

        await Assert.That(violations.Count).IsEqualTo(1);
    }
}
