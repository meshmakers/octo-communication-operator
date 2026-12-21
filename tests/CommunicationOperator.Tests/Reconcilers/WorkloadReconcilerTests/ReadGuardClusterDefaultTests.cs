using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Platform operators set the node read guard mode and caps once per cluster
///     (<c>operator.runtimeReadGuardMode</c>, <c>…DefaultTake</c>, <c>…MaxResultTake</c>). The values reach every workload
///     as the lowest layer <c>runtimeReadGuard.*</c>; the mode is also the lower bound
///     <c>--set runtimeReadGuard.minimumMode</c> of the adapter charts in
///     <see cref="WorkloadContextValuesBuilder.ChartsReadingMinimumReadMode" />, so a per-adapter override may raise it,
///     never lower it - and the dry run must prove it.
/// </summary>
internal class ReadGuardClusterDefaultTests : WorkloadReconcilerTestsBase
{
    private const string BoundPath = "runtimeReadGuard.minimumMode";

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

    private void RenderAdapterWithReadMode(string? mode) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry() +
                (mode is null
                    ? string.Empty
                    : $"            - name: {WorkloadWriteModeBound.ReadGuardEnvironmentVariable}\n              value: \"{mode}\"\n"),
                []));

    private Task InstalledWithBound(string? expected) =>
        Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => expected == null
                ? !set.ContainsKey(BoundPath)
                : set.ContainsKey(BoundPath) && set[BoundPath] == expected),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());

    // ---- AC1 / AC2: projection as the lowest layer -------------------------------------------------------------

    [Test]
    [Arguments("Off")]
    [Arguments("Warn")]
    [Arguments("Enforce")]
    [Arguments(" Enforce ")]
    public async Task Build_ReadGuardMode_IsProjected(string value)
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { RuntimeReadGuardMode = value });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"runtimeReadGuard\":");
        await Assert.That(yaml!).Contains($"\"mode\": \"{value.Trim()}\"");
        await Assert.That(yaml!).DoesNotContain("defaultTake");
        await Assert.That(yaml!).DoesNotContain("maxResultTake");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("enforce")]
    [Arguments("WARN")]
    [Arguments("AuditOnly")]
    [Arguments("false")]
    [Arguments("Enforce; Off")]
    public async Task Build_ReadGuardModeUnsetOrInvalid_ProjectsNothing(string? value)
    {
        // Unset changes nothing: the adapters keep their chart default Warn and no caps.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            RuntimeReadGuardMode = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("runtimeReadGuard");
    }

    [Test]
    public async Task Build_ReadGuardCaps_AreProjectedInTheSameMap()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            RuntimeReadGuardMode = "Enforce",
            RuntimeReadGuardDefaultTake = 1000,
            RuntimeReadGuardMaxResultTake = int.MaxValue,
        });

        await Assert.That(yaml!).Contains("\"mode\": \"Enforce\"");
        await Assert.That(yaml!).Contains("\"defaultTake\": 1000");
        await Assert.That(yaml!).Contains($"\"maxResultTake\": {int.MaxValue}");
        await Assert.That(yaml!.Split("\"runtimeReadGuard\"").Length - 1).IsEqualTo(1);
    }

    [Test]
    public async Task Build_ReadGuardCapsWithoutMode_AreProjectedAlone()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            RuntimeReadGuardDefaultTake = 1000,
            RuntimeReadGuardMaxResultTake = 5000,
        });

        await Assert.That(yaml!).Contains("\"defaultTake\": 1000");
        await Assert.That(yaml!).Contains("\"maxResultTake\": 5000");
        await Assert.That(yaml!).DoesNotContain("\"mode\"");
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(int.MinValue)]
    public async Task Build_ReadGuardCapsBelowOne_AreNotProjected(int value)
    {
        // The chart refuses them; set outside the chart they would fail the render of every adapter on the cluster.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            RuntimeReadGuardDefaultTake = value,
            RuntimeReadGuardMaxResultTake = value,
        });

        await Assert.That(yaml!).DoesNotContain("runtimeReadGuard");
    }

    [Test]
    public async Task DeployAsync_ClusterDefaultInContextFile_AdapterOverrideInLaterFile()
    {
        // AC1/AC2: the cluster values travel in the context file (first -f layer); a per-adapter ValueOverride lands in
        // the overrides file, which helm applies later, so other caps (and a higher mode) of the adapter win.
        Options.RuntimeReadGuardMode = "Warn";
        Options.RuntimeReadGuardDefaultTake = 1000;
        Options.RuntimeReadGuardMaxResultTake = 5000;
        var contents = new List<string>();
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<IReadOnlyList<string>>(files => contents.AddRange(files.Select(File.ReadAllText))),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(Task.CompletedTask);
        var dto = AdapterDto(overrides: new[]
        {
            new ValueOverrideDto { Path = "runtimeReadGuard.maxResultTake", Value = "20000" },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Assert.That(contents.Count).IsEqualTo(3);
        await Assert.That(contents[0]).Contains("\"maxResultTake\": 5000");
        await Assert.That(contents[0]).Contains("\"defaultTake\": 1000");
        await Assert.That(contents[2]).Contains("20000");
    }

    // ---- AC3: lower bound with --set ----------------------------------------------------------------------------

    [Test]
    [Arguments("Off", "Off")]
    [Arguments("Warn", "Warn")]
    [Arguments("Enforce", "Enforce")]
    [Arguments(" Warn ", "Warn")]
    [Arguments(null, null)]
    [Arguments("", null)]
    [Arguments("enforce", null)]
    [Arguments("AuditOnly", null)]
    public async Task MinimumReadMode_AdapterCharts_IsTheClusterModeOrNothing(string? clusterMode, string? expected)
    {
        foreach (var chart in new[] { "octo-mesh-adapter", "octo-eda-adapter" })
        {
            var bound = WorkloadContextValuesBuilder.MinimumReadMode(
                new OperatorOptions { RuntimeReadGuardMode = clusterMode }, chart);
            await Assert.That(bound).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("voest-app")]
    [Arguments("octo-mesh-adapter-fork")]
    [Arguments("OCTO-MESH-ADAPTER")]
    public async Task MinimumReadMode_OtherCharts_PassNoBound(string? chartName)
    {
        var bound = WorkloadContextValuesBuilder.MinimumReadMode(
            new OperatorOptions { RuntimeReadGuardMode = "Enforce" }, chartName);

        await Assert.That(bound).IsNull();
    }

    [Test]
    public async Task ChartsReadingMinimumReadMode_AreTheMeshAndEdaAdapter()
    {
        await Assert.That(WorkloadContextValuesBuilder.ChartsReadingMinimumReadMode.OrderBy(c => c, StringComparer.Ordinal))
            .IsEquivalentTo(new[] { "octo-eda-adapter", "octo-mesh-adapter" });
        // A list of its own: the read guard list is not the writer list object (the writer list is changed separately).
        await Assert.That(ReferenceEquals(WorkloadContextValuesBuilder.ChartsReadingMinimumReadMode,
            WorkloadContextValuesBuilder.ChartsReadingMinimumWriteMode)).IsFalse();
    }

    [Test]
    [Arguments("octo-mesh-adapter")]
    [Arguments("octo-eda-adapter")]
    public async Task DeployAsync_AdapterRaisesTheMode_BoundStaysTheClusterMode(string chart)
    {
        // Raise: the cluster runs Warn, the adapter asks for Enforce through both of its own layers. The bound stays
        // the cluster's Warn (the chart runs the higher of both), the adapter's Enforce reaches helm in its own layers.
        Options.RuntimeReadGuardMode = "Warn";
        RenderAdapterWithReadMode("Enforce");
        var contents = new List<string>();
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<IReadOnlyList<string>>(files => contents.AddRange(files.Select(File.ReadAllText))),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(Task.CompletedTask);
        var dto = AdapterDto(chart, new[]
        {
            new ValueOverrideDto { Path = "runtimeReadGuard.mode", Value = "Enforce" },
        }) with
        {
            ValuesYaml = "runtimeReadGuard:\n  mode: \"Enforce\"\n",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await InstalledWithBound("Warn");
        await Assert.That(contents[^1]).Contains("Enforce");
    }

    [Test]
    [Arguments("octo-mesh-adapter", "Enforce", "Off")]
    [Arguments("octo-mesh-adapter", "Enforce", "Warn")]
    [Arguments("octo-mesh-adapter", "Warn", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", "Off")]
    public async Task DeployAsync_AdapterTriesToLowerTheMode_ClusterBoundWins(string chart, string clusterMode,
        string workloadMode)
    {
        // Attempted lower: the workload tries both of its own layers, also on the bound's own path; the bound travels
        // with --set, which helm applies after every -f file, so the workload cannot reach it.
        Options.RuntimeReadGuardMode = clusterMode;
        RenderAdapterWithReadMode(clusterMode);
        var dto = AdapterDto(chart, new[]
        {
            new ValueOverrideDto { Path = "runtimeReadGuard.mode", Value = workloadMode },
            new ValueOverrideDto { Path = BoundPath, Value = "Off" },
        }) with
        {
            ValuesYaml = $"runtimeReadGuard:\n  mode: \"{workloadMode}\"\n  minimumMode: \"Off\"\n",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey(BoundPath) && set[BoundPath] == clusterMode),
            Arg.Any<CancellationToken>());
        await InstalledWithBound(clusterMode);
    }

    [Test]
    public async Task DeployAsync_ClusterModeUnset_PassesNoBoundAndJudgesNothing()
    {
        // Unset: no --set, and a rendered adapter without any read guard variable still installs.
        RenderAdapterWithReadMode(null);
        var dto = AdapterDto(overrides: new[]
        {
            new ValueOverrideDto { Path = "runtimeReadGuard.mode", Value = "Off" },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await InstalledWithBound(null);
    }

    [Test]
    public async Task DeployAsync_ChartOutsideTheList_PassesNoBound()
    {
        Options.RuntimeReadGuardMode = "Enforce";
        RenderAdapterWithReadMode(null);

        await Reconciler.DeployAsync(AdapterDto("voest-app"), CancellationToken.None);

        await InstalledWithBound(null);
    }

    // ---- AC4: dry-run proof -------------------------------------------------------------------------------------

    [Test]
    [Arguments("octo-mesh-adapter", "Enforce", null)]
    [Arguments("octo-mesh-adapter", "Enforce", "Warn")]
    [Arguments("octo-mesh-adapter", "Enforce", "Off")]
    [Arguments("octo-mesh-adapter", "Warn", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", null)]
    public async Task DeployAsync_RenderedAdapterBelowTheBound_IsRefusedBeforeSecretAndInstall(string chart,
        string clusterMode, string? renderedMode)
    {
        // A chart version that does not read runtimeReadGuard.minimumMode drops the --set without an error (no mode at
        // all, or the workload's own lower one): the rendered release is refused, the running revision stays.
        Options.RuntimeReadGuardMode = clusterMode;
        RenderAdapterWithReadMode(renderedMode);
        var dto = AdapterDto(chart, new[]
        {
            new ValueOverrideDto { Path = "secrets.x", Value = "s", IsSecret = true },
        });

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(ex!.Message).Contains("Read guard mode");
        await Assert.That(ex.Message).Contains(BoundPath);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("Enforce", "Enforce")]
    [Arguments("Warn", "Warn")]
    [Arguments("Warn", "Enforce")]
    [Arguments("Warn", null)]
    [Arguments("Off", "Off")]
    public async Task DeployAsync_RenderedAdapterAtOrAboveTheBound_Installs(string clusterMode, string? renderedMode)
    {
        Options.RuntimeReadGuardMode = clusterMode;
        RenderAdapterWithReadMode(renderedMode);

        await Reconciler.DeployAsync(AdapterDto(), CancellationToken.None);

        await InstalledWithBound(clusterMode);
    }

    // ---- Desired state ------------------------------------------------------------------------------------------

    [Test]
    public async Task Fingerprint_ChangesWithTheReadGuardValues_ButNotWhileUnset()
    {
        // Unset values change nothing (no redeploy after an operator upgrade); setting one changes the desired state of
        // every workload - adapters through the projection and the bound, other charts through the projection.
        var adapter = AdapterDto();
        var other = AdapterDto("voest-app");
        var unset = WorkloadReconciler.DesiredStateFingerprint(adapter, new OperatorOptions(), null);
        var invalid = WorkloadReconciler.DesiredStateFingerprint(adapter, new OperatorOptions { RuntimeReadGuardMode = "enforce" }, null);
        var enforce = WorkloadReconciler.DesiredStateFingerprint(adapter, new OperatorOptions { RuntimeReadGuardMode = "Enforce" }, null);
        var caps = WorkloadReconciler.DesiredStateFingerprint(adapter, new OperatorOptions { RuntimeReadGuardMaxResultTake = 5000 }, null);
        var otherUnset = WorkloadReconciler.DesiredStateFingerprint(other, new OperatorOptions(), null);
        var otherEnforce = WorkloadReconciler.DesiredStateFingerprint(other, new OperatorOptions { RuntimeReadGuardMode = "Enforce" }, null);

        await Assert.That(invalid).IsEqualTo(unset);
        await Assert.That(enforce).IsNotEqualTo(unset);
        await Assert.That(caps).IsNotEqualTo(unset);
        await Assert.That(otherEnforce).IsNotEqualTo(otherUnset);
    }
}
