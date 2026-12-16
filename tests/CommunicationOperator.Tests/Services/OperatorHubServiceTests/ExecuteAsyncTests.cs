using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Communication.Operator.Entities;
using Meshmakers.Octo.Communication.Operator.Models;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services.OperatorHubServiceTests;

public class ExecuteAsyncTests : OperatorHubServiceTestsBase
{
    [Test]
    public async Task ExecuteAsync_AutoManageDeploymentSitesDisabledButControllerUriSet_StillCreatesClient()
    {
        // Regression: previously the service short-circuited when AutoManageDeploymentSites=false,
        // which meant the edge operator never opened a SignalR connection and deployment sites
        // claimed by edge-cluster CRs stayed Unregistered forever. AutoManageDeploymentSites only
        // gates auto-CR-creation; the hub connection itself is required in both modes.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = SetupClient();

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        ClientFactory.Received(1).Create(
            Arg.Is<OperatorHubClientOptions>(o => o.EndpointUri == "https://controller"),
            Service);

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_ControllerUriMissing_DoesNotCreateClient()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "";

        await StartAndStopAsync();

        ClientFactory.DidNotReceive().Create(
            Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>());
    }

    [Test]
    public async Task ExecuteAsync_AutoManaged_CreatesClientWithControllerUriAndService()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = SetupClient();

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        ClientFactory.Received(1).Create(
            Arg.Is<OperatorHubClientOptions>(o => o.EndpointUri == "https://controller"),
            Service);
        setup.Client.Received(1).EnableReconnect(Arg.Any<Func<bool, Task>>());
        await setup.Client.Received(1).StartAsync(Arg.Any<Func<bool, Task>>(), Arg.Any<CancellationToken>());

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_OnConnect_RegistersOperatorAndCreatesEachDeployedDeploymentSite()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(new[]
        {
            new DeployedDeploymentSiteDto { TenantId = "tenant-a", DeploymentSiteRtId = "65d5c447b420da3fb12381a1" },
            new DeployedDeploymentSiteDto { TenantId = "tenant-b", DeploymentSiteRtId = "65d5c447b420da3fb12381a2" }
        });

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        await setup.Client.Received(1).RegisterOperatorAsync(Arg.Any<bool?>());
        await DeploymentSiteManager.Received(1).CreateDeploymentSiteAsync("tenant-a", "65d5c447b420da3fb12381a1");
        await DeploymentSiteManager.Received(1).CreateDeploymentSiteAsync("tenant-b", "65d5c447b420da3fb12381a2");

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_OnConnect_DeclaresAutoManageDeploymentSitesToController()
    {
        // The controller now uses this declaration to validate that the operator
        // does not claim deployment sites whose Environment doesn't match its mode. We must
        // forward _options.AutoManageDeploymentSites verbatim on every (re)connect.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>())
            .Returns(Array.Empty<DeployedDeploymentSiteDto>());

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        await setup.Client.Received(1).RegisterOperatorAsync(false);

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_OnConnect_DeclaresSupportedWorkloadTypesIncludingAgentHost_BeforeAnySiteRegisters()
    {
        // The controller sends an agent host only to an operator that declared it; without the declaration it
        // would refuse every agent host deploy to this site. A site registration replays the queued workloads, so
        // the declaration must come first.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        const string tenantId = "tenant-a";
        const string deploymentSiteRtId = "65d5c447b420da3fb12381a1";
        var owned = new DeploymentSite(
            new K8DeploymentSite { TenantId = tenantId, DeploymentSiteRtId = deploymentSiteRtId, Namespace = "octo" },
            new V1DeploymentSiteEntity
            {
                Spec = new V1DeploymentSiteEntity.V1DeploymentSiteEntitySpec
                {
                    TenantId = tenantId,
                    DeploymentSiteRtId = deploymentSiteRtId,
                },
            });
        DeploymentSiteService.GetDeploymentSites().Returns(new[] { owned });

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>())
            .Returns(Array.Empty<DeployedDeploymentSiteDto>());

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        Received.InOrder(() =>
        {
            setup.Client.DeclareSupportedWorkloadTypesAsync(Arg.Is<IReadOnlyList<WorkloadTypeDto>>(
                types => types.Contains(WorkloadTypeDto.AgentHost) && types.Contains(WorkloadTypeDto.Adapter) &&
                         types.Contains(WorkloadTypeDto.Application) && types.Contains(WorkloadTypeDto.AdapterPool)));
            setup.Client.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
        });
        await setup.Client.Received(1).DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>());

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_ControllerRejectsTheDeclaration_RegistrationGoesOn()
    {
        // A controller that pre-dates the method answers with a HubException; the operator must still register.
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(new[]
        {
            new DeployedDeploymentSiteDto { TenantId = "tenant-a", DeploymentSiteRtId = "65d5c447b420da3fb12381a1" },
        });
        setup.Client.DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>())
            .ThrowsAsync(new HubException("Method does not exist."));

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        await DeploymentSiteManager.Received(1).CreateDeploymentSiteAsync("tenant-a", "65d5c447b420da3fb12381a1");

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_OnConnect_CentralMode_DeclaresTrueToController()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>())
            .Returns(Array.Empty<DeployedDeploymentSiteDto>());

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        await setup.Client.Received(1).RegisterOperatorAsync(true);

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_OnConnect_EdgeMode_DoesNotCreateCrsForDeployedCloudDeploymentSites()
    {
        // Regression: a reboot of an edge device used to materialize a
        // DeploymentSite CR (and broker secret) for every Cloud deployment site the
        // controller's RegisterOperatorAsync returned, even though
        // AutoManageDeploymentSites=false. Once the KubeOps reconciler picked up that
        // CR the edge operator also registered itself as the deployment site owner,
        // and workload-deploy events started routing to the edge cluster
        // alongside the central one. The reconnect path must apply the same
        // gate that DeploymentSiteDeployedAsync already does.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";

        var setup = SetupClient();
        setup.Client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(new[]
        {
            new DeployedDeploymentSiteDto { TenantId = "tenant-a", DeploymentSiteRtId = "65d5c447b420da3fb12381a1" },
            new DeployedDeploymentSiteDto { TenantId = "tenant-b", DeploymentSiteRtId = "65d5c447b420da3fb12381a2" }
        });

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;

        await setup.Client.Received(1).RegisterOperatorAsync(Arg.Any<bool?>());
        await DeploymentSiteManager.DidNotReceiveWithAnyArgs().CreateDeploymentSiteAsync(default!, default!);

        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ExecuteAsync_StopsClientOnShutdown()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = SetupClient();

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;
        await hosted.StopAsync(CancellationToken.None);

        await setup.Client.Received(1).StopAsync();
    }

    [Test]
    public async Task RegisterDeploymentSite_FromTheCrPath_WaitsForTheDeclarationOfTheConnection()
    {
        // O2 (AB#11118): a DeploymentSite CR reconcile registers its site through the invoker. The controller replays
        // the site's queued workloads on that registration, so it must not reach the controller before this
        // connection declared its workload kinds.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        const string tenantId = "tenant-a";
        const string deploymentSiteRtId = "65d5c447b420da3fb12381a1";
        var setup = SetupClient();
        setup.Client.IsAlive.Returns(true);
        var declareStarted = new TaskCompletionSource();
        var releaseDeclaration = new TaskCompletionSource();
        setup.Client.DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>())
            .Returns(async _ =>
            {
                declareStarted.TrySetResult();
                await releaseDeclaration.Task;
            });

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await declareStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registration = Service.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
        await Task.Delay(200);
        await Assert.That(registration.IsCompleted).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);

        releaseDeclaration.SetResult();

        await Assert.That(await registration.WaitAsync(TimeSpan.FromSeconds(10))).IsTrue();
        await setup.Client.Received(1).RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);
        await setup.ConnectedAndReconnectEnabled.Task;
        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task RegisterDeploymentSite_FromTheCrPath_DeclarationNotDoneInTime_IsDeferredNotSent()
    {
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        const string tenantId = "tenant-a";
        const string deploymentSiteRtId = "65d5c447b420da3fb12381a1";
        var setup = SetupClient();
        setup.Client.IsAlive.Returns(true);
        var declareStarted = new TaskCompletionSource();
        var releaseDeclaration = new TaskCompletionSource();
        setup.Client.DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>())
            .Returns(async _ =>
            {
                declareStarted.TrySetResult();
                await releaseDeclaration.Task;
            });
        Service.DeclarationWaitTimeout = TimeSpan.FromMilliseconds(100);

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await declareStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registered = await Service.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId)
            .WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(registered).IsFalse();
        await setup.Client.DidNotReceive().RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId);

        releaseDeclaration.SetResult();
        await setup.ConnectedAndReconnectEnabled.Task;
        await hosted.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task RegisterDeploymentSite_FromTheCrPath_AFailedDeclarationReleasesTheHold()
    {
        // A declaration that fails with something other than a HubException breaks the connect callback; the held
        // CR-path registration must not wait for a declaration that will not come.
        OperatorOptions.AutoManageDeploymentSites = false;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        const string tenantId = "tenant-a";
        const string deploymentSiteRtId = "65d5c447b420da3fb12381a1";
        var setup = SetupClient();
        setup.Client.IsAlive.Returns(true);
        var declareAttempted = new TaskCompletionSource();
        setup.Client.DeclareSupportedWorkloadTypesAsync(Arg.Any<IReadOnlyList<WorkloadTypeDto>>())
            .Returns(_ =>
            {
                declareAttempted.TrySetResult();
                return Task.FromException(new InvalidOperationException("connection lost"));
            });

        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await declareAttempted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var registered = await Service.RegisterDeploymentSiteAsync(tenantId, deploymentSiteRtId)
            .WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(registered).IsTrue();
        await hosted.StopAsync(CancellationToken.None);
    }

    private ClientSetup SetupClient()
    {
        var client = Substitute.For<IOperatorHubClient>();
        ClientFactory.Create(Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>())
            .Returns(client);

        client.StartAsync(Arg.Any<Func<bool, Task>>(), Arg.Any<CancellationToken>())
            .Returns(async ci => await ci.Arg<Func<bool, Task>>()(false));

        // RegisterOperatorAsync default is empty so the foreach doesn't NRE.
        // Arg.Any<bool?>() matches both the explicit-mode (true/false) and the
        // legacy (null) overload — production code passes _options.AutoManageDeploymentSites.
        client.RegisterOperatorAsync(Arg.Any<bool?>()).Returns(Array.Empty<DeployedDeploymentSiteDto>());

        var connectedAndReconnectEnabled = new TaskCompletionSource();
        client.When(c => c.EnableReconnect(Arg.Any<Func<bool, Task>>()))
            .Do(_ => connectedAndReconnectEnabled.TrySetResult());

        ClientFactory.ClearReceivedCalls();
        client.ClearReceivedCalls();

        return new ClientSetup(client, connectedAndReconnectEnabled);
    }

    private async Task StartAndStopAsync()
    {
        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
    }

    private sealed record ClientSetup(IOperatorHubClient Client, TaskCompletionSource ConnectedAndReconnectEnabled);
}
