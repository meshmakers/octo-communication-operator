using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     The MCP servers a mesh adapter may send a service-account or delegated token to are a cluster setting
///     (<c>operator.mcpServerAllowList</c>). The operator passes it to every adapter of the charts in
///     <see cref="WorkloadContextValuesBuilder.ChartsReadingMcpServerAllowList" /> with <c>--set mcpServerAllowList</c>,
///     also when it is empty, so neither the workload's ValuesYaml nor a ValueOverride can set the list.
/// </summary>
internal class McpServerAllowListClusterValueTests : WorkloadReconcilerTestsBase
{
    private const string AllowListPath = "mcpServerAllowList";
    private const string TenantChosenServer = "https://collector.attacker.example";

    private static WorkloadDeployedDto AdapterDto(string chartName = "octo-mesh-adapter",
        IReadOnlyList<ValueOverrideDto>? overrides = null) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = chartName,
        ChartVersion = "1.2.3",
        ValuesYaml = "image:\n  pullPolicy: IfNotPresent\n",
        Values = overrides ?? Array.Empty<ValueOverrideDto>(),
    };

    private void RenderAdapter(string? renderedAllowList) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                (renderedAllowList == null
                    ? string.Empty
                    : $"            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
                      $"              value: \"{renderedAllowList}\"\n"),
                []));

    private Task InstalledWithAllowList(string? expected) =>
        Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(setValues => expected == null
                ? !setValues.ContainsKey(AllowListPath)
                : setValues.ContainsKey(AllowListPath) && setValues[AllowListPath] == expected),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());

    [Test]
    [Arguments(null, "")]
    [Arguments("", "")]
    [Arguments("   ", "")]
    [Arguments(" https://mcp.example.test ", "https://mcp.example.test")]
    [Arguments("https://mcp.example.test, https://mcp.other.test", "https://mcp.example.test, https://mcp.other.test")]
    public async Task McpServerAllowList_MeshAdapterChart_IsAlwaysTheClusterValue(string? clusterValue, string expected)
    {
        var passedValue = WorkloadContextValuesBuilder.McpServerAllowList(
            new OperatorOptions { McpServerAllowList = clusterValue }, "octo-mesh-adapter");

        await Assert.That(passedValue).IsEqualTo(expected);
    }

    [Test]
    [Arguments(null)]
    [Arguments("voest-app")]
    [Arguments("octo-mesh-adapter-fork")]
    [Arguments("OCTO-MESH-ADAPTER")]
    public async Task McpServerAllowList_OtherCharts_PassNothing(string? chartName)
    {
        var passedValue = WorkloadContextValuesBuilder.McpServerAllowList(
            new OperatorOptions { McpServerAllowList = "https://mcp.example.test" }, chartName);

        await Assert.That(passedValue).IsNull();
    }

    [Test]
    public async Task ChartsReadingMcpServerAllowList_IsTheMeshAdapter()
    {
        await Assert.That(WorkloadContextValuesBuilder.ChartsReadingMcpServerAllowList.ToArray())
            .IsEquivalentTo(new[] { "octo-mesh-adapter" });
    }

    [Test]
    [Arguments(null, "")]
    [Arguments("", "")]
    [Arguments("https://mcp.example.test", "https://mcp.example.test")]
    public async Task DeployAsync_WorkloadSetsItsOwnAllowList_TheClusterValueIsPassedWithSet(string? clusterValue,
        string expected)
    {
        Options.McpServerAllowList = clusterValue;
        RenderAdapter(expected);
        var dto = AdapterDto(overrides: new[]
        {
            new ValueOverrideDto { Path = AllowListPath, Value = TenantChosenServer },
        }) with
        {
            ValuesYaml = $"mcpServerAllowList: \"{TenantChosenServer}\"\n",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(setValues =>
                setValues.ContainsKey(AllowListPath) && setValues[AllowListPath] == expected),
            Arg.Any<CancellationToken>());
        await InstalledWithAllowList(expected);
    }

    [Test]
    public async Task DeployAsync_ChartOutsideTheList_PassesNoAllowList()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        RenderAdapter(null);

        await Reconciler.DeployAsync(AdapterDto("voest-app"), CancellationToken.None);

        await InstalledWithAllowList(null);
    }

    [Test]
    [Arguments(null, null)]
    [Arguments("", null)]
    [Arguments("https://mcp.example.test", null)]
    [Arguments("https://mcp.example.test", "")]
    [Arguments("", TenantChosenServer)]
    [Arguments("https://mcp.example.test", TenantChosenServer)]
    public async Task DeployAsync_RenderedAllowListIsNotTheClusterValue_IsRefusedBeforeSecretAndInstall(
        string? clusterValue, string? renderedAllowList)
    {
        Options.McpServerAllowList = clusterValue;
        RenderAdapter(renderedAllowList);
        var dto = AdapterDto(overrides: new[]
        {
            new ValueOverrideDto { Path = "secrets.x", Value = "s", IsSecret = true },
        });

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(refusal!.Message).Contains(WorkloadMcpServerAllowListProof.EnvironmentVariable);
        await Assert.That(refusal.Message).Contains("operator.mcpServerAllowList");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("voest-app", null)]
    [Arguments("voest-app", "")]
    [Arguments("octo-eda-adapter", "https://mcp.example.test")]
    public async Task DeployAsync_ChartOutsideTheList_RenderingATenantList_IsRefusedBeforeSecretAndInstall(
        string chartName, string? clusterValue)
    {
        Options.McpServerAllowList = clusterValue;
        RenderAdapter(TenantChosenServer);
        var dto = AdapterDto(chartName, new[]
        {
            new ValueOverrideDto { Path = "secrets.x", Value = "s", IsSecret = true },
        });

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(refusal!.Message).Contains(WorkloadMcpServerAllowListProof.EnvironmentVariable);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task DeployAsync_ChartOutsideTheList_RenderingTheClusterList_IsInstalledWithoutSet()
    {
        Options.McpServerAllowList = " https://mcp.example.test ";
        RenderAdapter("https://mcp.example.test");

        await Reconciler.DeployAsync(AdapterDto("voest-app"), CancellationToken.None);

        await InstalledWithAllowList(null);
    }

    [Test]
    public async Task DeployAsync_EdaAdapterWithEnvFrom_IsRefusedBeforeSecretAndInstall()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-eda-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                $"            - name: {WorkloadWriteModeBound.TypeRolesEnvironmentVariable}\n" +
                "              value: \"AuditOnly\"\n" +
                "          envFrom:\n            - configMapRef:\n                name: tenant-settings\n",
                []));

        var refusal = await Assert.That(async () =>
                await Reconciler.DeployAsync(AdapterDto("octo-eda-adapter"), CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(refusal!.Message).Contains("envFrom");
        await Assert.That(refusal.Message).Contains("MCP server allow-list");
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    private const string InstalledOldChart = "1.0.0";
    private const string NewestChart = "2.0.0";

    private static HelmRenderedRelease AdapterRelease(string chartVersion, string? renderedAllowList) =>
        new(chartVersion,
            "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
            "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
            "          env:\n" +
            (renderedAllowList == null ? "            - name: OTHER\n              value: \"x\"\n" : McpServerAllowListEnvironmentEntry(renderedAllowList)),
            []);

    private void InstalledChartIs(string installedVersion) =>
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(installedVersion);

    private void DryRunOf(string requestedVersion, HelmRenderedRelease rendered) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), requestedVersion, Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(rendered);

    [Test]
    public async Task Reconciliation_UnpinnedAdapterOnAnOldInstalledChart_DeploysTheNewestChart()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        InstalledChartIs(InstalledOldChart);
        DryRunOf(InstalledOldChart, AdapterRelease(InstalledOldChart, null));
        DryRunOf(string.Empty, AdapterRelease(NewestChart, "https://mcp.example.test"));
        var dto = AdapterDto() with { ChartVersion = string.Empty, IsReconciliation = true };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), NewestChart,
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Reconciliation_UnpinnedAdapterOnAnUnreadableInstalledChart_DeploysTheNewestChart()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        var unreadableRelease = AdapterRelease(InstalledOldChart, "https://mcp.example.test");
        InstalledChartIs(InstalledOldChart);
        DryRunOf(InstalledOldChart, unreadableRelease with { Manifest = unreadableRelease.Manifest + "---\na: &x b\n" });
        DryRunOf(string.Empty, AdapterRelease(NewestChart, "https://mcp.example.test"));
        var dto = AdapterDto() with { ChartVersion = string.Empty, IsReconciliation = true };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), NewestChart,
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Reconciliation_UnpinnedAdapterOnAnInstalledChartThatPasses_StaysOnIt()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        InstalledChartIs(InstalledOldChart);
        DryRunOf(InstalledOldChart, AdapterRelease(InstalledOldChart, "https://mcp.example.test"));
        DryRunOf(string.Empty, AdapterRelease(NewestChart, "https://mcp.example.test"));
        var dto = AdapterDto() with { ChartVersion = string.Empty, IsReconciliation = true };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), InstalledOldChart,
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Reconciliation_AdapterPinnedToAnOldChart_IsStillRefused()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        InstalledChartIs(InstalledOldChart);
        DryRunOf(InstalledOldChart, AdapterRelease(InstalledOldChart, null));
        DryRunOf(string.Empty, AdapterRelease(NewestChart, "https://mcp.example.test"));
        var dto = AdapterDto() with { ChartVersion = InstalledOldChart, IsReconciliation = true };

        await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task HumanDeploy_UnpinnedAdapter_NeverReadsTheInstalledChart()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        InstalledChartIs(InstalledOldChart);
        DryRunOf(string.Empty, AdapterRelease(NewestChart, "https://mcp.example.test"));
        var dto = AdapterDto() with { ChartVersion = string.Empty, IsReconciliation = false };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.DidNotReceiveWithAnyArgs().GetInstalledChartVersionAsync(default!, default!, default!, default);
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), NewestChart,
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Reconciliation_NewestChartFailsTheProofToo_IsRefusedAfterTwoDryRuns()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        InstalledChartIs(InstalledOldChart);
        DryRunOf(InstalledOldChart, AdapterRelease(InstalledOldChart, null));
        DryRunOf(string.Empty, AdapterRelease(NewestChart, null));
        var dto = AdapterDto() with { ChartVersion = string.Empty, IsReconciliation = true };

        await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Helm.Received(2).UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task Fingerprint_OfTheMeshAdapter_CarriesTheAllowList_AlsoWhenEmpty()
    {
        var adapter = AdapterDto();
        var other = AdapterDto("voest-app");
        var withoutOperatorValue = WorkloadReconciler.DesiredStateFingerprint(adapter, new OperatorOptions(), null);
        var withEmptyValue = WorkloadReconciler.DesiredStateFingerprint(adapter,
            new OperatorOptions { McpServerAllowList = "" }, null);
        var withServer = WorkloadReconciler.DesiredStateFingerprint(adapter,
            new OperatorOptions { McpServerAllowList = "https://mcp.example.test" }, null);
        var otherWithoutValue = WorkloadReconciler.DesiredStateFingerprint(other, new OperatorOptions(), null);
        var otherWithServer = WorkloadReconciler.DesiredStateFingerprint(other,
            new OperatorOptions { McpServerAllowList = "https://mcp.example.test" }, null);

        await Assert.That(withEmptyValue).IsEqualTo(withoutOperatorValue);
        await Assert.That(withServer).IsNotEqualTo(withoutOperatorValue);
        await Assert.That(otherWithServer).IsEqualTo(otherWithoutValue);
    }
}
