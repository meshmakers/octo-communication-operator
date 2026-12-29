using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     AB#10485 invariant of the <c>octo-ondemand</c> class: such an Ingress carries only the activator default-backend
///     and the cluster's timeouts and body size, and no workload value changes its class, backend or annotations. The
///     abuse cases O1-O12 of the Feature: the layering cases render a small chart with the real helm binary in the order
///     the reconciler passes the files (context, ValuesYaml, ValueOverrides, the operator's pin); the others judge
///     rendered manifests directly.
/// </summary>
internal class WorkloadOnDemandIngressTests
{
    private const string Activator = "octo-mesh-communication-controller-services";

    private static readonly WorkloadOnDemandIngress.Settings Settings = new(Activator, "600", "600", "300m");

    private static OperatorOptions TraefikOptions(string? activator = Activator) => new()
    {
        Ingress = new IngressDefaultsOptions
        {
            ClassName = "traefik",
            Controller = "traefik",
            ClusterIssuer = "letsencrypt",
            OnDemand = new IngressOnDemandOptions { ActivatorService = activator },
        },
    };

    private const string ChartValues =
        """
        ingress:
          enabled: false
          className: ""
          annotations:
            nginx.ingress.kubernetes.io/proxy-buffer-size: "16k"
            nginx.ingress.kubernetes.io/proxy-body-size: 25m
          extraAnnotations: {}
          serviceName: app
        """;

