using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     AB#10485, Tyr's follow-up F1: under Traefik every workload Ingress is limited by the release's body-size Middleware
///     with the cluster's size (default 25m), and no workload value can drop or raise it. ingress-nginx clusters and
///     clusters with the HTTP activator (class octo-ondemand) are unchanged. Abuse cases B1-B8:
///     <list type="bullet">
///         <item>B1: the workload's ValuesYaml sets its own router.middlewares (or an empty one) - the pin replaces it.</item>
///         <item>B2: a ValueOverride on ingress.annotations.* sets router.middlewares - the pin replaces it.</item>
///         <item>B3: a chart renders an Ingress without the annotation (not from ingress.annotations) - refused.</item>
///         <item>B4: an Ingress on another class (served by another provider, e.g. ingress-nginx) - refused.</item>
///         <item>B5: an IngressRoute route without the Middleware - refused.</item>
///         <item>B6: the release renders a Middleware of the operator's name (with a higher limit) - refused.</item>
///         <item>B7: a size of 0 (nginx: no limit) or a malformed size - the default 25m applies.</item>
///         <item>B8: a hook renders an Ingress without the annotation - refused.</item>
///         <item>B9: the release renders a Middleware named after another release's body-size Middleware - refused.</item>
///         <item>B10: the release renders a Gateway API route, which Traefik would serve without the Middleware - refused.</item>
///         <item>B11: Operator:Ingress:ClassName is empty under Traefik - every Ingress is refused (fail closed).</item>
///         <item>B12: a malformed activator setting (the activator is off) keeps the body limit.</item>
///         <item>B13 (Tyr T13): the release renders another Traefik kind (IngressRouteTCP/UDP, TLSOption,
///         ServersTransport, TraefikService, its own Middleware), traefik.io or traefik.containo.us - refused.</item>
///     </list>
/// </summary>
internal class WorkloadTraefikBodyLimitTests
{
    private const string ReleaseNamespace = "octo";
    private const string Release = "acme-65d5c447b420da3fb12381b1";
    private const string Reference = ReleaseNamespace + "-" + Release + "-body-size@kubernetescrd";

    private static IngressDefaultsOptions Traefik(string? bodySize = null, string? annotationSize = null,
        string? activator = null, string className = "traefik", string? mem = null) => new()
    {
        ClassName = className,
        Controller = "traefik",
        ClusterIssuer = "letsencrypt",
        BodySize = bodySize,
        MemRequestBodySize = mem,
        Annotations = annotationSize is null
            ? []
            : [new IngressAnnotationOption { Name = "nginx.ingress.kubernetes.io/proxy-body-size", Value = annotationSize }],
        OnDemand = new IngressOnDemandOptions { ActivatorService = activator },
    };

    private static readonly WorkloadTraefikBodyLimit.Settings Settings =
        WorkloadTraefikBodyLimit.Resolve(Traefik())!;

    private static IReadOnlyList<string> Judge(string manifest, WorkloadTraefikBodyLimit.Settings? settings = null,
        IReadOnlyList<HelmRenderedHook>? hooks = null) =>
        WorkloadTraefikBodyLimit.Violations(new HelmRenderedRelease("1.0.0", manifest, hooks ?? []),
            settings ?? Settings, ReleaseNamespace, Release);

    private static string Ingress(string annotationLines, string className = "traefik") =>
        "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" + annotationLines +
        $"spec:\n  ingressClassName: {className}\n  rules:\n    - host: app.example.test\n";

    // ---- settings ----

