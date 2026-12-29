using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     AB#10485 on the real reconciler path (<see cref="WorkloadReconciler.DeployAsync" />), not on files a test puts in
///     order itself. Tyr's untested cases of operator#76 (AB#11451 comment 6804627):
///     <list type="bullet">
///         <item>
///             O1: a workload whose rendered octo-ondemand Ingress breaks the invariant is refused by the reconciler
///             (ApplyOnDemandPinAsync, ShowValuesAsync, RefuseOnDemandIngress) before the operator Secret is written
///             and before helm upgrade runs.
///         </item>
///         <item>
///             O2: values-ondemand.yaml is the last values file of the dry run, of the dry run after the MCP
///             allow-list re-pull, and of the real install, and it is written again for the re-pulled archive.
///         </item>
///     </list>
/// </summary>
internal class OnDemandIngressReconcilerTests : WorkloadReconcilerTestsBase
{
    private const string Activator = "octo-mesh-communication-controller-services";
    private const string OnDemandFileName = "values-ondemand.yaml";
    private const string InstalledOldChart = "1.0.0";
    private const string NewestChart = "2.0.0";

    /// <summary>A chart's own values with an ingress mapping, so the operator passes its pin.</summary>
    private const string ChartValues =
        "ingress:\n  enabled: false\n  className: \"\"\n  annotations:\n    cert-manager.io/cluster-issuer: x\n";

    /// <summary>The newest chart of the re-pull sets a guarded annotation by default, which the pin then nulls.</summary>
    private const string NewestChartValues =
        "ingress:\n  annotations:\n    nginx.ingress.kubernetes.io/proxy-buffer-size: 16k\n";

    /// <summary>Each dry run and install: the values files in the order helm got them, and the pin file's content.</summary>
    private readonly List<(string Call, List<string> Files, string? Pin)> _calls = [];

