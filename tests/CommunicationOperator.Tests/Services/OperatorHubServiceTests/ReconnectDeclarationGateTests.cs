using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Communication.Operator.Entities;
using Meshmakers.Octo.Communication.Operator.Models;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services.OperatorHubServiceTests;

/// <summary>
/// AB#11118 (Kassandra round 2, O-B1, O-m2, O-m3): on a reconnect the connect callback resets every site to
/// unregistered and then declares the workload kinds. No site may register on the new connection before that
/// declaration - neither from the registration retry loop nor from the CR path - because a registration replays the
/// site's queued workloads and the controller refuses agent hosts to an operator that did not declare them.
/// </summary>
public class ReconnectDeclarationGateTests : OperatorHubServiceTestsBase
{
    private const string DeploymentSiteRtId = "65d5c447b420da3fb12381a1";
    private const string CrTenantId = "tenant-cr";
    private const string CrDeploymentSiteRtId = "65d5c447b420da3fb12381b2";

    [Test]
    public async Task Reconnect_RetryTickDuringTheDeclaration_RegistersNothingUntilDeclared()
    {
        var setup = await ConnectWithOneOwnedSiteAsync();

        var reconnect = setup.StartBlockedReconnect();
        await setup.SecondDeclarationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(setup.Site.IsRegistered).IsFalse();

        // About 15 retry ticks (20 ms each) pass while the declaration of the new connection is held.
        await Task.Delay(300);
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(TenantId, DeploymentSiteRtId);

        setup.ReleaseSecondDeclaration.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(10));

