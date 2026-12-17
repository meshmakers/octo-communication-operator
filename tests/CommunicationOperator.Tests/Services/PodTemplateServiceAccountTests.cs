using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

internal class PodTemplateServiceAccountTests
{
    private readonly IKubernetes _kubernetesClient = Substitute.For<IKubernetes>();
    private readonly DeploymentSiteKubernetesGateway _gateway;

    public PodTemplateServiceAccountTests()
    {
        _gateway = new DeploymentSiteKubernetesGateway(_kubernetesClient);
    }

    private static V1PodTemplateSpec Template(string? accountName, string? deprecatedAccountName = null) =>
        new() { Spec = new V1PodSpec { ServiceAccountName = accountName, ServiceAccount = deprecatedAccountName } };

    private void LiveDeployment(V1PodTemplateSpec template) =>
        _kubernetesClient.AppsV1.ReadNamespacedDeploymentWithHttpMessagesAsync("app", "octo")
            .ReturnsForAnyArgs(new HttpOperationResponse<V1Deployment>
            {
                Body = new V1Deployment { Spec = new V1DeploymentSpec { Template = template } },
            });

    [Test]
    [Arguments("named", null, "named")]
    [Arguments("named", "named", "named")]
    [Arguments(null, "copied", "copied")]
    [Arguments("", "copied", "copied")]
    [Arguments(null, null, null)]
    public async Task ADeployment_AnswersEitherField(string? accountName, string? deprecatedAccountName,
        string? expectedAccount)
    {
        LiveDeployment(Template(accountName, deprecatedAccountName));

        await Assert.That(await _gateway.GetPodTemplateServiceAccountAsync("octo", "Deployment", "app"))
            .IsEqualTo(expectedAccount);
    }

    [Test]
    public async Task AStatefulSetAndAReplicaSet_AreReadToo()
    {
        _kubernetesClient.AppsV1.ReadNamespacedStatefulSetWithHttpMessagesAsync("app", "octo")
            .ReturnsForAnyArgs(new HttpOperationResponse<V1StatefulSet>
            {
                Body = new V1StatefulSet { Spec = new V1StatefulSetSpec { Template = Template("stateful") } },
            });
        _kubernetesClient.AppsV1.ReadNamespacedReplicaSetWithHttpMessagesAsync("app", "octo")
            .ReturnsForAnyArgs(new HttpOperationResponse<V1ReplicaSet>
            {
                Body = new V1ReplicaSet { Spec = new V1ReplicaSetSpec { Template = Template("replica") } },
            });

        await Assert.That(await _gateway.GetPodTemplateServiceAccountAsync("octo", "StatefulSet", "app"))
            .IsEqualTo("stateful");
        await Assert.That(await _gateway.GetPodTemplateServiceAccountAsync("octo", "ReplicaSet", "app"))
            .IsEqualTo("replica");
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, false)]
    [Arguments(HttpStatusCode.Forbidden, true)]
    public async Task OnlyAMissingObject_CountsAsNoAccount(HttpStatusCode statusCode, bool fails)
    {
        _kubernetesClient.AppsV1.ReadNamespacedDeploymentWithHttpMessagesAsync("app", "octo")
            .ThrowsAsyncForAnyArgs(new HttpOperationException
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(statusCode), string.Empty),
            });

        string? account = null;
        var failed = false;
        try
        {
            account = await _gateway.GetPodTemplateServiceAccountAsync("octo", "Deployment", "app");
        }
        catch (HttpOperationException)
        {
            failed = true;
        }

        await Assert.That(failed).IsEqualTo(fails);
        await Assert.That(account).IsNull();
    }
}
