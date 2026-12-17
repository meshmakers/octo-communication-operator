using k8s;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Services;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

internal class OwnServiceAccountTests
{
    [Test]
    [Arguments("system:serviceaccount:octo:communication-operator", "communication-operator")]
    [Arguments("system:serviceaccount:octo:default", "default")]
    [Arguments("kubernetes-admin", null)]
    [Arguments("system:serviceaccount:octo", null)]
    [Arguments("", null)]
    [Arguments(null, null)]
    public async Task TheReviewOfTheOwnLogin_NamesTheAccount(string? userName, string? expectedAccount)
    {
        var kubernetesClient = Substitute.For<IKubernetes>();
        kubernetesClient.AuthenticationV1.CreateSelfSubjectReviewWithHttpMessagesAsync(new V1SelfSubjectReview())
            .ReturnsForAnyArgs(new HttpOperationResponse<V1SelfSubjectReview>
            {
                Body = new V1SelfSubjectReview
                {
                    Status = new V1SelfSubjectReviewStatus { UserInfo = new V1UserInfo { Username = userName } },
                },
            });

        var accountName = await new DeploymentSiteKubernetesGateway(kubernetesClient).GetOwnServiceAccountAsync();

        await Assert.That(accountName).IsEqualTo(expectedAccount);
    }
}