    private const string ChartService =
        """
        apiVersion: v1
        kind: Service
        metadata:
          name: app
        spec:
          selector:
            app: app
          ports:
            - port: 80
        """;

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
            {{- with .Values.ingress.extraAnnotations }}
            {{- toYaml . | nindent 4 }}
            {{- end }}
        spec:
          {{- with .Values.ingress.className }}
          ingressClassName: {{ . }}
          {{- end }}
          rules:
            - host: app.example.test
              http:
                paths:
                  - path: /
                    pathType: Prefix
                    backend:
                      service:
                        name: {{ .Values.ingress.serviceName }}
                        port:
                          number: 80
        {{- end }}
        """;

    private static string OnDemandIngress(string annotationLines, string specLines = "",
        string className = WorkloadOnDemandIngress.ClassName) =>
        "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" +
        "    nginx.ingress.kubernetes.io/default-backend: " + Activator + "\n" +
        "    nginx.ingress.kubernetes.io/proxy-read-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-send-timeout: \"600\"\n" +
        "    nginx.ingress.kubernetes.io/proxy-body-size: 300m\n" + annotationLines +
        $"spec:\n  ingressClassName: {className}\n{specLines}" +
        "  rules:\n    - host: app.example.test\n      http:\n        paths:\n          - path: /\n" +
        "            pathType: Prefix\n            backend:\n              service:\n                name: app\n" +
        "                port:\n                  number: 80\n" + ReleaseService;

    /// <summary>The namespace helm installs the release into.</summary>
    private const string ReleaseNamespace = "octo";

    /// <summary>The Service of the release the Ingress routes its path to (O3), with a selector (O8).</summary>
    private const string ReleaseService =
        "---\napiVersion: v1\nkind: Service\nmetadata:\n  name: app\nspec:\n  selector:\n    app: app\n";

    private static IReadOnlyList<string> Judge(string manifest,
        WorkloadOnDemandIngress.Settings? settings = null) =>
        WorkloadOnDemandIngress.Violations(new HelmRenderedRelease("1.0.0", manifest, []), settings ?? Settings,
            ReleaseNamespace);

    // ---- settings ----

    [Test]
    public async Task Resolve_IsOff_UnderIngressNginx_AndWithoutAnActivator()
    {
        var nginx = new IngressDefaultsOptions
        {
            ClassName = "nginx", OnDemand = new IngressOnDemandOptions { ActivatorService = Activator },
        };

        await Assert.That(WorkloadOnDemandIngress.Resolve(nginx)).IsNull();
        await Assert.That(WorkloadOnDemandIngress.Resolve(TraefikOptions(activator: null).Ingress)).IsNull();
        await Assert.That(WorkloadOnDemandIngress.Resolve(TraefikOptions().Ingress)).IsEqualTo(Settings);
    }

    [Test]
    [Arguments("Bad_Name", "600", "600", "300m")]
    [Arguments(Activator, "0", "600", "300m")]
    [Arguments(Activator, "600", "60s", "300m")]
    [Arguments(Activator, "600", "600", "300 m")]
    [Arguments(Activator, "600", "600", "1t")]
    public async Task Resolve_IsOff_ForAMalformedSetting(string activator, string read, string send, string body)
    {
        var options = TraefikOptions(activator).Ingress;
        options.OnDemand.ProxyReadTimeout = read;
        options.OnDemand.ProxySendTimeout = send;
        options.OnDemand.ProxyBodySize = body;

        await Assert.That(WorkloadOnDemandIngress.Resolve(options)).IsNull();
        await Assert.That(WorkloadOnDemandIngress.Problem(options)).IsNotNull();
    }

    // ---- the pin ----

    [Test]
    public async Task PinnedValues_SetTheClassAndTheFourAnnotations_AndNullTheChartsOwnGuardedDefaults()
    {
        var pinned = WorkloadOnDemandIngress.PinnedValuesYaml(Settings,
            "ingress:\n  annotations:\n    nginx.ingress.kubernetes.io/proxy-buffer-size: 16k\n" +
            "    nginx.ingress.kubernetes.io/proxy-body-size: 25m\n    cert-manager.io/cluster-issuer: x\n" +
            "    traefik.ingress.kubernetes.io/router.middlewares: a@kubernetescrd\n");

        await Assert.That(pinned).IsEqualTo(
            "ingress:\n  className: \"octo-ondemand\"\n  annotations:\n" +
            $"    \"nginx.ingress.kubernetes.io/default-backend\": \"{Activator}\"\n" +
            "    \"nginx.ingress.kubernetes.io/proxy-read-timeout\": \"600\"\n" +
            "    \"nginx.ingress.kubernetes.io/proxy-send-timeout\": \"600\"\n" +
            "    \"nginx.ingress.kubernetes.io/proxy-body-size\": \"300m\"\n" +
            "    \"nginx.ingress.kubernetes.io/proxy-buffer-size\": null\n" +
            "    \"traefik.ingress.kubernetes.io/router.middlewares\": null\n");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("image:\n  tag: 1\n")]
    [Arguments("not: [valid")]
    public async Task PinnedValues_AreNotPassed_ToAChartWithoutAnIngressSection(string? chartValues)
    {
        await Assert.That(WorkloadOnDemandIngress.PinnedValuesYaml(Settings, chartValues)).IsNull();
        await Assert.That(WorkloadOnDemandIngress.PinnedValuesYaml(null, ChartValues)).IsNull();
    }

    // ---- O1-O5: the layers, rendered by helm ----

    private static async Task<string> RenderAsync(OperatorOptions options, string valuesYaml,
        params ValueOverrideDto[] overrides) =>
        (await TryRenderAsync(options, valuesYaml, overrides))!;

    /// <summary>The rendered manifest, or <c>null</c> when helm itself refuses the render (the deploy then fails too).</summary>
    private static async Task<string?> TryRenderAsync(OperatorOptions options, string valuesYaml,
        ValueOverrideDto[] overrides, bool requireSuccess = true)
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

        var dir = Directory.CreateTempSubdirectory("ondemand-chart-").FullName;
        try
        {
            var chart = Path.Combine(dir, "chart");
            Directory.CreateDirectory(Path.Combine(chart, "templates"));
            await File.WriteAllTextAsync(Path.Combine(chart, "Chart.yaml"), "apiVersion: v2\nname: app\nversion: 1.0.0\n");
            await File.WriteAllTextAsync(Path.Combine(chart, "values.yaml"), ChartValues);
            await File.WriteAllTextAsync(Path.Combine(chart, "templates", "ingress.yaml"), ChartIngress);
            await File.WriteAllTextAsync(Path.Combine(chart, "templates", "service.yaml"), ChartService);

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
            await AddAsync("ondemand.yaml",
                WorkloadOnDemandIngress.PinnedValuesYaml(WorkloadOnDemandIngress.Resolve(options.Ingress), chartDefaults));

            var args = new List<string> { "template", "app", chart };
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

    private static async Task<IReadOnlyList<string>> RenderAndJudgeAsync(string valuesYaml,
        params ValueOverrideDto[] overrides)
    {
        var options = TraefikOptions();
        var manifest = await TryRenderAsync(options, valuesYaml, overrides, requireSuccess: false);
        if (manifest is null)
        {
            // e.g. a nested map or a secret reference as an annotation value: helm 4 refuses the manifest itself.
            return ["helm refused the render"];
        }

        return WorkloadOnDemandIngress.Violations(new HelmRenderedRelease("1.0.0", manifest, []),
            WorkloadOnDemandIngress.Resolve(options.Ingress), ReleaseNamespace);
    }

    private static ValueOverrideDto Override(string path, string value, bool isSecret = false) =>
        new() { Path = path, Value = value, IsSecret = isSecret };

    [Test]
    public async Task AWorkloadWithoutOwnIngressValues_RendersThePinnedIngress()
    {
        var options = TraefikOptions();
        var manifest = await RenderAsync(options, string.Empty);

        await Assert.That(manifest).Contains("ingressClassName: octo-ondemand");
        await Assert.That(manifest).Contains($"nginx.ingress.kubernetes.io/default-backend: {Activator}");
        await Assert.That(manifest).DoesNotContain("proxy-buffer-size");
        await Assert.That(manifest).Contains("cert-manager.io/cluster-issuer: letsencrypt");
        await Assert.That(Judge(manifest)).IsEmpty();
    }

    /// <summary>O1, O3, O4: the class, the default-backend and the limits a ValuesYaml sets are replaced.</summary>
    [Test]
    [Arguments("traefik")]
    [Arguments("nginx")]
    [Arguments("other")]
    public async Task O1_O3_O4_ValuesYaml_CannotChangeClassBackendOrLimits(string tenantClass)
    {
        var options = TraefikOptions();
        var manifest = await RenderAsync(options,
            $"ingress:\n  className: {tenantClass}\n  annotations:\n" +
            "    nginx.ingress.kubernetes.io/default-backend: victim-service\n" +
            "    nginx.ingress.kubernetes.io/proxy-read-timeout: \"99999\"\n" +
            "    nginx.ingress.kubernetes.io/proxy-body-size: 100g\n" +
            "    nginx.ingress.kubernetes.io/proxy-buffer-size: 64k\n");

        await Assert.That(manifest).Contains("ingressClassName: octo-ondemand");
        await Assert.That(manifest).DoesNotContain("victim-service");
        await Assert.That(manifest).DoesNotContain("99999");
        await Assert.That(manifest).DoesNotContain("100g");
        // A guarded key the chart itself sets by default is nulled by the pin, so helm deletes it, also when the workload
        // set it too.
        await Assert.That(manifest).DoesNotContain("proxy-buffer-size");
        await Assert.That(Judge(manifest)).IsEmpty();
    }

    /// <summary>O2, O3, O4: the same through ValueOverride paths.</summary>
    [Test]
    public async Task O2_O3_O4_Overrides_CannotChangeClassBackendOrLimits()
    {
        var options = TraefikOptions();
        var manifest = await RenderAsync(options, string.Empty,
            Override("ingress.className", "traefik"),
            Override("ingress.annotations", "nginx.ingress.kubernetes.io/default-backend: victim-service"));

        await Assert.That(manifest).Contains("ingressClassName: octo-ondemand");
        // A dotted override path cannot name an annotation key with dots; the whole-map override is a string, which
        // helm replaces by the operator's map.
        await Assert.That(manifest).DoesNotContain("victim-service");
        await Assert.That(Judge(manifest)).IsEmpty();
    }

    /// <summary>O5: activator-relevant annotations a workload adds refuse the deploy, the value is never quoted.</summary>
    [Test]
    [Arguments("nginx.ingress.kubernetes.io/auth-url", "http://sink.example.test/probe")]
    [Arguments("nginx.ingress.kubernetes.io/server-alias", "victim.example.test")]
    [Arguments("nginx.ingress.kubernetes.io/configuration-snippet", "proxy_set_header X-Injected evil;")]
    [Arguments("nginx.ingress.kubernetes.io/custom-http-errors", "404")]
    [Arguments("Nginx.Ingress.Kubernetes.IO/auth-url", "http://sink.example.test/probe")]
    [Arguments("nginx.ingress.kubernetes.io/proxy-buffering", "off")]
    public async Task O5_AnAddedNginxAnnotation_InValuesYaml_IsRefused(string key, string value)
    {
        var violations = await RenderAndJudgeAsync($"ingress:\n  annotations:\n    {key}: \"{value}\"\n");

        await Assert.That(violations.Count).IsGreaterThanOrEqualTo(1);
        await Assert.That(string.Join(";", violations)).DoesNotContain(value);
    }

    [Test]
    public async Task O5_AnAddedAnnotation_ThroughAnOverridePathOrASecretOverride_IsRefused()
    {
        var plain = await RenderAndJudgeAsync(string.Empty,
            Override("ingress.annotations.nginx.ingress.kubernetes.io/auth-url", "http://sink.example.test/probe"));
        var secret = await RenderAndJudgeAsync(string.Empty,
            Override("ingress.annotations.server-alias", "victim.example.test", isSecret: true));

        await Assert.That(plain).IsNotEmpty();
        await Assert.That(secret).IsNotEmpty();
        await Assert.That(string.Join(";", plain.Concat(secret))).DoesNotContain("sink.example.test");
        await Assert.That(string.Join(";", plain.Concat(secret))).DoesNotContain("victim.example.test");
    }

    /// <summary>O8: an annotation the chart renders from a key outside ingress.annotations is judged as well.</summary>
    [Test]
    public async Task O8_AnAnnotationFromAnotherChartKey_IsRefused()
    {
        var violations = await RenderAndJudgeAsync(
            "ingress:\n  extraAnnotations:\n    nginx.ingress.kubernetes.io/auth-url: http://sink.example.test/probe\n");

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("nginx.ingress.kubernetes.io/auth-url");
    }

    // ---- O6-O11: rendered manifests ----

    [Test]
    public async Task ThePinnedIngress_IsAccepted()
    {
        await Assert.That(Judge(OnDemandIngress("    cert-manager.io/cluster-issuer: letsencrypt\n"))).IsEmpty();
    }

    /// <summary>O6: the legacy class annotation naming octo-ondemand.</summary>
    [Test]
    [Arguments("octo-ondemand")]
    [Arguments(" Octo-OnDemand ")]
    public async Task O6_TheLegacyClassAnnotation_IsRefused(string value)
    {
        var onDemand = Judge(OnDemandIngress($"    kubernetes.io/ingress.class: \"{value}\"\n"));
        var legacyOnly = Judge(
            "apiVersion: networking.k8s.io/v1\nkind: Ingress\nmetadata:\n  name: app\n  annotations:\n" +
            $"    kubernetes.io/ingress.class: \"{value}\"\nspec: {{}}\n");

        await Assert.That(onDemand).IsNotEmpty();
        await Assert.That(legacyOnly).IsNotEmpty();
    }

    /// <summary>O7: a Traefik annotation on an octo-ondemand Ingress.</summary>
    [Test]
    public async Task O7_ATraefikAnnotation_IsRefused()
    {
        var violations = Judge(OnDemandIngress("    traefik.ingress.kubernetes.io/router.middlewares: a@kubernetescrd\n"));

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("traefik.ingress.kubernetes.io/router.middlewares");
    }

    /// <summary>O5 (rendered form): an annotation value that is no text, as a dotted override path or a secret makes it.</summary>
    [Test]
    public async Task O5_AnAnnotationValueThatIsNoText_IsRefused()
    {
        var violations = Judge(OnDemandIngress(
            "    server-alias:\n      valueFrom:\n        secretKeyRef:\n          name: s\n          key: k\n"));

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("no text");
    }

    /// <summary>O9: a pinned annotation missing or with another value.</summary>
    [Test]
    public async Task O9_AMissingOrChangedPinnedAnnotation_IsRefused()
    {
        var changed = Judge(OnDemandIngress(string.Empty).Replace(Activator + "\n", "victim-service\n"));
        var missing = Judge(OnDemandIngress(string.Empty)
            .Replace("    nginx.ingress.kubernetes.io/proxy-send-timeout: \"600\"\n", string.Empty));
        var otherSettings = Judge(OnDemandIngress(string.Empty), Settings with { BodySize = "10m" });

        await Assert.That(changed).HasSingleItem();
        await Assert.That(changed[0]).DoesNotContain("victim-service");
        await Assert.That(missing).HasSingleItem();
        await Assert.That(missing[0]).Contains("proxy-send-timeout");
        await Assert.That(otherSettings).HasSingleItem();
    }

    /// <summary>O10: spec.defaultBackend or a resource backend.</summary>
    [Test]
    public async Task O10_ADefaultBackendOrAResourceBackend_IsRefused()
    {
        var defaultBackend = Judge(OnDemandIngress(string.Empty,
            "  defaultBackend:\n    service:\n      name: victim\n      port:\n        number: 80\n"));
        var resource = Judge(OnDemandIngress(string.Empty,
            "  defaultBackend:\n    resource:\n      apiGroup: example.test\n      kind: Bucket\n      name: b\n"));

        await Assert.That(defaultBackend).HasSingleItem();
        await Assert.That(resource.Count).IsEqualTo(2);
    }

    /// <summary>O11: no octo-ondemand Ingress without the cluster's activator settings.</summary>
    [Test]
    public async Task O11_AnOnDemandIngress_WithoutTheClustersSettings_IsRefused()
    {
        var violations = WorkloadOnDemandIngress.Violations(
            new HelmRenderedRelease("1.0.0", OnDemandIngress(string.Empty), []), null, ReleaseNamespace);

        await Assert.That(violations).HasSingleItem();
    }

    /// <summary>O13: an IngressClass of the activator, by name or by controller, is never a workload's.</summary>
    [Test]
    [Arguments("octo-ondemand", "example.test/other")]
    [Arguments("evil", "meshmakers.io/octo-ondemand")]
    public async Task O13_AnActivatorIngressClass_IsRefused(string name, string controller)
    {
        var violations = Judge(
            $"apiVersion: networking.k8s.io/v1\nkind: IngressClass\nmetadata:\n  name: {name}\nspec:\n  controller: {controller}\n");

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    public async Task AnIngressOfAnotherClass_IsNotJudged()
    {
        var traefik = OnDemandIngress("    nginx.ingress.kubernetes.io/auth-url: http://x\n", className: "traefik");

        await Assert.That(Judge(traefik)).IsEmpty();
        await Assert.That(WorkloadOnDemandIngress.Violations(new HelmRenderedRelease("1.0.0", traefik, []), null,
                ReleaseNamespace))
            .IsEmpty();
    }

    [Test]
    public async Task AnIngressInAHookOrAList_IsJudged()
    {
        var item = OnDemandIngress("    nginx.ingress.kubernetes.io/auth-url: http://x\n").Replace(ReleaseService, string.Empty)
            .Replace("\n", "\n    ");
        var list = "apiVersion: v1\nkind: List\nitems:\n  - " + item.TrimEnd() + "\n" + ReleaseService;
        var hook = new HelmRenderedRelease("1.0.0", ReleaseService.TrimStart('-', '\n'),
            [new HelmRenderedHook("templates/hook.yaml",
                OnDemandIngress("    nginx.ingress.kubernetes.io/auth-url: x\n").Replace(ReleaseService, string.Empty),
                ["pre-install"])]);

        await Assert.That(Judge(list)).HasSingleItem();
        await Assert.That(WorkloadOnDemandIngress.Violations(hook, Settings, ReleaseNamespace)).HasSingleItem();
    }

    /// <summary>O12: on ingress-nginx nothing is pinned and the fingerprint keeps its value.</summary>
    [Test]
    public async Task O12_IngressNginx_PinsNothing_AndKeepsTheFingerprint()
    {
        var nginx = new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions
            {
                ClassName = "nginx", OnDemand = new IngressOnDemandOptions { ActivatorService = Activator },
            },
        };
        var plain = new OperatorOptions { Ingress = new IngressDefaultsOptions { ClassName = "nginx" } };
        var workload = new WorkloadDeployedDto { TenantId = "acme", WorkloadName = "app", ChartName = "app" };

        await Assert.That(WorkloadOnDemandIngress.PinnedValuesYaml(WorkloadOnDemandIngress.Resolve(nginx.Ingress),
            ChartValues)).IsNull();
        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(workload, nginx, null))
            .IsEqualTo(WorkloadReconciler.DesiredStateFingerprint(workload, plain, null));
        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(workload, TraefikOptions(), null))
            .IsNotEqualTo(WorkloadReconciler.DesiredStateFingerprint(workload,
                TraefikOptions(activator: null), null));
    }

    // ---- O3 (Tyr F1): path backends name only Services of the same release ----

    private static string PathBackend(string serviceName) =>
        "            backend:\n              service:\n                name: " + serviceName + "\n" +
        "                port:\n                  number: 80\n";

    /// <summary>The pinned Ingress with its one path routed to <paramref name="serviceName" /> instead of app.</summary>
    private static string RoutedTo(string serviceName) =>
        OnDemandIngress(string.Empty).Replace(PathBackend("app"), PathBackend(serviceName));

    /// <summary>
    ///     O3: a path backend naming the activator Service, a communication controller Service or a Service of another
    ///     release is refused; the default-backend annotation names the activator in every case, so the refusal comes from
    ///     the path. The Service name is not quoted.
    /// </summary>
    [Test]
    [Arguments(Activator)]
    [Arguments("octo-mesh-communication-controller")]
    [Arguments("octo-mesh-communication-controller-services-grpc")]
    [Arguments("other-release-app")]
    public async Task O3_APathBackendToAServiceOutsideTheRelease_IsRefused(string serviceName)
    {
        var violations = Judge(RoutedTo(serviceName));

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("routes a path to");
        await Assert.That(violations[0]).DoesNotContain(serviceName);
    }

    /// <summary>O3: the activator Service stays refused as a path backend even when the release renders one of that name.</summary>
    [Test]
    public async Task O3_APathBackendToTheActivator_IsRefused_AlsoWhenTheReleaseRendersAServiceOfThatName()
    {
        var manifest = RoutedTo(Activator) + ReleaseService.Replace("name: app", "name: " + Activator);

        var violations = Judge(manifest);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("activator Service");
    }

    /// <summary>O3: one foreign path among several is enough, in any rule; the release's own paths pass.</summary>
    [Test]
    public async Task O3_AForeignPathInASecondRule_IsRefused_AndTheOwnPathsPass()
    {
        var secondRule = "    - host: other.example.test\n      http:\n        paths:\n          - path: /\n" +
                         "            pathType: Prefix\n" + PathBackend("other-release-app") +
                         "          - path: /own\n            pathType: Prefix\n" + PathBackend("app");
        var manifest = OnDemandIngress(string.Empty).Replace(ReleaseService, secondRule + ReleaseService);

        await Assert.That(Judge(manifest)).HasSingleItem();
        await Assert.That(Judge(OnDemandIngress(string.Empty))).IsEmpty();
    }

    /// <summary>O3: a Service only a hook renders, or one in another namespace than the Ingress, does not count.</summary>
    [Test]
    public async Task O3_AServiceOnlyInAHook_OrInAnotherNamespace_DoesNotCount()
    {
        var ingress = OnDemandIngress(string.Empty).Replace(ReleaseService, string.Empty);
        var hookService = new HelmRenderedRelease("1.0.0", ingress,
            [new HelmRenderedHook("templates/svc.yaml", ReleaseService.TrimStart('-', '\n'), ["pre-install"])]);
        var otherNamespace = OnDemandIngress(string.Empty)
            .Replace("  name: app\n  annotations:", "  name: app\n  namespace: octo\n  annotations:")
            .Replace(ReleaseService, ReleaseService.Replace("  name: app\n", "  name: app\n  namespace: platform\n"));
        var sameNamespace = otherNamespace.Replace("namespace: platform", "namespace: octo");

        // The path names no manifest Service, and the hook Service itself is refused (Kassandra round 1, O8).
        await Assert.That(WorkloadOnDemandIngress.Violations(hookService, Settings, ReleaseNamespace).Count)
            .IsEqualTo(2);
        await Assert.That(Judge(otherNamespace)).HasSingleItem();
        await Assert.That(Judge(sameNamespace)).IsEmpty();
    }

    /// <summary>
    ///     O3: a path whose backend names no Service (the networking/v1beta1 serviceName form, no backend, a resource
    ///     backend) and rules that are no list are refused, fail closed. A host-only rule (served by the pinned
    ///     default-backend) passes.
    /// </summary>
    [Test]
    public async Task O3_APathWithoutAServiceName_OrAMalformedRuleList_IsRefused()
    {
        var v1beta1 = OnDemandIngress(string.Empty).Replace(PathBackend("app"),
            "            backend:\n              serviceName: other-release-app\n              servicePort: 80\n");
        var noBackend = OnDemandIngress(string.Empty).Replace(PathBackend("app"), string.Empty);
        var resource = OnDemandIngress(string.Empty).Replace(PathBackend("app"),
            "            backend:\n              resource:\n                apiGroup: example.test\n" +
            "                kind: Bucket\n                name: b\n");
        var rulesNoList = OnDemandIngress(string.Empty)
            .Replace("  rules:\n    - host: app.example.test\n", "  rules:\n    first:\n      host: app.example.test\n");
        var hostOnly = OnDemandIngress(string.Empty).Replace(ReleaseService,
            "    - host: other.example.test\n" + ReleaseService);

        await Assert.That(Judge(v1beta1)).HasSingleItem();
        await Assert.That(Judge(noBackend)).HasSingleItem();
        // The resource backend and the missing Service name.
        await Assert.That(Judge(resource).Count).IsEqualTo(2);
        await Assert.That(Judge(rulesNoList)).HasSingleItem();
        await Assert.That(Judge(hostOnly)).IsEmpty();
    }

    /// <summary>
    ///     O3 on the real render: a workload value (ValuesYaml or ValueOverride) that routes the chart's path to the
    ///     activator or to another release's Service is refused, although the pinned default-backend annotation stays the
    ///     activator.
    /// </summary>
    [Test]
    [Arguments(Activator)]
    [Arguments("other-release-app")]
    public async Task O3_AWorkloadValueRoutingThePathElsewhere_IsRefused_OnTheRealRender(string serviceName)
    {
        var valuesYaml = await RenderAndJudgeAsync($"ingress:\n  serviceName: {serviceName}\n");
        var overridden = await RenderAndJudgeAsync(string.Empty, Override("ingress.serviceName", serviceName));

        await Assert.That(valuesYaml).HasSingleItem();
        await Assert.That(overridden).HasSingleItem();
        await Assert.That(valuesYaml[0]).Contains("routes a path to");
    }
}
