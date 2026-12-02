using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Services;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
/// AB#10423: which operator pods can still hold a helm lock. A lock is only taken over when no pod but this one is
/// alive - another replica, another operator release of the same chart (e.g. an edge operator in the same
/// namespace) or a terminating pod all keep it.
/// </summary>
public class OperatorPodLivenessTests
{
    private static V1Pod Pod(string name, string uid, string instance, string phase, bool terminating = false) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = name,
            Uid = uid,
            NamespaceProperty = "octo",
            Labels = new Dictionary<string, string>
            {
                ["app.kubernetes.io/name"] = "octo-mesh-communication-operator",
                ["app.kubernetes.io/instance"] = instance,
            },
            DeletionTimestamp = terminating ? DateTime.UtcNow : null,
        },
        Status = new V1PodStatus { Phase = phase },
    };

    private static readonly V1Pod Self = Pod("operator-6b99bd8c79-wgvgd", "uid-self", "central", "Running");

    [Test]
    public async Task OnlyThisPod_NoOtherIsAlive()
    {
        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self])).IsFalse();
    }

    [Test]
    public async Task SecondReplicaOfTheSameRelease_IsAlive()
    {
        var replica = Pod("operator-6b99bd8c79-x7k2p", "uid-replica", "central", "Running");

        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self, replica])).IsTrue();
    }

    [Test]
    public async Task EdgeOperatorOfTheSameChartInTheNamespace_IsAlive()
    {
        var edge = Pod("edge-operator-5c8f4cb885-w5wtn", "uid-edge", "edge", "Running");

        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self, edge])).IsTrue();
    }

    [Test]
    public async Task TerminatingOutgoingPod_IsStillAlive()
    {
        var outgoing = Pod("operator-7cbfb6b4dd-gjnmz", "uid-old", "central", "Running", terminating: true);

        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self, outgoing])).IsTrue();
    }

    [Test]
    public async Task PendingPod_IsAlive()
    {
        var starting = Pod("operator-6b99bd8c79-new", "uid-new", "central", "Pending");

        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self, starting])).IsTrue();
    }

    [Test]
    [Arguments("Succeeded")]
    [Arguments("Failed")]
    public async Task FinishedPod_IsNotAlive(string phase)
    {
        var finished = Pod("operator-7d4dc77f4-tdwch", "uid-done", "central", phase);

        await Assert.That(DeploymentSiteKubernetesGateway.AnyOtherLiveOperatorPod(Self, [Self, finished])).IsFalse();
    }
}
