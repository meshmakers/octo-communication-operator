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
///     Tyr's untested cases of operator#77 (AB#11451 comment 6805253):
///     <list type="bullet">
///         <item>
///             O7: a missing namespace on either side means the release namespace; an Ingress in another namespace, and a
///             path to an own Service in another namespace, are refused.
///         </item>
///         <item>
///             O8: a path to an own Service of type ExternalName or without a selector, and Endpoints or EndpointSlice
///             objects in a release with an octo-ondemand Ingress, are refused.
///         </item>
///         <item>O9: only apiVersion v1, kind Service counts as a Service.</item>
///     </list>
///     Tyr's untested cases of operator#78 (AB#11451 comment 6805415): O10, an Endpoints or EndpointSlice object in any
///     release (also one without an octo-ondemand Ingress), and O11, a path Service selecting pods outside its release
///     and pods carrying another release's instance value, are refused.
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

    /// <summary>The release's own Service: v1, with a selector, in the release namespace (no explicit namespace).</summary>
    private const string OwnService =
        "---\napiVersion: v1\nkind: Service\nmetadata:\n  name: app\nspec:\n  selector:\n    app: app\n" +
        "    app.kubernetes.io/instance: " + Release + "\n";

    /// <summary>The release name of <see cref="Dto" />: {tenant}-{workloadRtId}.</summary>
    private const string Release = TenantId + "-" + WorkloadRtId;

    private static string Ingress(string extraAnnotation = "", string pathService = "app",
        string? ingressNamespace = null, string service = OwnService, string className = "octo-ondemand") =>
        "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n" +
        (ingressNamespace is null ? string.Empty : $"  namespace: {ingressNamespace}\n") + "  annotations:\n" +
        $"    nginx.ingress.kubernetes.io/default-backend: {Activator}\n" +
        "    nginx.ingress.kubernetes.io/proxy-read-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-send-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-body-size: 300m\n" + extraAnnotation +
        $"spec:\n  ingressClassName: {className}\n  rules:\n    - host: app.example.test\n      http:\n" +
        "        paths:\n          - path: /\n            pathType: Prefix\n            backend:\n              service:\n" +
        $"                name: {pathService}\n                port:\n                  number: 80\n" + service;

    private static string Deployment(string? allowListEnv = null) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
        "      containers:\n        - name: app\n          image: meshmakers/octo-mesh-adapter:1\n" +
        (allowListEnv is null ? string.Empty : "          env:\n" + allowListEnv) + "---\n";

    private async Task<string> RefusedBeforeSecretAndInstall(WorkloadDeployedDto dto, string mustNotShow)
    {
        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadOnDemandIngressException>();

        await Assert.That(refusal!.Message).DoesNotContain(mustNotShow);
        await Helm.Received(1).ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().DeleteSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
        return refusal.Message;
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

    private async Task Installed() =>
        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);

    private static string ServiceWith(string spec, string apiVersion = "v1", string? ns = null) =>
        $"---\napiVersion: {apiVersion}\nkind: Service\nmetadata:\n  name: app\n" +
        (ns is null ? string.Empty : $"  namespace: {ns}\n") + spec;

    private const string Selector = "spec:\n  selector:\n    app: app\n    app.kubernetes.io/instance: " + Release + "\n";

    // ---- O7: a missing namespace is the release namespace (AB#11451 comment 6805253) ----

    /// <summary>
    ///     O7, Ingress side: an Ingress with an explicit namespace other than the release's and a namespace-less own
    ///     Service of a platform Service's name. The Service lands in the release namespace, the Ingress does not.
    /// </summary>
    [Test]
    public async Task O7_AnIngressInAnotherNamespace_WithANamespacelessOwnService_IsRefused()
    {
        const string platformName = "octo-mesh-identity-services";
        var service = OwnService.Replace("  name: app\n", $"  name: {platformName}\n");
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(pathService: platformName, ingressNamespace: "platform", service: service), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "namespace: platform");

        await Assert.That(message).Contains("is rendered in another namespace than the release");
    }

    /// <summary>O7, Service side: a namespace-less Ingress and an own Service rendered in another namespace.</summary>
    [Test]
    public async Task O7_ANamespacelessIngress_WithAnOwnServiceInAnotherNamespace_IsRefused()
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(service: ServiceWith(Selector, ns: "platform")), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "platform");

        await Assert.That(message).Contains("routes a path to a Service this release does not render");
    }

    /// <summary>
    ///     O7, the other side: the release namespace written out on one side and left out on the other is the same
    ///     namespace, and installs.
    /// </summary>
    [Test]
    [Arguments(DeploymentSiteNamespace, null)]
    [Arguments(null, DeploymentSiteNamespace)]
    public async Task O7_TheReleaseNamespace_WrittenOutOnOneSide_Installs(string? ingressNamespace,
        string? serviceNamespace)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(ingressNamespace: ingressNamespace, service: ServiceWith(Selector, ns: serviceNamespace)),
            []));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Installed();
    }

    // ---- O8: the Service a path names cannot point elsewhere ----

    /// <summary>O8: an own path Service of type ExternalName pointing at a platform Service.</summary>
    [Test]
    public async Task O8_AnOwnPathServiceOfTypeExternalName_IsRefused()
    {
        var service = ServiceWith("spec:\n  type: ExternalName\n" +
                                  $"  externalName: {Activator}.octo.svc.cluster.local\n  selector:\n    app: app\n" +
                                  $"    app.kubernetes.io/instance: {Release}\n");
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(service: service), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "cluster.local");

        await Assert.That(message).Contains("routes a path to a Service of type ExternalName");
    }

    /// <summary>O8: an own path Service without a selector (its addresses come from Endpoints someone else writes).</summary>
    [Test]
    [Arguments("spec:\n  ports:\n    - port: 80\n")]
    [Arguments("spec:\n  selector: {}\n")]
    [Arguments("spec: {}\n")]
    public async Task O8_AnOwnPathServiceWithoutASelector_IsRefused(string spec)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(service: ServiceWith(spec)), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "selector: {}");

        await Assert.That(message).Contains("routes a path to a Service without a selector");
    }

    /// <summary>
    ///     O8: Endpoints or an EndpointSlice in the release of an octo-ondemand Ingress, in the manifest or in a hook,
    ///     are refused, also next to a selector Service; the address is not quoted.
    /// </summary>
    [Test]
    [Arguments("v1", "Endpoints", false)]
    [Arguments("discovery.k8s.io/v1", "EndpointSlice", false)]
    [Arguments("discovery.k8s.io/v1", "EndpointSlice", true)]
    public async Task O8_EndpointsOrAnEndpointSlice_InTheRelease_AreRefused(string apiVersion, string kind,
        bool inHook)
    {
        var endpoints = $"apiVersion: {apiVersion}\nkind: {kind}\nmetadata:\n  name: app-extra\n  labels:\n" +
                        "    kubernetes.io/service-name: app\n" +
                        (kind == "Endpoints"
                            ? "subsets:\n  - addresses:\n      - ip: 10.43.0.10\n    ports:\n      - port: 80\n"
                            : "addressType: IPv4\nendpoints:\n  - addresses:\n      - 10.43.0.10\nports:\n  - port: 80\n");
        var rendered = inHook
            ? new HelmRenderedRelease("1.2.3", Deployment() + Ingress(),
                [new HelmRenderedHook("templates/slice.yaml", endpoints, ["post-install"])])
            : new HelmRenderedRelease("1.2.3", Deployment() + Ingress() + "---\n" + endpoints, []);
        DryRunRenders("1.2.3", rendered);

        var message = await RefusedBeforeSecretAndInstall(Dto(), "10.43.0.10");

        await Assert.That(message).Contains("is an Endpoints or EndpointSlice object, which no workload may render");
    }

    /// <summary>
    ///     O8, the other side: a workload without an octo-ondemand Ingress keeps its selectorless Service and installs.
    /// </summary>
    [Test]
    public async Task O8_AWorkloadWithoutAnOnDemandIngress_KeepsItsSelectorlessService_AndInstalls()
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(service: ServiceWith("spec:\n  ports:\n    - port: 80\n"), className: "traefik"), []));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Installed();
    }

    // ---- O10/O11: what another release in the same site namespace renders (AB#11451 comment 6805415) ----

    /// <summary>
    ///     O10: a release without an octo-ondemand Ingress - on a cluster with or without the activator - that renders an
    ///     EndpointSlice or Endpoints labelled with another release's path Service is refused before the Secret and the
    ///     install; the address is not quoted.
    /// </summary>
    [Test]
    [Arguments("discovery.k8s.io/v1", "EndpointSlice", true)]
    [Arguments("v1", "Endpoints", true)]
    [Arguments("discovery.k8s.io/v1", "EndpointSlice", false)]
    public async Task O10_ACrossReleaseEndpointSlice_InAReleaseWithoutAnOnDemandIngress_IsRefused(string apiVersion,
        string kind, bool activator)
    {
        if (!activator)
        {
            Options.Ingress = new IngressDefaultsOptions { ClassName = "nginx" };
        }

        var endpoints = $"---\napiVersion: {apiVersion}\nkind: {kind}\nmetadata:\n  name: victim-app\n  labels:\n" +
                        "    kubernetes.io/service-name: app\n" +
                        (kind == "Endpoints"
                            ? "subsets:\n  - addresses:\n      - ip: 10.43.0.10\n    ports:\n      - port: 80\n"
                            : "addressType: IPv4\nendpoints:\n  - addresses:\n      - 10.43.0.10\nports:\n  - port: 80\n");
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + endpoints.TrimStart('-', '\n'), []));

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadOnDemandIngressException>();

        await Assert.That(refusal!.Message).Contains("is an Endpoints or EndpointSlice object");
        await Assert.That(refusal.Message).DoesNotContain("10.43.0.10");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    /// <summary>
    ///     O11: the path Service's selector matches pods by a label other releases or the platform carry too (no instance
    ///     value, or another release's).
    /// </summary>
    [Test]
    [Arguments("spec:\n  selector:\n    app.kubernetes.io/name: octo-mesh-communication-controller\n")]
    [Arguments("spec:\n  selector:\n    app: app\n    app.kubernetes.io/instance: octo-mesh\n")]
    [Arguments("spec:\n  selector:\n    app.kubernetes.io/instance: other-65d5c447b420da3fb12381b2\n")]
    public async Task O11_APathServiceSelectingPodsOutsideTheRelease_IsRefused(string spec)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(service: ServiceWith(spec)), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "octo-mesh-communication-controller");

        await Assert.That(message).Contains("whose selector does not carry app.kubernetes.io/instance");
    }

    /// <summary>
    ///     O11: a release - without any Ingress - whose pods carry the instance value of another release would join that
    ///     release's path Service; refused before the Secret and the install. The value is not quoted.
    /// </summary>
    [Test]
    public async Task O11_PodsLabelledWithAnotherReleasesInstance_AreRefused()
    {
        const string victim = "victim-65d5c447b420da3fb12381b2";
        var deployment = "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n" +
                         $"    metadata:\n      labels:\n        app.kubernetes.io/instance: {victim}\n    spec:\n" +
                         "      containers:\n        - name: app\n          image: meshmakers/octo-mesh-adapter:1\n";
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", deployment, []));

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadOnDemandIngressException>();

        await Assert.That(refusal!.Message).Contains("carries app.kubernetes.io/instance with the name of another release");
        await Assert.That(refusal.Message).DoesNotContain(victim);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    /// <summary>
    ///     O8 in a hook (Kassandra round 1): the manifest renders the path's selector Service, and a hook renders a Service
    ///     of the same name of type ExternalName or without a selector, which helm puts in its place (before-hook-creation
    ///     deletes by name). Every hook Service of a release with an octo-ondemand Ingress is refused.
    /// </summary>
    [Test]
    [Arguments("spec:\n  type: ExternalName\n  externalName: octo-mesh-identity-services.octo.svc.cluster.local\n")]
    [Arguments("spec:\n  ports:\n    - port: 80\n")]
    public async Task O8_AHookServiceReplacingThePathService_IsRefused(string spec)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3", Deployment() + Ingress(),
            [new HelmRenderedHook("templates/swap.yaml", ServiceWith(spec).TrimStart('-', '\n'), ["post-install"])]));

        var message = await RefusedBeforeSecretAndInstall(Dto(), "cluster.local");

        await Assert.That(message).Contains("is a Service in a hook of a release with an octo-ondemand Ingress");
    }

    /// <summary>O7: the plain YAML null forms of metadata.namespace are unset, i.e. the release namespace (Kassandra round 1).</summary>
    [Test]
    [Arguments("~")]
    [Arguments("null")]
    public async Task O7_APlainYamlNullNamespace_IsTheReleaseNamespace_AndInstalls(string nullForm)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(ingressNamespace: nullForm, service: ServiceWith(Selector, ns: nullForm)), []));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Installed();
    }

    // ---- O9: only apiVersion v1, kind Service ----

    /// <summary>O9: a custom resource of kind Service (non-v1 apiVersion) does not satisfy the own-release check.</summary>
    [Test]
    [Arguments("example.test/v1")]
    [Arguments("serving.knative.dev/v1")]
    public async Task O9_ACustomResourceOfKindService_DoesNotCount(string apiVersion)
    {
        DryRunRenders("1.2.3", new HelmRenderedRelease("1.2.3",
            Deployment() + Ingress(service: ServiceWith(Selector, apiVersion)), []));

        var message = await RefusedBeforeSecretAndInstall(Dto(), apiVersion);

        await Assert.That(message).Contains("routes a path to a Service this release does not render");
    }
}
