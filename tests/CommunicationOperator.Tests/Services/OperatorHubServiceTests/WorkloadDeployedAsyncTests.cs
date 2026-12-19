using Microsoft.Extensions.Logging;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Contracts.Hubs;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services.OperatorHubServiceTests;

public class WorkloadDeployedAsyncTests : OperatorHubServiceTestsBase
{
    private static WorkloadDeployedDto Dto() => new()
    {
        TenantId = TenantId,
        WorkloadName = "meshtest-adapter",
        WorkloadRtId = "66004fda527ac79a03ecedd7",
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://example/charts",
        ChartName = "octo-mesh-adapter",
        ChartVersion = "0.1.31660",
    };

    [Test]
    public async Task NoActiveClient_DoesNotThrow()
    {
        // Service was never started → _client is null. The callback must
        // still tolerate this and not crash the test process.
        await Service.WorkloadDeployedAsync(Dto());
        await Service.WhenWorkloadCommandsIdleAsync();

        await WorkloadReconciler.Received(1).DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ReconcilerSucceeds_ReportsSuccessBack()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();

        await Service.WorkloadDeployedAsync(Dto());

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s =>
                s.TenantId == TenantId
                && s.WorkloadRtId == "66004fda527ac79a03ecedd7"
                && s.Success
                && s.StatusMessage == null));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ReconcilerThrows_ReportsFailureWithMessage()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();

        WorkloadReconciler.DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("helm: secrets.databaseUser does not exist"));

        await Service.WorkloadDeployedAsync(Dto());

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s =>
                !s.Success
                && s.StatusMessage != null
                && s.StatusMessage.Contains("secrets.databaseUser")));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ReportsToTheController_NeverCarryTheRandomPartOfASecretName()
    {
        const string randomPart = "cs0123456789abcdef0123456789abcdef";
        const string text = $"secret \"acme-66004fda527ac79a03ecedd7-{randomPart}-octo-secrets\" not found";
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();
        setup.Client.IsAlive.Returns(true);
        WorkloadReconciler.DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException(text));
        WorkloadReconciler.ScaleAsync(Arg.Any<ScaleWorkloadDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException(text));

        await Service.WorkloadDeployedAsync(Dto());
        await Service.ScaleWorkloadAsync(new ScaleWorkloadDto
        {
            TenantId = TenantId,
            WorkloadName = "meshtest-adapter",
            WorkloadRtId = "66004fda527ac79a03ecedd7",
        });
        await Service.WhenWorkloadCommandsIdleAsync();
        await Service.ReportWorkloadDeploymentProgressAsync(new WorkloadDeploymentProgressDto
        {
            TenantId = TenantId,
            WorkloadName = "meshtest-adapter",
            WorkloadRtId = "66004fda527ac79a03ecedd7",
            Message = text,
        });

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(Arg.Is<WorkloadDeploymentStatusDto>(report =>
            report.StatusMessage!.Contains("not found") && !report.StatusMessage.Contains(randomPart)));
        await setup.Client.Received(1).ReportWorkloadScaleStatusAsync(Arg.Is<WorkloadScaleStatusDto>(report =>
            report.StatusMessage!.Contains("not found") && !report.StatusMessage.Contains(randomPart)));
        await setup.Client.Received(1).ReportWorkloadDeploymentProgressAsync(
            Arg.Is<WorkloadDeploymentProgressDto>(report =>
                report.Message.Contains("not found") && !report.Message.Contains(randomPart)));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task FailedScale_LogsWithoutTheRandomPartOfASecretName()
    {
        const string randomPart = "cs0123456789abcdef0123456789abcdef";
        WorkloadReconciler.ScaleAsync(Arg.Any<ScaleWorkloadDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException($"deployments.apps \"acme-{randomPart}-octo-secrets\" not found"));

        await Service.ScaleWorkloadAsync(new ScaleWorkloadDto
        {
            TenantId = TenantId,
            WorkloadName = "meshtest-adapter",
            WorkloadRtId = "66004fda527ac79a03ecedd7",
        });
        await Service.WhenWorkloadCommandsIdleAsync();

        var loggedText = string.Join("\n", ServiceLogger.TextsWithExceptions.Select(entry => entry.Text));
        await Assert.That(loggedText).Contains("acme-***-octo-secrets");
        var scaleFailure = ServiceLogger.PropertyEntries.Single(entry => entry.Level == LogLevel.Error).Properties;
        await Assert.That(scaleFailure["ExceptionType"]).IsEqualTo(typeof(InvalidOperationException).FullName);
        await Assert.That(loggedText).Contains("\n   at ");
        await Assert.That(loggedText).DoesNotContain(randomPart);
    }

    // ---- AB#10273: the report carries the chart version helm actually installed ----------------------------------------

    [Test]
    public async Task ReconcilerSucceeds_ReportsTheInstalledChartVersion()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();
        WorkloadReconciler.GetInstalledChartVersionAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .Returns("0.1.261201005");

        await Service.WorkloadDeployedAsync(Dto() with { ChartVersion = "" });

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s => s.Success && s.InstalledChartVersion == "0.1.261201005"));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task ReconcilerThrows_ReportsNoInstalledChartVersion_AndDoesNotReadIt()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();
        WorkloadReconciler.DeployAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("chart octo-mesh-demo-app matching 3.5.89 not found"));

        await Service.WorkloadDeployedAsync(Dto());

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s => !s.Success && s.InstalledChartVersion == null));
        await WorkloadReconciler.DidNotReceive()
            .GetInstalledChartVersionAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>());

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InstalledChartVersionLookupThrows_StillReportsSuccess_WithoutVersion(bool canceled)
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();
        WorkloadReconciler.GetInstalledChartVersionAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(canceled
                ? new OperationCanceledException("helm list timed out")
                : new InvalidOperationException("helm list failed"));

        await Service.WorkloadDeployedAsync(Dto());

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s => s.Success && s.StatusMessage == null && s.InstalledChartVersion == null));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task InstalledChartVersionUnreadable_StillReportsSuccess()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();
        WorkloadReconciler.GetInstalledChartVersionAsync(Arg.Any<WorkloadDeployedDto>(), Arg.Any<CancellationToken>())
            .Returns((string?)null);

        await Service.WorkloadDeployedAsync(Dto());

        await Service.WhenWorkloadCommandsIdleAsync();

        await setup.Client.Received(1).ReportWorkloadDeploymentStatusAsync(
            Arg.Is<WorkloadDeploymentStatusDto>(s => s.Success && s.InstalledChartVersion == null));

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task StatusReportThrows_DoesNotPropagate()
    {
        OperatorOptions.AutoManageDeploymentSites = true;
        OperatorOptions.CommunicationControllerUri = "https://controller";
        var setup = await StartConnectedAsync();

        setup.Client.ReportWorkloadDeploymentStatusAsync(Arg.Any<WorkloadDeploymentStatusDto>())
            .ThrowsAsync(new InvalidOperationException("hub gone"));

        // Both the reconciler and the status report could throw. The
        // callback must swallow both so the SignalR hub stays alive.
        await Service.WorkloadDeployedAsync(Dto());
        await Service.WhenWorkloadCommandsIdleAsync();

        await ((IHostedService)Service).StopAsync(CancellationToken.None);
    }

    private async Task<ClientSetup> StartConnectedAsync()
    {
        var setup = SetupClient();
        var hosted = (IHostedService)Service;
        await hosted.StartAsync(CancellationToken.None);
        await setup.ConnectedAndReconnectEnabled.Task;
        return setup;
    }

    private ClientSetup SetupClient()
    {
        var client = Substitute.For<IOperatorHubClient>();
        ClientFactory.Create(Arg.Any<OperatorHubClientOptions>(), Arg.Any<IOperatorHubCallbacks>())
            .Returns(client);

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
