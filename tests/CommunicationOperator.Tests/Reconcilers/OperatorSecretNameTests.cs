using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Services;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

internal class OperatorSecretNameTests
{
    private const string Release = "acme-65d5c447b420da3fb12381b1";

    [Test]
    public async Task RandomName_BelongsToItsReleaseOnly()
    {
        var secretName = OperatorSecretName.NewRandom(Release);

        await Assert.That(OperatorSecretName.IsRandomOf(Release, secretName)).IsTrue();
        await Assert.That(OperatorSecretName.IsRandomOf(Release[..^1], secretName)).IsFalse();
        await Assert.That(OperatorSecretName.IsRandomOf(Release + "-cs", secretName)).IsFalse();
        await Assert.That(OperatorSecretName.IsRandomOf(Release, OperatorSecretName.Fixed(Release))).IsFalse();
        await Assert.That(secretName).EndsWith("-octo-secrets");
    }

    [Test]
    [Arguments(0)]
    [Arguments(13)]
    [Arguments(20)]
    [Arguments(37)]
    public async Task Redact_RemovesTheRandomPartAlsoOfACutName(int cutCharacterCount)
    {
        var secretName = OperatorSecretName.NewRandom(Release);
        var randomStart = secretName[(Release.Length + 3)..(Release.Length + 11)];

        var redacted = OperatorSecretName.Redact($"secret \"{secretName[..^cutCharacterCount]}");

        await Assert.That(redacted).DoesNotContain(randomStart);
        await Assert.That(redacted).Contains(Release);
    }

    [Test]
    public async Task Redact_LeavesOtherTextAlone()
    {
        const string text = "release acme-65d5c447b420da3fb12381b1: secret acme-65d5c447b420da3fb12381b1-octo-secrets not found";

        await Assert.That(OperatorSecretName.Redact(text)).IsEqualTo(text);
    }

    [Test]
    public async Task SecretNamesInUse_AreThoseOfDeploymentsAndOfPodsThatAreNotBeingDeleted()
    {
        var deployment = new V1Deployment
        {
            Spec = new V1DeploymentSpec { Template = new V1PodTemplateSpec { Spec = PodSpecWithSecret("of-deployment") } },
        };
        var livePod = new V1Pod { Metadata = new V1ObjectMeta(), Spec = PodSpecWithSecret("of-live-pod") };
        var terminatingPod = new V1Pod
        {
            Metadata = new V1ObjectMeta { DeletionTimestamp = DateTime.UtcNow },
            Spec = PodSpecWithSecret("of-terminating-pod"),
        };

        var namesInUse = DeploymentSiteKubernetesGateway.SecretNamesIn([deployment], [livePod, terminatingPod],
            ["of-deployment", "of-live-pod", "of-terminating-pod", "unnamed"]);

        await Assert.That(namesInUse).IsEquivalentTo(new[] { "of-deployment", "of-live-pod" });
    }

    private static V1PodSpec PodSpecWithSecret(string secretName) => new()
    {
        Containers =
        [
            new V1Container
            {
                Name = "adapter",
                Env =
                [
                    new V1EnvVar
                    {
                        Name = "PASSWORD",
                        ValueFrom = new V1EnvVarSource
                        {
                            SecretKeyRef = new V1SecretKeySelector { Name = secretName, Key = "password" },
                        },
                    },
                ],
            },
        ],
    };
}