        // Registered after the declaration, by the connect callback's replay or the next retry tick.
        await setup.Client.Received().RegisterDeploymentSiteAsync(TenantId, DeploymentSiteRtId);
        await Assert.That(setup.Site.IsRegistered).IsTrue();
        await StopAsync();
    }

    [Test]
    public async Task Reconnect_CrRegistrationDuringTheDeclaration_WaitsForTheNewConnectionsDeclaration()
    {
        // The previous connection's gate is completed; the reconnect replaces it with a pending one, so a CR-path
        // registration that arrives while the new connection declares waits there too.
        var setup = await ConnectWithOneOwnedSiteAsync();

        var reconnect = setup.StartBlockedReconnect();
        await setup.SecondDeclarationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registration = Service.RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);
        await Task.Delay(200);
        await Assert.That(registration.IsCompleted).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);

        setup.ReleaseSecondDeclaration.SetResult();

        await Assert.That(await registration.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await setup.Client.Received(1).RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);
        await reconnect.WaitAsync(TimeSpan.FromSeconds(10));
        await StopAsync();
    }

    [Test]
    public async Task Reconnect_CrRegistrationCanceledByItsReconcile_IsDeferredNotSent()
    {
        var setup = await ConnectWithOneOwnedSiteAsync();

        var reconnect = setup.StartBlockedReconnect();
        await setup.SecondDeclarationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        using var reconcile = new CancellationTokenSource();
        var registration = Service.RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId, reconcile.Token);
        await Task.Delay(100);
        await Assert.That(registration.IsCompleted).IsFalse();

        await reconcile.CancelAsync();

        // Ends at once (DeclarationWaitTimeout is 30 s), deferred, nothing sent.
        await Assert.That(await registration.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);

        setup.ReleaseSecondDeclaration.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(10));
        await StopAsync();
    }

    [Test]
    public async Task HostShutdown_EndsAHeldCrRegistration()
    {
        var setup = await ConnectWithOneOwnedSiteAsync();

        var reconnect = setup.StartBlockedReconnect();
        await setup.SecondDeclarationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registration = Service.RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);
        await Task.Delay(100);
        await Assert.That(registration.IsCompleted).IsFalse();

        await StopAsync();

        await Assert.That(await registration.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);

        setup.ReleaseSecondDeclaration.SetResult();
        await reconnect.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Reconnect_FailedDeclarationOrOperatorRegistration_RetryLoopRegistersNothingUntilTheNextCallbackDeclares(
        bool registerOperatorFails)
    {
        // Kassandra full review 07287bd3 (major): a connect callback whose RegisterOperatorAsync or declaration throws
        // leaves the gate pending. The retry loop must not register the reset site on that undeclared connection;
        // the next callback run reuses the pending gate and registers the site once it declared.
        var failNext = true;
        var setup = await ConnectWithOneOwnedSiteAsync(onSecondConnect: () =>
        {
            if (!failNext)
            {
                return Task.CompletedTask;
            }
            failNext = false;
            return Task.FromException(new InvalidOperationException("connection lost"));
        }, failRegisterOperator: registerOperatorFails);

        var failed = setup.StartBlockedReconnect();
        await Assert.That(async () => await failed.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<InvalidOperationException>();
        await Assert.That(setup.Site.IsRegistered).IsFalse();

        // About 15 retry ticks (20 ms each) on the connection that did not declare.
        await Task.Delay(300);
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(TenantId, DeploymentSiteRtId);
        await Assert.That(setup.Site.IsRegistered).IsFalse();

        // The next callback run of the same connection declares; the site registers after it.
        await setup.StartBlockedReconnect().WaitAsync(TimeSpan.FromSeconds(10));
        await setup.Client.Received().RegisterDeploymentSiteAsync(TenantId, DeploymentSiteRtId);
        await Assert.That(setup.Site.IsRegistered).IsTrue();
        await StopAsync();
    }

    [Test]
    public async Task Reconnect_FailedDeclaration_CrRegistrationIsDeferredNotSent()
    {
        var setup = await ConnectWithOneOwnedSiteAsync(
            onSecondConnect: () => Task.FromException(new InvalidOperationException("connection lost")));
        Service.DeclarationWaitTimeout = TimeSpan.FromMilliseconds(100);

        var failed = setup.StartBlockedReconnect();
        await Assert.That(async () => await failed.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<InvalidOperationException>();

        var registered = await Service.RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId)
            .WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(registered).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(CrTenantId, CrDeploymentSiteRtId);
        await StopAsync();
    }

    private async Task StopAsync() => await ((IHostedService)Service).StopAsync(CancellationToken.None);

    /// <summary>
    /// Edge operator with one owned site, retry loop every 20 ms. The first connect declares at once and registers
    /// the site; the declaration of the second connect blocks until <see cref="Setup.ReleaseSecondDeclaration"/>.
    /// </summary>
    private async Task<Setup> ConnectWithOneOwnedSiteAsync(Func<Task>? onSecondConnect = null,
        bool failRegisterOperator = false)
    {
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        OperatorOptions.DeploymentSiteRegistrationRetrySeconds = 0.02;

        var site = MakeDeploymentSite(TenantId, DeploymentSiteRtId);
        DeploymentSiteService.GetDeploymentSites().Returns(new[] { site });
        // The real service flips every owned site to unregistered; the substitute does the same.
        DeploymentSiteService.When(s => s.ResetRegistrationState()).Do(_ => site.IsRegistered = false);

        var client = Substitute.For<IOperatorHubClient>();
        ClientFactory.Create(Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>()).Returns(client);
        client.IsAlive.Returns(true);
        client.StartAsync(Arg.Any<Func<bool, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ci.Arg<Func<bool, Task>>()(false));
        var operatorRegistrations = 0;
        client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(async _ =>
        {
            if (Interlocked.Increment(ref operatorRegistrations) > 1 && failRegisterOperator && onSecondConnect != null)
            {
                await onSecondConnect();
            }
            return (IEnumerable<DeployedDeploymentSiteDto>)Array.Empty<DeployedDeploymentSiteDto>();
        });

        Func<bool, Task>? onReconnect = null;
        var connected = new TaskCompletionSource();
        client.When(c => c.EnableReconnect(Arg.Any<Func<bool, Task>>()))
            .Do(ci =>
            {
                onReconnect = ci.Arg<Func<bool, Task>>();
                connected.TrySetResult();
            });

        var secondDeclarationStarted = new TaskCompletionSource();
        var releaseSecondDeclaration = new TaskCompletionSource();
        var declarations = 0;
        client.DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>())
            .Returns(async _ =>
            {
                if (Interlocked.Increment(ref declarations) == 1)
                {
                    return;
                }
                if (onSecondConnect != null)
                {
                    if (!failRegisterOperator)
                    {
                        await onSecondConnect();
                    }
                    return;
                }
                secondDeclarationStarted.TrySetResult();
                await releaseSecondDeclaration.Task;
            });

        await ((IHostedService)Service).StartAsync(CancellationToken.None);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.That(site.IsRegistered).IsTrue();
        client.ClearReceivedCalls();

        return new Setup(client, site, () => Task.Run(() => onReconnect!(true)), secondDeclarationStarted,
            releaseSecondDeclaration);
    }

    private static DeploymentSite MakeDeploymentSite(string tenantId, string deploymentSiteRtId)
    {
        var entity = new V1DeploymentSiteEntity
        {
            Spec = new V1DeploymentSiteEntity.V1DeploymentSiteEntitySpec
            {
                TenantId = tenantId,
                DeploymentSiteRtId = deploymentSiteRtId,
            },
        };
        return new DeploymentSite(
            new K8DeploymentSite { TenantId = tenantId, DeploymentSiteRtId = deploymentSiteRtId, Namespace = "octo" },
            entity);
    }

    private sealed record Setup(
        IOperatorHubClient Client,
        DeploymentSite Site,
        Func<Task> StartBlockedReconnect,
        TaskCompletionSource SecondDeclarationStarted,
        TaskCompletionSource ReleaseSecondDeclaration);
}
