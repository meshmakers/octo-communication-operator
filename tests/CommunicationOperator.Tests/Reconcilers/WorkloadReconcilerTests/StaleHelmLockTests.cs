using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     AB#4894: a helm process killed mid-upgrade (operator pod replaced by a rollout while a
///     deploy was in flight) leaves the newest release revision in a <c>pending-*</c> status that
///     blocks every later install/upgrade/rollback. Before each deploy the reconciler clears a
///     provably stale lock — and only a provably stale one.
/// </summary>
internal class StaleHelmLockTests : WorkloadReconcilerTestsBase
{
    private static WorkloadDeployedDto BaseDto() => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId, WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "voest-app",
        ChartVersion = "1.2.3",
        ValuesYaml = string.Empty,
        Values = Array.Empty<ValueOverrideDto>(),
    };

    private string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);

    private string LockSecret(int revision) => $"sh.helm.release.v1.{Release}.v{revision}";

    [Test]
    public async Task StalePendingLock_IsClearedBeforePreFlight()
    {
        // Arrange — pending revision whose release secret is far older than the threshold.
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(11, "pending-upgrade"));
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, LockSecret(11), Arg.Any<CancellationToken>())
            .Returns(DateTime.UtcNow - TimeSpan.FromHours(2));

        // Act
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        // Assert — the lock secret is deleted BEFORE the pre-flight dry-run runs.
        Received.InOrder(() =>
        {
            Gateway.DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(11), Arg.Any<CancellationToken>());
            Helm.UpgradeInstallDryRunAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
                DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task FreshPendingLock_IsLeftAlone()
    {
        // Arrange — pending revision younger than the threshold: could be a live helm run on
        // the outgoing pod of a rolling operator upgrade. Never rob a live run of its lock.
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(4, "pending-install"));
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, LockSecret(4), Arg.Any<CancellationToken>())
            .Returns(DateTime.UtcNow - TimeSpan.FromMinutes(1));

        // Act
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        // Assert
        await Gateway.DidNotReceive()
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(4), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task HealthyRelease_NeverInspectsLockSecret()
    {
        // Arrange — newest revision deployed: nothing to recover.
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(3, "deployed"));

        // Act
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        // Assert
        await Gateway.DidNotReceiveWithAnyArgs()
            .GetSecretCreationTimestampAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    // ---- AB#10423: an orphaned lock from before this pod started is cleared without waiting 10 minutes --------------

    private void ArrangeYoungLockFromBeforeThisPod(int revision)
    {
        Reconciler.ProcessStartedUtc = DateTime.UtcNow - TimeSpan.FromSeconds(30);
        Reconciler.LockOwnerGonePoll = TimeSpan.FromMilliseconds(20);
        Reconciler.LockOwnerGoneWait = TimeSpan.FromMilliseconds(300);
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(revision, "pending-install"));
        // 2 min old: far under the 10-min threshold, but older than this pod (started 30 s ago).
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, LockSecret(revision), Arg.Any<CancellationToken>())
            .Returns(DateTime.UtcNow - TimeSpan.FromMinutes(2));
    }

    [Test]
    public async Task LockFromBeforeThisPod_NoOtherOperatorPodAlive_IsClearedAtOnce()
    {
        // The gerald-demo-1202 shape: the CD replaced the operator mid-install; the old pod is gone.
        ArrangeYoungLockFromBeforeThisPod(1);
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(false);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        Received.InOrder(() =>
        {
            Gateway.DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(1), Arg.Any<CancellationToken>());
            Helm.UpgradeInstallDryRunAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
                DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task LockFromBeforeThisPod_SecondReplicaAlive_IsLeftAlone()
    {
        // Two replicas (or an edge operator of the same chart next to us): the other pod may be running helm on
        // this release right now. Never take its lock.
        ArrangeYoungLockFromBeforeThisPod(2);
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(true);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.DidNotReceive()
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(2), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LockFromBeforeThisPod_OtherPodsUnknown_IsLeftAlone()
    {
        // No permission to list pods, not in a pod, API error: fail closed.
        ArrangeYoungLockFromBeforeThisPod(3);
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns((bool?)null);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.DidNotReceive()
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(3), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LockFromBeforeThisPod_OutgoingPodGoesAwayDuringTheWait_IsCleared()
    {
        // Rolling update: the outgoing pod is still terminating at the first look, gone at the second.
        ArrangeYoungLockFromBeforeThisPod(4);
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(true, false);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.Received(1)
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(4), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LockFromBeforeThisPod_ReleasedByItsOwnerBeforeItWentAway_IsNotDeleted()
    {
        // The other pod finished its helm run (revision 5 deployed) and then went away: nothing to clear.
        ArrangeYoungLockFromBeforeThisPod(5);
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(5, "pending-install"), new HelmReleaseRevision(5, "deployed"));
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(false);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.DidNotReceive()
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(5), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task LockCreatedAfterThisPodStarted_IsNeverClearedEarly()
    {
        // A young lock newer than this pod cannot be an orphan of an earlier pod: only the 10-min rule applies.
        Reconciler.ProcessStartedUtc = DateTime.UtcNow - TimeSpan.FromMinutes(30);
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(6, "pending-upgrade"));
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, LockSecret(6), Arg.Any<CancellationToken>())
            .Returns(DateTime.UtcNow - TimeSpan.FromMinutes(2));
        Gateway.IsAnotherOperatorPodAliveAsync(DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(false);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.DidNotReceive()
            .DeleteSecretAsync(DeploymentSiteNamespace, LockSecret(6), Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().IsAnotherOperatorPodAliveAsync(default!, default);
    }

    [Test]
    public async Task HistoryLookupFails_DeployStillRuns()
    {
        // Arrange — the stale-lock check is best effort and must never block a deploy.
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("helm binary exploded"));

        // Act
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        // Assert — the real install still ran.
        await Helm.Received(1).UpgradeInstallAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
            DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }
}