    [Test]
    public async Task Traefik_DefaultsTo25m()
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik());

        await Assert.That(settings).IsNotNull();
        await Assert.That(settings!.BodySize).IsEqualTo("25m");
        await Assert.That(settings.MaxRequestBodyBytes).IsEqualTo(25L * 1024 * 1024);
        await Assert.That(settings.IngressClass).IsEqualTo("traefik");
    }

    [Test]
    public async Task Traefik_TakesTheClusterNginxBodySizeAnnotation()
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(annotationSize: "40m"))!;

        await Assert.That(settings.MaxRequestBodyBytes).IsEqualTo(40L * 1024 * 1024);
    }

    [Test]
    public async Task Traefik_CustomBodySizeWinsOverTheAnnotation()
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: "110m", annotationSize: "40m"))!;

        await Assert.That(settings.BodySize).IsEqualTo("110m");
        await Assert.That(settings.MaxRequestBodyBytes).IsEqualTo(115343360L);
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("25mb")]
    [Arguments("1t")]
    [Arguments("unlimited")]
    public async Task B7_AMalformedOrUnlimitedSize_FallsBackTo25m(string size)
    {
        var configured = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: size))!;
        var annotated = WorkloadTraefikBodyLimit.Resolve(Traefik(annotationSize: size))!;

        await Assert.That(configured.MaxRequestBodyBytes).IsEqualTo(25L * 1024 * 1024);
        await Assert.That(annotated.MaxRequestBodyBytes).IsEqualTo(25L * 1024 * 1024);
        await Assert.That(WorkloadTraefikBodyLimit.Problem(Traefik(bodySize: size))).IsNotNull();
        await Assert.That(WorkloadTraefikBodyLimit.Problem(Traefik(annotationSize: size))).IsNotNull();
    }

    [Test]
    [Arguments("512", 512L)]
    [Arguments("8k", 8192L)]
    [Arguments("25M", 26214400L)]
    [Arguments("1g", 1073741824L)]
    public async Task ParseBytes_Reads1024BasedUnits(string size, long bytes) =>
        await Assert.That(WorkloadTraefikBodyLimit.ParseBytes(size)).IsEqualTo(bytes);

    [Test]
    public async Task Nginx_HasNoBodyLimitMiddleware()
    {
        var nginx = new IngressDefaultsOptions { ClassName = "nginx" };
        var nginxExplicit = new IngressDefaultsOptions { ClassName = "nginx", Controller = "nginx", BodySize = "10m" };

        await Assert.That(WorkloadTraefikBodyLimit.Resolve(nginx)).IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.Resolve(nginxExplicit)).IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.Problem(new IngressDefaultsOptions { BodySize = "x" })).IsNull();
    }

    [Test]
    public async Task OnDemand_WorkloadsAreUnaffected()
    {
        // With the activator configured every workload Ingress runs on octo-ondemand, whose body size the
        // octo-ondemand pin sets (a malformed activator setting: B12).
        await Assert.That(WorkloadTraefikBodyLimit.Resolve(Traefik(activator: "octo-mesh-communication-controller-services")))
            .IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.PinnedValuesYaml(null, ReleaseNamespace, Release, "ingress: {}\n"))
            .IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.Violations(
            new HelmRenderedRelease("1.0.0", Ingress(string.Empty, "octo-ondemand"), []), null, ReleaseNamespace,
            Release)).IsEmpty();
    }

    // ---- the Middleware ----

    [Test]
    public async Task Middleware_CarriesTheLimitTheClassAndDisableResponseBuffer()
    {
        var owner = new V1OwnerReference { ApiVersion = "octo-mesh.meshmakers.io/v1", Kind = "DeploymentSite", Name = "s", Uid = "u" };
        var resource = WorkloadTraefikBodyLimit.MiddlewareResource(Settings, ReleaseNamespace, Release,
            new Dictionary<string, string> { ["octo-mesh.meshmakers.io/managed-by"] = "communication-operator" }, owner);

        var metadata = (Dictionary<string, object>)resource["metadata"];
        var annotations = (Dictionary<string, string>)metadata["annotations"];
        var buffering = (Dictionary<string, object>)((Dictionary<string, object>)resource["spec"])["buffering"];

        await Assert.That(resource["apiVersion"]).IsEqualTo("traefik.io/v1alpha1");
        await Assert.That(resource["kind"]).IsEqualTo("Middleware");
        await Assert.That(metadata["name"]).IsEqualTo(Release + "-body-size");
        await Assert.That(metadata["namespace"]).IsEqualTo(ReleaseNamespace);
        await Assert.That(annotations["kubernetes.io/ingress.class"]).IsEqualTo("traefik");
        await Assert.That(buffering["maxRequestBodyBytes"]).IsEqualTo(26214400L);
        await Assert.That((bool)buffering["disableResponseBuffer"]).IsTrue();
        await Assert.That(metadata.ContainsKey("ownerReferences")).IsTrue();
    }

    [Test]
    public async Task Middleware_CustomClassAndCustomSize()
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: "5m", className: "traefik-internal"))!;
        var resource = WorkloadTraefikBodyLimit.MiddlewareResource(settings, ReleaseNamespace, Release,
            new Dictionary<string, string>(), null);
        var metadata = (Dictionary<string, object>)resource["metadata"];
        var buffering = (Dictionary<string, object>)((Dictionary<string, object>)resource["spec"])["buffering"];

        await Assert.That(((Dictionary<string, string>)metadata["annotations"])["kubernetes.io/ingress.class"])
            .IsEqualTo("traefik-internal");
        await Assert.That(buffering["maxRequestBodyBytes"]).IsEqualTo(5L * 1024 * 1024);
        await Assert.That(metadata.ContainsKey("ownerReferences")).IsFalse();
    }

    // ---- streamed responses and the in-memory part (Tyr's prod-1 condition 2) ----
    // Invariant: every operator-written workload Middleware streams responses and bounds memory.
    // S1: a MemRequestBodySize above the body limit is capped at the limit.
    // S2: a MemRequestBodySize of 0, a negative or a malformed one fails closed to 1m (capped), with a startup problem.

    private static Dictionary<string, object> Buffering(WorkloadTraefikBodyLimit.Settings settings) =>
        (Dictionary<string, object>)((Dictionary<string, object>)WorkloadTraefikBodyLimit.MiddlewareResource(settings,
            ReleaseNamespace, Release, new Dictionary<string, string>(), null)["spec"])["buffering"];

    [Test]
    public async Task Stream_DefaultsTo1MiInMemory_AndStreamsResponses()
    {
        var buffering = Buffering(Settings);

        await Assert.That(Settings.MemRequestBodyBytes).IsEqualTo(1024L * 1024);
        await Assert.That(buffering["memRequestBodyBytes"]).IsEqualTo(1024L * 1024);
        await Assert.That((bool)buffering["disableResponseBuffer"]).IsTrue();
        await Assert.That(buffering.Keys.Order(StringComparer.Ordinal).ToArray())
            .IsEquivalentTo(new[] { "disableResponseBuffer", "maxRequestBodyBytes", "memRequestBodyBytes" });
    }

    [Test]
    public async Task Stream_ACustomMemSizeBelowTheLimit_IsWritten()
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: "25m", mem: "512k"))!;

        await Assert.That(Buffering(settings)["memRequestBodyBytes"]).IsEqualTo(512L * 1024);
        await Assert.That(WorkloadTraefikBodyLimit.MemProblem(Traefik(mem: "512k"))).IsNull();
    }

    [Test]
    [Arguments("10m", "5m", 5L * 1024 * 1024)]
    [Arguments("1g", "25m", 25L * 1024 * 1024)]
    [Arguments(null, "512k", 512L * 1024)]
    [Arguments("1m", "1m", 1024L * 1024)]
    public async Task S1_AMemSizeAboveTheLimit_IsCappedAtTheLimit(string? mem, string bodySize, long expected)
    {
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: bodySize, mem: mem))!;
        var buffering = Buffering(settings);

        await Assert.That(buffering["memRequestBodyBytes"]).IsEqualTo(expected);
        await Assert.That((long)buffering["memRequestBodyBytes"] <= (long)buffering["maxRequestBodyBytes"]).IsTrue();
        await Assert.That((bool)buffering["disableResponseBuffer"]).IsTrue();
    }

    [Test]
    [Arguments("0")]
    [Arguments("-1")]
    [Arguments("-1m")]
    [Arguments("1mb")]
    [Arguments("1t")]
    [Arguments("9999999")]
    [Arguments("unlimited")]
    public async Task S2_AZeroNegativeOrMalformedMemSize_FailsClosedTo1Mi(string mem)
    {
        var options = Traefik(mem: mem);
        var settings = WorkloadTraefikBodyLimit.Resolve(options)!;
        var small = WorkloadTraefikBodyLimit.Resolve(Traefik(bodySize: "256k", mem: mem))!;

        await Assert.That(settings.MemRequestBodyBytes).IsEqualTo(1024L * 1024);
        await Assert.That(small.MemRequestBodyBytes).IsEqualTo(256L * 1024);
        await Assert.That(settings.MaxRequestBodyBytes).IsEqualTo(25L * 1024 * 1024);
        await Assert.That(WorkloadTraefikBodyLimit.MemProblem(options)).IsEqualTo(
            "Operator:Ingress:MemRequestBodySize is no size such as 1m");
    }

    [Test]
    public async Task Stream_NoMemProblemWithNginxOrTheActivator()
    {
        await Assert.That(WorkloadTraefikBodyLimit.MemProblem(new IngressDefaultsOptions { MemRequestBodySize = "x" }))
            .IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.MemProblem(
            Traefik(activator: "octo-mesh-communication-controller-services", mem: "x"))).IsNull();
        await Assert.That(WorkloadTraefikBodyLimit.MemProblem(Traefik())).IsNull();
    }

    [Test]
    public async Task PinnedValues_NameTheMiddlewareOfTheRelease()
    {
        var pinned = WorkloadTraefikBodyLimit.PinnedValuesYaml(Settings, ReleaseNamespace, Release, "ingress:\n  enabled: false\n");

        await Assert.That(pinned).IsEqualTo(
            "ingress:\n  annotations:\n    \"traefik.ingress.kubernetes.io/router.middlewares\": \"" + Reference + "\"\n");
        await Assert.That(WorkloadTraefikBodyLimit.PinnedValuesYaml(Settings, ReleaseNamespace, Release, "image: {}\n"))
            .IsNull();
    }

    // ---- the check of the rendered release ----

    [Test]
    public async Task AnIngressWithTheMiddleware_Passes()
    {
        await Assert.That(Judge(Ingress($"    traefik.ingress.kubernetes.io/router.middlewares: {Reference}\n"))).IsEmpty();
        await Assert.That(Judge(Ingress($"    traefik.ingress.kubernetes.io/router.middlewares: other@file, {Reference}\n")))
            .IsEmpty();
    }

    [Test]
    public async Task B3_AnIngressWithoutTheMiddleware_IsRefused()
    {
        var violations = Judge(Ingress("    cert-manager.io/cluster-issuer: letsencrypt\n"));

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("lacks the annotation traefik.ingress.kubernetes.io/router.middlewares");
        await Assert.That(Judge(Ingress("    traefik.ingress.kubernetes.io/router.middlewares: octo-other-body-size@kubernetescrd\n")))
            .HasSingleItem();
        await Assert.That(Judge(Ingress("    traefik.ingress.kubernetes.io/router.middlewares: \"\"\n"))).HasSingleItem();
    }

    [Test]
    public async Task B4_AnIngressOnAnotherClass_IsRefused()
    {
        var annotation = $"    traefik.ingress.kubernetes.io/router.middlewares: {Reference}\n";

        await Assert.That(Judge(Ingress(annotation, "nginx"))).HasSingleItem();
        await Assert.That(Judge(Ingress(annotation, "octo-ondemand"))).HasSingleItem();
        await Assert.That(Judge(Ingress(annotation + "    kubernetes.io/ingress.class: nginx\n"))).HasSingleItem();
        var withoutClass = "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" +
                           annotation + "spec:\n  rules: []\n";
        await Assert.That(Judge(withoutClass)).HasSingleItem();
        var legacyOnly = "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" +
                         annotation + "    kubernetes.io/ingress.class: traefik\nspec:\n  rules: []\n";
        await Assert.That(Judge(legacyOnly)).IsEmpty();
    }

    [Test]
    public async Task B5_AnIngressRouteWithoutTheMiddleware_IsRefused()
    {
        const string route =
            "apiVersion: traefik.io/v1alpha1\nkind: IngressRoute\nmetadata:\n  name: app\nspec:\n  routes:\n" +
            "    - match: Host(`app.example.test`)\n      services:\n        - name: app\n          port: 80\n";
        var withMiddleware = route + "      middlewares:\n        - name: " + Release + "-body-size\n";
        var foreignNamespace = withMiddleware + "          namespace: other\n";

        await Assert.That(Judge(route)).HasSingleItem();
        await Assert.That(Judge(withMiddleware)).IsEmpty();
        await Assert.That(Judge(foreignNamespace)).HasSingleItem();
    }

    [Test]
    public async Task B6_AMiddlewareOfTheOperatorsName_IsRefused()
    {
        var middleware = "apiVersion: traefik.io/v1alpha1\nkind: Middleware\nmetadata:\n  name: " + Release +
                         "-body-size\nspec:\n  buffering:\n    maxRequestBodyBytes: 1073741824\n";
        var otherName = "apiVersion: traefik.io/v1alpha1\nkind: Middleware\nmetadata:\n  name: app-headers\nspec: {}\n";

        await Assert.That(Judge(middleware)).HasSingleItem();
        // B13: a workload's own Middleware of any name is refused, too (only the operator renders Middlewares).
        await Assert.That(Judge(otherName)).HasSingleItem();
    }

    [Test]
    public async Task B9_AMiddlewareNamedAfterAnotherRelease_IsRefused()
    {
        // Releases share the namespace: another release's Middleware name would be co-owned by this release's helm.
        var foreign = "apiVersion: traefik.io/v1alpha1\nkind: Middleware\nmetadata:\n  name: other-65d5c447b420da3fb12381b2" +
                      "-body-size\nspec:\n  buffering:\n    maxRequestBodyBytes: 1073741824\n";
        var anyCase = "apiVersion: traefik.io/v1alpha1\nkind: Middleware\nmetadata:\n  name: x-Body-Size\nspec: {}\n";

        await Assert.That(Judge(foreign)).HasSingleItem();
        await Assert.That(Judge(anyCase)).HasSingleItem();
    }

    [Test]
    public async Task B10_AGatewayApiRoute_IsRefused()
    {
        var httpRoute = "apiVersion: gateway.networking.k8s.io/v1\nkind: HTTPRoute\nmetadata:\n  name: app\nspec:\n" +
                        "  rules:\n    - backendRefs:\n        - name: app\n          port: 80\n";
        var grpcRoute = "apiVersion: gateway.networking.k8s.io/v1\nkind: GRPCRoute\nmetadata:\n  name: app\nspec: {}\n";
        var otherGroup = "apiVersion: example.com/v1\nkind: HTTPRoute\nmetadata:\n  name: app\nspec: {}\n";

        await Assert.That(Judge(httpRoute)).HasSingleItem();
        await Assert.That(Judge(grpcRoute)).HasSingleItem();
        await Assert.That(Judge(otherGroup)).IsEmpty();
        // Nothing of it under ingress-nginx.
        await Assert.That(WorkloadTraefikBodyLimit.Violations(new HelmRenderedRelease("1.0.0", httpRoute, []), null,
            ReleaseNamespace, Release)).IsEmpty();
    }

    [Test]
    public async Task B11_WithoutAClassName_EveryIngressIsRefused()
    {
        var noClass = WorkloadTraefikBodyLimit.Resolve(Traefik(className: ""));
        var withReference = "    traefik.ingress.kubernetes.io/router.middlewares: " + Reference + "\n";

        await Assert.That(noClass).IsNotNull();
        await Assert.That(noClass!.IngressClass).IsNull();
        await Assert.That(Judge(Ingress(withReference, "nginx"), noClass)).IsNotEmpty();
        await Assert.That(Judge(Ingress(withReference), noClass)).IsNotEmpty();
    }

    [Test]
    public async Task B12_AMalformedActivatorSetting_KeepsTheBodyLimit()
    {
        // The activator is off with a malformed setting (its Ingresses are refused), so the Traefik class keeps its limit.
        var settings = WorkloadTraefikBodyLimit.Resolve(Traefik(activator: "Not A Service"));

        await Assert.That(settings).IsNotNull();
        await Assert.That(settings!.MaxRequestBodyBytes).IsEqualTo(25L * 1024 * 1024);
    }

    [Test]
    [Arguments("traefik.io/v1alpha1")]
    [Arguments("traefik.containo.us/v1alpha1")]
    public async Task B13_ATraefikObjectOtherThanAnIngressRoute_IsRefused(string apiVersion)
    {
        // Tyr T13: TLS passthrough on the workload's host is served as a TCP stream, where no HTTP middleware applies.
        var tcp = $"apiVersion: {apiVersion}\nkind: IngressRouteTCP\nmetadata:\n  name: app\nspec:\n  entryPoints:\n    - websecure\n" +
                  "  routes:\n    - match: HostSNI(`app.example.test`)\n      services:\n        - name: app\n          port: 443\n" +
                  "  tls:\n    passthrough: true\n";
        var udp = $"apiVersion: {apiVersion}\nkind: IngressRouteUDP\nmetadata:\n  name: app\nspec:\n  routes: []\n";
        var tlsOption = $"apiVersion: {apiVersion}\nkind: TLSOption\nmetadata:\n  name: app\nspec: {{}}\n";
        var transport = $"apiVersion: {apiVersion}\nkind: ServersTransport\nmetadata:\n  name: app\nspec: {{}}\n";
        var service = $"apiVersion: {apiVersion}\nkind: TraefikService\nmetadata:\n  name: app\nspec: {{}}\n";
        var middleware = $"apiVersion: {apiVersion}\nkind: Middleware\nmetadata:\n  name: strip\nspec: {{}}\n";
        var route = $"apiVersion: {apiVersion}\nkind: IngressRoute\nmetadata:\n  name: app\nspec:\n  routes:\n" +
                    "    - match: Host(`app.example.test`)\n      middlewares:\n        - name: " + Release + "-body-size\n";

        foreach (var manifest in new[] { tcp, udp, tlsOption, transport, service, middleware })
        {
            await Assert.That(Judge(manifest)).HasSingleItem();
        }

        await Assert.That(Judge(tcp)[0]).Contains("IngressRouteTCP/app");
        await Assert.That(Judge(route)).IsEmpty();
        // The same kinds of another API group are no Traefik objects.
        await Assert.That(Judge(tcp.Replace(apiVersion, "example.com/v1"))).IsEmpty();
        // Nothing of it under ingress-nginx.
        await Assert.That(WorkloadTraefikBodyLimit.Violations(new HelmRenderedRelease("1.0.0", tcp, []), null,
            ReleaseNamespace, Release)).IsEmpty();
    }

    [Test]
    public async Task B8_AHookIngressWithoutTheMiddleware_IsRefused()
    {
        var hook = new HelmRenderedHook("templates/hook.yaml",
            Ingress("    cert-manager.io/cluster-issuer: letsencrypt\n"), ["pre-install"]);

        await Assert.That(Judge(string.Empty, hooks: [hook])).HasSingleItem();
    }

    // ---- B1, B2: the layers, rendered by helm in the order the reconciler passes them ----

    private const string ChartValues = "ingress:\n  enabled: false\n  className: \"\"\n  annotations: {}\n";

    private const string ChartIngress =
        """
        {{- if .Values.ingress.enabled }}
        apiVersion: networking.k8s.io/v1
        kind: Ingress
        metadata:
          name: app
          annotations:
            {{- with .Values.ingress.annotations }}
            {{- toYaml . | nindent 4 }}
            {{- end }}
        spec:
          {{- with .Values.ingress.className }}
          ingressClassName: {{ . }}
          {{- end }}
          rules:
            - host: app.example.test
        {{- end }}
        """;

    private static async Task<string> RenderAsync(IngressDefaultsOptions ingress, string valuesYaml,
        params ValueOverrideDto[] overrides) =>
        (await TryRenderAsync(ingress, valuesYaml, overrides, requireSuccess: true))!;

    /// <summary>The rendered manifest, or <c>null</c> when helm itself refuses the render (the deploy then fails too).</summary>
    private static async Task<string?> TryRenderAsync(IngressDefaultsOptions ingress, string valuesYaml,
        ValueOverrideDto[] overrides, bool requireSuccess)
    {
        var invoker = new HelmProcessInvoker(NullLogger<HelmProcessInvoker>.Instance);
        try
        {
            var version = (await invoker.InvokeAsync(["version", "--short"], CancellationToken.None)).StdOut.Trim();
            if (!int.TryParse(version.TrimStart('v').Split('.')[0], out var major) || major < 3)
            {
                Skip.Test($"helm '{version}' is too old for this test.");
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            Skip.Test("No helm binary on PATH; these tests render a chart with helm.");
        }

        var dir = Directory.CreateTempSubdirectory("bodylimit-chart-").FullName;
        try
        {
            var chart = Path.Combine(dir, "chart");
            Directory.CreateDirectory(Path.Combine(chart, "templates"));
            await File.WriteAllTextAsync(Path.Combine(chart, "Chart.yaml"), "apiVersion: v2\nname: app\nversion: 1.0.0\n");
            await File.WriteAllTextAsync(Path.Combine(chart, "values.yaml"), ChartValues);
            await File.WriteAllTextAsync(Path.Combine(chart, "templates", "ingress.yaml"), ChartIngress);

            var options = new OperatorOptions { Ingress = ingress };
            var workload = new WorkloadDeployedDto
            {
                TenantId = "acme", WorkloadName = "app", ChartName = "app", IngressEnabled = true,
                Hostname = "app.example.test", ValuesYaml = valuesYaml, Values = overrides,
            };
            var files = new List<string>();
            async Task AddAsync(string name, string? content)
            {
                if (string.IsNullOrEmpty(content))
                {
                    return;
                }

                var file = Path.Combine(dir, name);
                await File.WriteAllTextAsync(file, content);
                files.Add(file);
            }

            await AddAsync("context.yaml", WorkloadContextValuesBuilder.Build(options, workload));
            await AddAsync("base.yaml", valuesYaml);
            await AddAsync("overrides.yaml", WorkloadOverrideYamlBuilder.Build(overrides, "app-operator-secret"));
            var chartDefaults = (await invoker.InvokeAsync(["show", "values", chart], CancellationToken.None)).StdOut;
            await AddAsync("bodylimit.yaml", WorkloadTraefikBodyLimit.PinnedValuesYaml(
                WorkloadTraefikBodyLimit.Resolve(ingress), ReleaseNamespace, Release, chartDefaults));

            var args = new List<string> { "template", Release, chart };
            foreach (var file in files)
            {
                args.Add("-f");
                args.Add(file);
            }

            var result = await invoker.InvokeAsync(args, CancellationToken.None);
            if (!requireSuccess && result.ExitCode != 0)
            {
                return null;
            }

            await Assert.That(result.ExitCode).IsEqualTo(0);
            return result.StdOut;
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task AWorkloadWithoutOwnValues_RendersTheMiddlewareReference()
    {
        var manifest = await RenderAsync(Traefik(annotationSize: "25m"), string.Empty);

        await Assert.That(manifest).Contains($"traefik.ingress.kubernetes.io/router.middlewares: {Reference}");
        await Assert.That(manifest).DoesNotContain("proxy-body-size");
        await Assert.That(Judge(manifest)).IsEmpty();
    }

    [Test]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: \"\"\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: octo-big-body@kubernetescrd\n")]
    [Arguments("ingress:\n  annotations:\n    traefik.ingress.kubernetes.io/router.middlewares: null\n")]
    public async Task B1_TheWorkloadsValuesYamlCannotDropTheMiddleware(string valuesYaml)
    {
        var manifest = await RenderAsync(Traefik(), valuesYaml);

        await Assert.That(manifest).Contains($"traefik.ingress.kubernetes.io/router.middlewares: {Reference}");
        await Assert.That(Judge(manifest)).IsEmpty();
    }

    /// <summary>
    ///     B2: a ValueOverride path is split at every dot, so it cannot name the annotation key; a flat key it can name
    ///     is another annotation. Either the pinned reference is rendered, or helm refuses the render (a map-valued
    ///     annotation), which fails the deploy too.
    /// </summary>
    [Test]
    [Arguments("ingress.annotations.traefik.ingress.kubernetes.io/router.middlewares", "")]
    [Arguments("ingress.annotations.traefik", "octo-big@kubernetescrd")]
    public async Task B2_AValueOverrideCannotDropTheMiddleware(string path, string value)
    {
        var manifest = await TryRenderAsync(Traefik(), string.Empty,
            [new ValueOverrideDto { Path = path, Value = value }], requireSuccess: false);

        if (manifest is not null)
        {
            await Assert.That(manifest).Contains($"traefik.ingress.kubernetes.io/router.middlewares: {Reference}");
            await Assert.That(Judge(manifest)).IsEmpty();
        }
    }

    [Test]
    public async Task Nginx_RendersTheClusterAnnotationsUnchanged()
    {
        var nginx = new IngressDefaultsOptions
        {
            ClassName = "nginx",
            Annotations = [new IngressAnnotationOption { Name = "nginx.ingress.kubernetes.io/proxy-body-size", Value = "25m" }],
        };
        var manifest = await RenderAsync(nginx, string.Empty);

        await Assert.That(manifest).Contains("nginx.ingress.kubernetes.io/proxy-body-size: 25m");
        await Assert.That(manifest).DoesNotContain("router.middlewares");
    }
}
