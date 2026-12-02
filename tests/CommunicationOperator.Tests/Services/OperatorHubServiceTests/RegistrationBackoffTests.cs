using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Communication.Operator.Entities;
using Meshmakers.Octo.Communication.Operator.Models;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services.OperatorHubServiceTests;

/// <summary>
/// AB#10423: a failed deployment site registration is retried within seconds, the back-off grows from there and
/// stays capped (AB#8160), and the connect loop retries quickly too.
/// </summary>
public class RegistrationBackoffTests : OperatorHubServiceTestsBase
{
    [Test]
    public async Task Defaults_AreSeconds_NotMinutes()
    {
        var options = new Meshmakers.Octo.Communication.Operator.Options.OperatorOptions();

        await Assert.That(options.DeploymentSiteRegistrationRetrySeconds).IsEqualTo(2);
        await Assert.That(options.DeploymentSiteRegistrationRetryMaxSeconds).IsEqualTo(960);
        await Assert.That(options.WorkloadCommandConcurrency).IsEqualTo(4);
    }

    [Test]
    [Arguments(1, 2)]
    [Arguments(2, 4)]
    [Arguments(3, 8)]
    [Arguments(4, 16)]
    [Arguments(5, 32)]
    [Arguments(9, 512)]
    [Arguments(10, 960)]
    [Arguments(1000, 960)]
    public async Task Backoff_DoublesFromTheBase_AndIsCapped(int failures, double expectedSeconds)
    {
        var backoff = OperatorHubService.RegistrationBackoff(failures, 2, 960);

        await Assert.That(backoff).IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Test]
    public async Task Backoff_CapBelowBase_CountsAsBase()
    {
        await Assert.That(OperatorHubService.RegistrationBackoff(5, 2, 1)).IsEqualTo(TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Backoff_ZeroFailures_IsTheBase()
    {
        await Assert.That(OperatorHubService.RegistrationBackoff(0, 2, 960)).IsEqualTo(TimeSpan.FromSeconds(2));
    }

    [Test]
    [Arguments(1, 2)]
    [Arguments(2, 4)]
    [Arguments(4, 16)]
    [Arguments(5, 30)]
    [Arguments(50, 30)]
    public async Task ConnectRetry_StartsAtTwoSeconds_CappedAtThirty(int failedConnects, double expectedSeconds)
    {
        await Assert.That(OperatorHubService.ConnectRetryDelay(failedConnects))
            .IsEqualTo(TimeSpan.FromSeconds(expectedSeconds));
    }

    [Test]
    public async Task RejectedRegistration_WithTheDefaultCadence_IsRetriedWithinSeconds()
    {
        // The default options, no test-only speed-up: the first rejected registration must be retried within a
        // few seconds, not after 30 s or minutes.
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var entity = new V1DeploymentSiteEntity
        {
            Spec = new V1DeploymentSiteEntity.V1DeploymentSiteEntitySpec
            {
                TenantId = TenantId,
                DeploymentSiteRtId = "65d5c447b420da3fb12381b1",
            },
        };
        var site = new DeploymentSite(new K8DeploymentSite
        {
            TenantId = TenantId, DeploymentSiteRtId = "65d5c447b420da3fb12381b1", Namespace = "octo",
        }, entity);
        DeploymentSiteService.GetDeploymentSites().Returns(new[] { site });

        var setup = SetupClient();
        var calls = 0;
        setup.Client.RegisterDeploymentSiteAsync(TenantId, "65d5c447b420da3fb12381b1").Returns(_ =>
            Interlocked.Increment(ref calls) == 1
                ? Task.FromException(new HubException("CkCache still warming up"))
                : Task.CompletedTask);

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        var started = DateTime.UtcNow;
        while (!site.IsRegistered && DateTime.UtcNow - started < TimeSpan.FromSeconds(8))
        {
            await Task.Delay(50);
        }

        await Assert.That(site.IsRegistered).IsTrue();
        await Assert.That(DateTime.UtcNow - started).IsLessThan(TimeSpan.FromSeconds(8));

        await hosted.StopAsync(CancellationToken.None);
    }

    private ClientSetup SetupClient()
    {
        var client = Substitute.For<IOperatorHubClient>();
        ClientFactory.Create(Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>())
            .Returns(client);
        client.IsAlive.Returns(true);
        client.StartAsync(Arg.Any<Func<bool, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ci.Arg<Func<bool, Task>>()(false));
        client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(Array.Empty<DeployedDeploymentSiteDto>());
        var connectedAndReconnectEnabled = new TaskCompletionSource();
        client.When(c => c.EnableReconnect(Arg.Any<Func<bool, Task>>()))
            .Do(_ => connectedAndReconnectEnabled.TrySetResult());
        return new ClientSetup(client, connectedAndReconnectEnabled);
    }

    private sealed record ClientSetup(IOperatorHubClient Client, TaskCompletionSource ConnectedAndReconnectEnabled);
}
