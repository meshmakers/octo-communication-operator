using System.Net;
using k8s.Autorest;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     AB#10485, Tyr's F1 on the real reconciler path (<see cref="WorkloadReconciler.DeployAsync" />): under Traefik the
///     release's body-size Middleware is applied before helm installs the Ingress, the pin is the last values file, a
///     refused Middleware write or a rendered Ingress without the reference fails the deploy before the Secret and the
///     install; ingress-nginx and the activator are unchanged; undeploy removes the Middleware.
/// </summary>
internal class TraefikBodyLimitReconcilerTests : WorkloadReconcilerTestsBase
{
    private const string Release = TenantId + "-" + WorkloadRtId;
    private const string MiddlewareName = Release + "-body-size";
    private const string Reference = DeploymentSiteNamespace + "-" + MiddlewareName + "@kubernetescrd";
    private const string ChartValues = "ingress:\n  enabled: false\n  annotations: {}\n";

    /// <summary>Each dry run and install: the values files in the order helm got them, and the pin file's content.</summary>
    private readonly List<(string Call, List<string> Files, string? Pin)> _calls = [];

    /// <summary>The order of the Middleware write and the install.</summary>
    private readonly List<string> _order = [];

    public TraefikBodyLimitReconcilerTests()
    {
        Options.Ingress = new IngressDefaultsOptions
        {
            ClassName = "traefik",
            Controller = "traefik",
            Annotations = [new IngressAnnotationOption { Name = "nginx.ingress.kubernetes.io/proxy-body-size", Value = "25m" }],
        };
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Gateway.ApplyTraefikMiddlewareAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                _order.Add("middleware");
                return Task.CompletedTask;
            });
        Helm.ShowValuesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(ChartValues);
        Helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(call =>
            {
                _order.Add("install");
                Capture("install", call.ArgAt<IReadOnlyList<string>>(4));
                return Task.CompletedTask;
            });
    }

    private void Capture(string name, IReadOnlyList<string> files)
    {
        var pin = files.FirstOrDefault(file => Path.GetFileName(file) == WorkloadTraefikBodyLimit.ValuesFileName);
        _calls.Add((name, files.ToList(), pin is null ? null : File.ReadAllText(pin)));
    }

    private void DryRunRenders(string manifest) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                Capture("dry-run", call.ArgAt<IReadOnlyList<string>>(4));
                return new HelmRenderedRelease("1.2.3", manifest, []);
            });

    private static WorkloadDeployedDto Dto(WorkloadTypeDto workloadType = WorkloadTypeDto.Application) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = workloadType,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "voest-app",
        ChartVersion = "1.2.3",
        IngressEnabled = true,
        Hostname = "app.example.test",
        ValuesYaml = "ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: octo-big@kubernetescrd\n",
        Values = [new ValueOverrideDto { Path = "db.password", Value = "p@ss", IsSecret = true }],
    };

    private static string Ingress(string annotationLines = "    traefik.ingress.kubernetes.io/router.middlewares: " +
                                                           Reference + "\n") =>
        "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" + annotationLines +
        "    cert-manager.io/cluster-issuer: x\nspec:\n  ingressClassName: traefik\n  rules:\n    - host: app.example.test\n" +
        "---\n";

    [Test]
    public async Task TheMiddlewareIsAppliedBeforeTheInstall_AndThePinIsTheLastFile()
    {
        DryRunRenders(Ingress());

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Assert.That(string.Join(",", _order)).IsEqualTo("middleware,install");
        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Is<object>(resource => MaxBytes(resource) == 25L * 1024 * 1024), Arg.Any<CancellationToken>());
        foreach (var (_, files, pin) in _calls)
        {
            await Assert.That(Path.GetFileName(files[^1])).IsEqualTo(WorkloadTraefikBodyLimit.ValuesFileName);
            await Assert.That(Path.GetFileName(files[^2])).IsEqualTo("values-overrides.yaml");
            await Assert.That(pin).Contains(Reference);
        }
    }

    [Test]
    public async Task ACustomBodySize_IsTheMiddlewaresLimit()
    {
        Options.Ingress.BodySize = "100m";
        DryRunRenders(Ingress());

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Is<object>(resource => MaxBytes(resource) == 100L * 1024 * 1024), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ARefusedMiddlewareWrite_FailsTheDeploy_BeforeTheSecretAndTheInstall()
    {
        DryRunRenders(Ingress());
        Gateway.ApplyTraefikMiddlewareAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Forbidden"));

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadTraefikBodyLimitException>();

        await Assert.That(refusal!.Message).Contains("middlewares.traefik.io");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task AForbiddenMiddlewareWrite_InANamespaceWithoutTheRole_NamesTheNamespaceAndTheChartValue()
    {
        // AB#10485 F2: the chart's Role for middlewares.traefik.io exists only in the deployment site namespace and
        // in operator.ingress.middlewareNamespaces. An adapter pool in a platform namespace not listed there gets a
        // 403; the deploy fails closed and says which namespace to add.
        const string platformNamespace = "octo-platform";
        Options.PlatformNamespace = platformNamespace;
        DryRunRenders(Ingress("    traefik.ingress.kubernetes.io/router.middlewares: " + platformNamespace + "-" +
                              MiddlewareName + "@kubernetescrd\n"));
        Gateway.ApplyTraefikMiddlewareAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<object>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpOperationException("Forbidden")
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.Forbidden), string.Empty),
            });
        var workload = Dto(WorkloadTypeDto.AdapterPool);

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(workload, CancellationToken.None))
            .Throws<WorkloadTraefikBodyLimitException>();

        await Assert.That(refusal!.Message).Contains("'" + platformNamespace + "'");
        await Assert.That(refusal.Message).Contains("operator.ingress.middlewareNamespaces");
        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(platformNamespace, MiddlewareName, Arg.Any<object>(),
            Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task ARenderedIngressWithoutTheMiddleware_IsRefused_BeforeAnyWrite()
    {
        DryRunRenders(Ingress("    traefik.ingress.kubernetes.io/router.middlewares: octo-big@kubernetescrd\n"));

        await Assert.That(async () => await Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadTraefikBodyLimitException>();

        await Gateway.DidNotReceiveWithAnyArgs().ApplyTraefikMiddlewareAsync(default!, default!, default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task Nginx_WritesNoMiddlewareAndNoPin()
    {
        Options.Ingress = new IngressDefaultsOptions { ClassName = "nginx" };
        DryRunRenders("apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\nspec:\n  ingressClassName: nginx\n");

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.DidNotReceiveWithAnyArgs().ApplyTraefikMiddlewareAsync(default!, default!, default!, default);
        foreach (var (_, files, _) in _calls)
        {
            await Assert.That(files.Any(file => Path.GetFileName(file) == WorkloadTraefikBodyLimit.ValuesFileName)).IsFalse();
        }
    }

    [Test]
    public async Task TheFingerprint_ChangesOnlyUnderTraefik()
    {
        var traefik = WorkloadReconciler.DesiredStateFingerprint(Dto(), Options, null);
        var nginxOptions = new OperatorOptions
        {
            DeploymentSiteNamespace = DeploymentSiteNamespace,
            Ingress = new IngressDefaultsOptions { ClassName = "nginx" },
        };
        var nginxWithBodySize = new OperatorOptions
        {
            DeploymentSiteNamespace = DeploymentSiteNamespace,
            Ingress = new IngressDefaultsOptions { ClassName = "nginx", BodySize = "10m" },
        };
        Options.Ingress.BodySize = "50m";
        var traefikOtherSize = WorkloadReconciler.DesiredStateFingerprint(Dto(), Options, null);

        await Assert.That(traefikOtherSize).IsNotEqualTo(traefik);
        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(Dto(), nginxOptions, null))
            .IsEqualTo(WorkloadReconciler.DesiredStateFingerprint(Dto(), nginxWithBodySize, null));
    }

    // ---- Tyr's prod-1 condition 2: every operator-written Middleware streams responses and bounds memory ----

    [Test]
    public async Task TheAppliedMiddleware_StreamsResponses_AndBoundsMemory()
    {
        Options.Ingress.MemRequestBodySize = "64m";
        DryRunRenders(Ingress());

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        // 64m is above the 25m limit: capped at the limit.
        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Is<object>(resource => MaxBytes(resource) == 25L * 1024 * 1024 &&
                                       MemBytes(resource) == 25L * 1024 * 1024 && StreamsResponses(resource)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AReconciliationOfAReleaseStampedBeforeTheChange_UpdatesTheExistingMiddleware()
    {
        // A release the F1 operator deployed carries a stamp without the stream part; the reconciliation after the
        // upgrade must not skip, so server-side apply writes memRequestBodyBytes into the existing Middleware.
        DryRunRenders(Ingress());
        var dto = Dto() with { IsReconciliation = true };
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(7, "deployed", WorkloadReconciler.DeployStampPrefix + "f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1f1"));

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Is<object>(resource => MemBytes(resource) == 1024L * 1024 && StreamsResponses(resource)),
            Arg.Any<CancellationToken>());
        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task AReconciliationWithTheCurrentStamp_Skips_AndAChangedMemSizeDoesNot()
    {
        // Without secret values the stamp is the plain fingerprint (no per-process salted checksum).
        DryRunRenders(Ingress());
        var withoutSecrets = Dto() with { IsReconciliation = true, Values = [] };
        var currentWithoutSecrets = WorkloadReconciler.DesiredStateFingerprint(withoutSecrets, Options, null);
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(8, "deployed", WorkloadReconciler.DeployStampPrefix + currentWithoutSecrets));

        await Reconciler.DeployAsync(withoutSecrets, CancellationToken.None);
        await Gateway.DidNotReceiveWithAnyArgs().ApplyTraefikMiddlewareAsync(default!, default!, default!, default);

        Options.Ingress.MemRequestBodySize = "512k";
        await Reconciler.DeployAsync(withoutSecrets, CancellationToken.None);

        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(withoutSecrets, Options, null))
            .IsNotEqualTo(currentWithoutSecrets);
        await Gateway.Received(1).ApplyTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Is<object>(resource => MemBytes(resource) == 512L * 1024 && StreamsResponses(resource)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TheFingerprint_CarriesTheMemSize_OnlyUnderTraefik()
    {
        var traefik = WorkloadReconciler.DesiredStateFingerprint(Dto(), Options, null);
        Options.Ingress.MemRequestBodySize = "2m";
        var traefikOtherMem = WorkloadReconciler.DesiredStateFingerprint(Dto(), Options, null);
        var nginx = new OperatorOptions
        {
            DeploymentSiteNamespace = DeploymentSiteNamespace,
            Ingress = new IngressDefaultsOptions { ClassName = "nginx" },
        };
        var nginxWithMem = new OperatorOptions
        {
            DeploymentSiteNamespace = DeploymentSiteNamespace,
            Ingress = new IngressDefaultsOptions { ClassName = "nginx", MemRequestBodySize = "2m" },
        };

        await Assert.That(traefikOtherMem).IsNotEqualTo(traefik);
        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(Dto(), nginx, null))
            .IsEqualTo(WorkloadReconciler.DesiredStateFingerprint(Dto(), nginxWithMem, null));
    }

    [Test]
    public async Task Undeploy_RemovesTheMiddleware()
    {
        await Reconciler.UndeployAsync(new WorkloadUndeployedDto
        {
            TenantId = TenantId, DeploymentSiteRtId = DeploymentSiteRtId, WorkloadRtId = WorkloadRtId,
            WorkloadName = WorkloadName, WorkloadType = WorkloadTypeDto.Application,
        }, CancellationToken.None);

        await Gateway.Received(1).DeleteTraefikMiddlewareAsync(DeploymentSiteNamespace, MiddlewareName,
            Arg.Any<CancellationToken>());
    }

    private static Dictionary<string, object> Buffering(object resource) =>
        (Dictionary<string, object>)((Dictionary<string, object>)((IDictionary<string, object>)resource)["spec"])
            ["buffering"];

    private static long MaxBytes(object resource) => (long)Buffering(resource)["maxRequestBodyBytes"];

    private static long MemBytes(object resource) => (long)Buffering(resource)["memRequestBodyBytes"];

    private static bool StreamsResponses(object resource) =>
        Buffering(resource).TryGetValue("disableResponseBuffer", out var value) && value is true;
}
