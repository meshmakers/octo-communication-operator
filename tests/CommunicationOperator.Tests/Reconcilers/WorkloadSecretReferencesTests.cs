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
        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml), OwnOperatorSecret);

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

        var violations = WorkloadSecretReferences.Violations(Release(podSpecYaml, ownSecretDocument), OwnOperatorSecret);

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
            Release("      containers:\n        - name: app\n", hooks: [hook]), OwnOperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task NoRenderedRelease_IsRefused()
    {
        var violations = WorkloadSecretReferences.Violations(null, OwnOperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
    }
}