    public OnDemandIngressReconcilerTests()
    {
        Options.Ingress = new IngressDefaultsOptions
        {
            ClassName = "traefik",
            Controller = "traefik",
            OnDemand = new IngressOnDemandOptions { ActivatorService = Activator },
        };
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Helm.ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call =>
            call.ArgAt<string>(0).Contains(NewestChart, StringComparison.Ordinal) ? NewestChartValues : ChartValues);
        Helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(call =>
            {
                Capture("install", call.ArgAt<IReadOnlyList<string>>(4));
                return Task.CompletedTask;
            });
    }

    private void Capture(string name, IReadOnlyList<string> files)
    {
        // The reconciler passes one list it changes again later, and deletes the files after the deploy: take both now.
        var pin = files.FirstOrDefault(file => Path.GetFileName(file) == OnDemandFileName);
        _calls.Add((name, files.ToList(), pin is null ? null : File.ReadAllText(pin)));
    }

    private void DryRunRenders(string requestedVersion, HelmRenderedRelease rendered) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), requestedVersion, Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Capture("dry-run " + requestedVersion, call.ArgAt<IReadOnlyList<string>>(4));
                return rendered;
            });

    /// <summary>A workload with every layer the pin has to beat: context, ValuesYaml, a plain and a secret override.</summary>
    private static WorkloadDeployedDto Dto(WorkloadTypeDto type = WorkloadTypeDto.Application,
        string chartName = "voest-app", string chartVersion = "1.2.3", bool isReconciliation = false) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = type,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = chartName,
        ChartVersion = chartVersion,
        IngressEnabled = true,
        Hostname = "app.example.test",
        ValuesYaml = "ingress:\n  className: traefik\n",
        Values =
        [
            new ValueOverrideDto { Path = "ingress.className", Value = "nginx" },
            new ValueOverrideDto { Path = "db.password", Value = "p@ss", IsSecret = true },
        ],
        IsReconciliation = isReconciliation,
    };

    private static string Ingress(string extraAnnotation = "", string pathService = "app") =>
        "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" +
        $"    nginx.ingress.kubernetes.io/default-backend: {Activator}\n" +
        "    nginx.ingress.kubernetes.io/proxy-read-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-send-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-body-size: 300m\n" + extraAnnotation +
        "spec:\n  ingressClassName: octo-ondemand\n  rules:\n    - host: app.example.test\n      http:\n" +
        "        paths:\n          - path: /\n            pathType: Prefix\n            backend:\n              service:\n" +
        $"                name: {pathService}\n                port:\n                  number: 80\n" +
        "---\napiVersion: v1\nkind: Service\nmetadata:\n  name: app\nspec: {}\n";

    private static string Deployment(string? allowListEnv = null) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
        "      containers:\n        - name: app\n          image: meshmakers/octo-mesh-adapter:1\n" +
        (allowListEnv is null ? string.Empty : "          env:\n" + allowListEnv) + "---\n";

    private async Task RefusedBeforeSecretAndInstall(WorkloadDeployedDto dto, string mustNotShow)
    {
        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadOnDemandIngressException>();

        await Assert.That(refusal!.Message).DoesNotContain(mustNotShow);
        await Helm.Received(1).ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().DeleteSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    /// <summary>O1: an added auth-url on the rendered octo-ondemand Ingress.</summary>
    [Test]
    public async Task O1_AnAddedAnnotation_IsRefusedBeforeTheSecretAndTheInstall()
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress("    nginx.ingress.kubernetes.io/auth-url: http://sink.example.test/probe\n"), []));

        await RefusedBeforeSecretAndInstall(Dto(), "sink.example.test");
    }

    /// <summary>O1 with O3: a path backend to the activator Service or to another release's Service.</summary>
    [Test]
    [Arguments(Activator)]
    [Arguments("other-release-app")]
    public async Task O1_APathBackendOutsideTheRelease_IsRefusedBeforeTheSecretAndTheInstall(string pathService)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(pathService: pathService), []));

        await RefusedBeforeSecretAndInstall(Dto(), "other-release-app");
    }

    /// <summary>O1, the other side: the pinned Ingress of the release installs, and the pin went to the dry run.</summary>
    [Test]
    public async Task O1_ThePinnedIngress_Installs_WithThePinAsTheLastFile()
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(), []));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.ReceivedWithAnyArgs(1).CreateSecretAsync(default!, default!, default);
        await Assert.That(string.Join(",", _calls.Select(call => call.Call))).IsEqualTo("dry-run 1.2.3,install");
        foreach (var (_, files, pin) in _calls)
        {
            // context, ValuesYaml, overrides, then the pin.
            await Assert.That(files.Count).IsEqualTo(4);
            await Assert.That(Path.GetFileName(files[^1])).IsEqualTo(OnDemandFileName);
            await Assert.That(Path.GetFileName(files[^2])).IsEqualTo("values-overrides.yaml");
            await Assert.That(files.Count(file => Path.GetFileName(file) == OnDemandFileName)).IsEqualTo(1);
            await Assert.That(pin).Contains("className: \"octo-ondemand\"");
            await Assert.That(pin).Contains($"\"nginx.ingress.kubernetes.io/default-backend\": \"{Activator}\"");
        }
    }

    /// <summary>
    ///     O2: the reconciliation of an unpinned mesh adapter on an installed chart that does not render the MCP server
    ///     allow-list pulls the newest chart again (WorkloadReconciler.cs, after the first dry run). The pin is written
    ///     anew for that archive and stays the last file, exactly once, in the second dry run and in the real install.
    /// </summary>
    [Test]
    public async Task O2_ThePinStaysTheLastFile_AfterTheMcpAllowListRePull_AndInTheInstall()
    {
        Options.McpServerAllowList = "https://mcp.example.test";
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(InstalledOldChart);
        DryRunRenders(InstalledOldChart, new HelmRenderedRelease(InstalledOldChart, Deployment() + Ingress(), []));
        DryRunRenders(string.Empty, new HelmRenderedRelease(NewestChart,
            Deployment(McpServerAllowListEnvironmentEntry("https://mcp.example.test")) + Ingress(), []));
        // The re-pulled archive of the newest chart.
        Helm.PullAsync(Arg.Any<string>(), string.Empty, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns($"/pulled/newest-{NewestChart}.tgz");

        await Reconciler.DeployAsync(
            Dto(WorkloadTypeDto.Adapter, "octo-mesh-adapter", string.Empty, isReconciliation: true),
            CancellationToken.None);

        await Assert.That(string.Join(",", _calls.Select(call => call.Call)))
            .IsEqualTo($"dry-run {InstalledOldChart},dry-run ,install");
        await Helm.Received(2).ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await Helm.Received(1).ShowValuesAsync($"/pulled/newest-{NewestChart}.tgz", Arg.Any<CancellationToken>());
        foreach (var (_, files, _) in _calls)
        {
            await Assert.That(Path.GetFileName(files[^1])).IsEqualTo(OnDemandFileName);
            await Assert.That(files.Count(file => Path.GetFileName(file) == OnDemandFileName)).IsEqualTo(1);
        }

        // The first pin was written for the installed chart, the second and the install's for the newest one.
        await Assert.That(_calls[0].Pin).DoesNotContain("proxy-buffer-size");
        await Assert.That(_calls[1].Pin).Contains("\"nginx.ingress.kubernetes.io/proxy-buffer-size\": null");
        await Assert.That(_calls[2].Pin).IsEqualTo(_calls[1].Pin);
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), $"/pulled/newest-{NewestChart}.tgz", NewestChart,
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    /// <summary>O2, the other side: a chart without an ingress mapping gets no pin file, and its octo-ondemand Ingress is refused.</summary>
    [Test]
    public async Task O2_AChartWithoutAnIngressMapping_GetsNoPin_AndItsOnDemandIngressIsRefused()
    {
        Helm.ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns("image:\n  tag: 1\n");
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress("    nginx.ingress.kubernetes.io/server-alias: victim.example.test\n"), []));

        await RefusedBeforeSecretAndInstall(Dto(), "victim.example.test");

        await Assert.That(_calls).HasSingleItem();
        await Assert.That(_calls[0].Files.Any(file => Path.GetFileName(file) == OnDemandFileName)).IsFalse();
    }
}
