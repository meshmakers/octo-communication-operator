using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
/// AB#10274 piece C: the operator's check of the rendered manifest, one test per abuse case of the invariant
/// (work item comment 6717152). The manifests are what <c>helm upgrade --dry-run=server -o json</c> reports; the
/// kind E2E test <c>WorkloadAllowListKindE2ETests</c> runs the same rules against real helm output.
/// </summary>
internal class WorkloadAllowListTests
{
    private const string Namespace = "octo";
    private const string Repository = "https://meshmakers.github.io/charts";
    private const string Chart = "voest-app";

    private static readonly WorkloadAllowListOptions Options = new()
    {
        HelmRepositories = [Repository],
        ImageRegistries = ["docker.io/meshmakers", "registry.example.test"],
    };

    private static readonly Dictionary<(string, string), bool?> Scopes = new()
    {
        [("v1", "Pod")] = true,
        [("v1", "ConfigMap")] = true,
        [("v1", "Secret")] = true,
        [("v1", "Service")] = true,
        [("v1", "Namespace")] = false,
        [("apps/v1", "Deployment")] = true,
        [("batch/v1", "CronJob")] = true,
        [("batch/v1", "Job")] = true,
        [("rbac.authorization.k8s.io/v1", "ClusterRole")] = false,
        [("rbac.authorization.k8s.io/v1", "ClusterRoleBinding")] = false,
        [("apiextensions.k8s.io/v1", "CustomResourceDefinition")] = false,
        [("admissionregistration.k8s.io/v1", "ValidatingWebhookConfiguration")] = false,
        [("admissionregistration.k8s.io/v1", "MutatingWebhookConfiguration")] = false,
    };

    private static Task<bool?> Discovery(string apiVersion, string kind, CancellationToken _) =>
        Task.FromResult(Scopes.TryGetValue((apiVersion, kind), out var namespaced) ? namespaced : null);

    private static Task<IReadOnlyList<WorkloadAllowListViolation>> CheckAsync(string manifest,
        IReadOnlyList<HelmRenderedHook>? hooks = null, WorkloadAllowListOptions? options = null,
        string chart = Chart) =>
        WorkloadAllowList.ManifestViolationsAsync(new HelmRenderedRelease("1.2.3", manifest, hooks ?? []),
            Namespace, Repository, chart, options ?? Options, Discovery, CancellationToken.None);

    private static string Deployment(string image, string containersKey = "containers") =>
        $$"""
          ---
          # Source: voest-app/templates/deployment.yaml
          apiVersion: apps/v1
          kind: Deployment
          metadata:
            name: app
          spec:
            template:
              spec:
                {{containersKey}}:
                  - name: c
                    image: "{{image}}"
          """;

    private static async Task AssertRefused(IReadOnlyList<WorkloadAllowListViolation> violations, string rule,
        string fragment)
    {
        await Assert.That(violations.Any(v => v.Rule == rule && v.Detail.Contains(fragment, StringComparison.Ordinal)))
            .IsTrue().Because(string.Join(" | ", violations));
    }

    [Test]
    public async Task AllowedManifest_HasNoViolation()
    {
        var violations = await CheckAsync(Deployment("docker.io/meshmakers/voest-app:1.2.3") +
                                          "\n---\napiVersion: v1\nkind: Service\nmetadata:\n  name: app\n  namespace: octo\n");

        await Assert.That(violations).IsEmpty();
    }

    /// <summary>Abuse case 1: the chart composes the image from its own values (registry + repository keys B does not know).</summary>
    [Test]
    public async Task ImageComposedByTheChart_IsRefused()
    {
        // Rendered by helm from `image: "{{ .Values.reg }}/{{ .Values.repo }}"` with reg=evil.io, repo=x.
        var violations = await CheckAsync(Deployment("evil.io/x:latest"));

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "'evil.io/x:latest'");
    }

    /// <summary>Abuse case 2.</summary>
    [Test]
    public async Task ForeignImageInInitContainers_IsRefused()
    {
        var violations = await CheckAsync(Deployment("evil.io/init:1", "initContainers"));

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "spec.template.spec.initContainers[0].image");
    }

    /// <summary>Abuse case 3.</summary>
    [Test]
    public async Task ForeignImageInEphemeralContainers_IsRefused()
    {
        const string pod = """
                           apiVersion: v1
                           kind: Pod
                           metadata:
                             name: p
                           spec:
                             containers:
                               - name: c
                                 image: docker.io/meshmakers/ok:1
                             ephemeralContainers:
                               - name: debug
                                 image: evil.io/debug:1
                           """;

        var violations = await CheckAsync(pod);

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "spec.ephemeralContainers[0].image");
        await Assert.That(violations.Count).IsEqualTo(1);
    }

    /// <summary>Abuse case 4a: a CronJob's job template.</summary>
    [Test]
    public async Task ForeignImageInCronJob_IsRefused()
    {
        const string cron = """
                            apiVersion: batch/v1
                            kind: CronJob
                            metadata:
                              name: cj
                            spec:
                              schedule: "* * * * *"
                              jobTemplate:
                                spec:
                                  template:
                                    spec:
                                      containers:
                                        - name: c
                                          image: evil.io/cron:1
                            """;

        var violations = await CheckAsync(cron);

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule,
            "spec.jobTemplate.spec.template.spec.containers[0].image");
    }

    /// <summary>Abuse case 4b: a pre-install hook runs before the release objects; it is checked like them.</summary>
    [Test]
    public async Task ForeignImageInPreInstallHook_IsRefused()
    {
        var hook = new HelmRenderedHook("voest-app/templates/hook.yaml",
            "apiVersion: batch/v1\nkind: Job\nmetadata:\n  name: h\nspec:\n  template:\n    spec:\n      containers:\n        - name: c\n          image: evil.io/hook:1\n",
            ["pre-install", "pre-upgrade"]);

        var violations = await CheckAsync(string.Empty, [hook]);

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "hook voest-app/templates/hook.yaml");
    }

    /// <summary>Abuse case 4c: a pure test hook runs only on <c>helm test</c>, which the operator never calls.</summary>
    [Test]
    public async Task TestOnlyHook_IsNotChecked_ButAHookWithATestAndAnInstallEventIs()
    {
        const string job = "apiVersion: v1\nkind: Pod\nmetadata:\n  name: t\nspec:\n  containers:\n    - name: c\n      image: busybox\n";

        var testOnly = await CheckAsync(string.Empty, [new HelmRenderedHook("t.yaml", job, ["test"])]);
        var mixed = await CheckAsync(string.Empty, [new HelmRenderedHook("t.yaml", job, ["test", "post-install"])]);
        var noEvents = await CheckAsync(string.Empty, [new HelmRenderedHook("t.yaml", job, [])]);

        await Assert.That(testOnly).IsEmpty();
        await AssertRefused(mixed, WorkloadAllowList.ImageRegistriesRule, "'busybox'");
        await AssertRefused(noEvents, WorkloadAllowList.ImageRegistriesRule, "'busybox'");
    }

    /// <summary>Abuse case 5: an image volume pulls an OCI image without being a container.</summary>
    [Test]
    public async Task ForeignImageVolume_IsRefused()
    {
        const string pod = """
                           apiVersion: v1
                           kind: Pod
                           metadata:
                             name: p
                           spec:
                             containers:
                               - name: c
                                 image: docker.io/meshmakers/ok:1
                             volumes:
                               - name: data
                                 image:
                                   reference: evil.io/data:1
                                   pullPolicy: IfNotPresent
                           """;

        var violations = await CheckAsync(pod);

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "spec.volumes[0].image.reference");
    }

    /// <summary>Abuse case 6: reference spellings, by Docker's own rules.</summary>
    [Test]
    [Arguments("busybox", "docker.io/library/busybox")]
    [Arguments("attacker/img:1", "docker.io/attacker/img")]
    [Arguments("Evil/x", "evil/x")]
    [Arguments("docker.io/meshmakers-evil/x:1", "docker.io/meshmakers-evil/x")]
    [Arguments("docker.io/meshmakers/../evil:1", null)]
    [Arguments("docker.io/MeshMakers/x", null)]
    [Arguments("https://docker.io/meshmakers/x", null)]
    [Arguments("docker.io/meshmakers/x:", null)]
    [Arguments("docker.io/meshmakers/x@sha256:zz", null)]
    public async Task ForeignOrUnparsableReference_IsRefused(string reference, string? normalized)
    {
        await Assert.That(WorkloadAllowList.NormalizeImageReference(reference)).IsEqualTo(normalized);

        var violations = await CheckAsync(Deployment(reference));

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, $"'{reference}'");
    }

    /// <summary>Abuse case 6, the accepted side: aliases, tags and digests of an allowed image.</summary>
    [Test]
    [Arguments("docker.io/meshmakers/voest-app")]
    [Arguments("meshmakers/voest-app:1.2.3")]
    [Arguments("index.docker.io/meshmakers/voest-app:1.2.3")]
    [Arguments("registry-1.docker.io/meshmakers/voest-app")]
    [Arguments("docker.io/meshmakers/voest-app@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [Arguments("docker.io/meshmakers/voest-app:1.2.3@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [Arguments("REGISTRY.example.test/team/app:1")]
    [Arguments("registry.example.test:443/team/app")]
    public async Task AllowedReferenceSpelling_IsAccepted(string reference)
    {
        var violations = await CheckAsync(Deployment(reference),
            options: new WorkloadAllowListOptions
            {
                ImageRegistries = ["docker.io/meshmakers", "registry.example.test", "registry.example.test:443"],
            });

        await Assert.That(violations).IsEmpty();
    }

    /// <summary>Abuse case 7: an explicit foreign namespace.</summary>
    [Test]
    public async Task ObjectInForeignNamespace_IsRefused()
    {
        const string manifest = """
                                apiVersion: v1
                                kind: Secret
                                metadata:
                                  name: s
                                  namespace: kube-system
                                ---
                                apiVersion: v1
                                kind: ConfigMap
                                metadata:
                                  name: same
                                  namespace: octo
                                ---
                                apiVersion: v1
                                kind: ConfigMap
                                metadata:
                                  name: none
                                """;

        var violations = await CheckAsync(manifest);

        await AssertRefused(violations, WorkloadAllowList.TargetNamespaceRule, "Secret/s");
        await AssertRefused(violations, WorkloadAllowList.TargetNamespaceRule, "'kube-system'");
        await Assert.That(violations.Count).IsEqualTo(1);
    }

    /// <summary>Abuse case 8: cluster-scoped objects for an unlisted chart.</summary>
    [Test]
    [Arguments("rbac.authorization.k8s.io/v1", "ClusterRole")]
    [Arguments("rbac.authorization.k8s.io/v1", "ClusterRoleBinding")]
    [Arguments("apiextensions.k8s.io/v1", "CustomResourceDefinition")]
    [Arguments("v1", "Namespace")]
    [Arguments("admissionregistration.k8s.io/v1", "ValidatingWebhookConfiguration")]
    [Arguments("admissionregistration.k8s.io/v1", "MutatingWebhookConfiguration")]
    public async Task ClusterScopedObject_OfAnUnlistedChart_IsRefused(string apiVersion, string kind)
    {
        var violations = await CheckAsync($"apiVersion: {apiVersion}\nkind: {kind}\nmetadata:\n  name: x\n");

        await AssertRefused(violations, WorkloadAllowList.ClusterScopedChartsRule, $"{kind}/x");
    }

    /// <summary>Abuse case 8, the listed side: a chart on ClusterScopedCharts may render them (same repository, exact chart).</summary>
    [Test]
    public async Task ClusterScopedObject_OfAListedChart_IsAccepted_OtherChartOfTheRepositoryIsNot()
    {
        var options = new WorkloadAllowListOptions
        {
            ImageRegistries = ["docker.io/meshmakers"],
            ClusterScopedCharts = [new WorkloadAllowListChartOptions { RepositoryUrl = Repository + "/", ChartName = Chart }],
        };
        const string manifest = "apiVersion: rbac.authorization.k8s.io/v1\nkind: ClusterRole\nmetadata:\n  name: x\n";

        var listed = await CheckAsync(manifest, options: options);
        var other = await CheckAsync(manifest, options: options, chart: "other-app");

        await Assert.That(listed).IsEmpty();
        await AssertRefused(other, WorkloadAllowList.ClusterScopedChartsRule, "chart 'other-app'");
    }

    /// <summary>Abuse case 8: a kind discovery does not know (or a failing discovery) counts as cluster-scoped.</summary>
    [Test]
    public async Task UnknownScope_CountsAsClusterScoped()
    {
        var unknown = await CheckAsync("apiVersion: evil.io/v1\nkind: Thing\nmetadata:\n  name: x\n");
        var failing = await WorkloadAllowList.ManifestViolationsAsync(
            new HelmRenderedRelease("1", "apiVersion: v1\nkind: Service\nmetadata:\n  name: s\n", []), Namespace,
            Repository, Chart, Options, (_, _, _) => throw new HttpRequestException("discovery down"),
            CancellationToken.None);

        await AssertRefused(unknown, WorkloadAllowList.ClusterScopedChartsRule, "cannot be determined");
        await AssertRefused(failing, WorkloadAllowList.ClusterScopedChartsRule, "cannot be determined");
    }

    /// <summary>Abuse case 9a: a List's items reach the API server one by one.</summary>
    [Test]
    public async Task ListItems_AreCheckedAsObjects()
    {
        const string list = """
                            apiVersion: v1
                            kind: List
                            items:
                              - apiVersion: v1
                                kind: Pod
                                metadata:
                                  name: p
                                spec:
                                  containers:
                                    - name: c
                                      image: evil.io/x:1
                              - apiVersion: v1
                                kind: ConfigMap
                                metadata:
                                  name: c
                                  namespace: other
                              - apiVersion: rbac.authorization.k8s.io/v1
                                kind: ClusterRole
                                metadata:
                                  name: r
                            """;

        var violations = await CheckAsync(list);

        await AssertRefused(violations, WorkloadAllowList.ImageRegistriesRule, "item of List");
        await AssertRefused(violations, WorkloadAllowList.TargetNamespaceRule, "ConfigMap/c");
        await AssertRefused(violations, WorkloadAllowList.ClusterScopedChartsRule, "ClusterRole/r");
    }

    /// <summary>
    /// Abuse case 9b: a merge key is applied by the Kubernetes decoder, not by YAMLDotNet, so it could hide an image
    /// or a namespace; explicit tags likewise.
    /// </summary>
    [Test]
    [Arguments("apiVersion: v1\nkind: Pod\nmetadata:\n  name: p\nspec:\n  containers:\n    - &c {name: c, image: docker.io/meshmakers/ok:1}\n    - <<: *c\n      name: d\n")]
    [Arguments("apiVersion: v1\nkind: Pod\nmetadata:\n  name: p\nspec:\n  containers:\n    - name: c\n      image: !custom evil.io/x\n")]
    public async Task MergeKeyOrExplicitTag_IsRefused(string manifest)
    {
        var violations = await CheckAsync(manifest);

        await AssertRefused(violations, WorkloadAllowList.RenderedManifestRule, "Pod/p");
    }

    /// <summary>Abuse case 9c: what cannot be read is not judged.</summary>
    [Test]
    [Arguments("apiVersion: v1\nkind: Pod\nkind: Pod\nmetadata: {name: p}\n", "cannot be read")]
    [Arguments("apiVersion: v1\nkind: [unclosed\n", "cannot be read")]
    [Arguments("- just\n- a list\n", "not a Kubernetes object")]
    [Arguments("metadata:\n  name: x\n", "no apiVersion or kind")]
    public async Task UnreadableManifest_IsRefused(string manifest, string fragment)
    {
        var violations = await CheckAsync(manifest);

        await AssertRefused(violations, WorkloadAllowList.RenderedManifestRule, fragment);
    }

    [Test]
    public async Task NoRenderedRelease_IsRefused()
    {
        var violations = await WorkloadAllowList.ManifestViolationsAsync(null, Namespace, Repository, Chart, Options,
            Discovery, CancellationToken.None);

        await AssertRefused(violations, WorkloadAllowList.RenderedManifestRule, "no rendered release");
    }

    [Test]
    public async Task ConfigMapData_IsNoImage()
    {
        var violations = await CheckAsync("apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: c\ndata:\n  image: evil.io/x\n");

        await Assert.That(violations).IsEmpty();
    }

    /// <summary>Abuse case 10: the repository rule, the same normalisation as the controller.</summary>
    [Test]
    [Arguments("https://meshmakers.github.io/charts", true)]
    [Arguments("HTTPS://Meshmakers.GitHub.io/charts/", true)]
    [Arguments("https://meshmakers.github.io:443/charts", true)]
    [Arguments("https://meshmakers.github.io.evil.com/charts", false)]
    [Arguments("https://meshmakers.github.io/charts-evil", false)]
    [Arguments("http://meshmakers.github.io/charts", false)]
    [Arguments("https://u:p@meshmakers.github.io/charts", false)]
    [Arguments("https://meshmakers.github.io/charts?x=1", false)]
    [Arguments("", false)]
    public async Task Repository_IsCheckedAfterNormalisation(string url, bool allowed)
    {
        var violations = WorkloadAllowList.RepositoryViolations(url, Options);

        await Assert.That(violations.Count == 0).IsEqualTo(allowed);
        if (!allowed)
        {
            await Assert.That(violations[0].Rule).IsEqualTo(WorkloadAllowList.HelmRepositoriesRule);
            await Assert.That(violations[0].Detail).DoesNotContain("u:p");
        }
    }

    /// <summary>Abuse case 12: Enforce with an empty list refuses everything of its kind.</summary>
    [Test]
    public async Task EmptyLists_RefuseEveryRepositoryAndImage()
    {
        var empty = new WorkloadAllowListOptions();

        await Assert.That(WorkloadAllowList.RepositoryViolations(Repository, empty).Count).IsEqualTo(1);
        await AssertRefused(await CheckAsync(Deployment("docker.io/meshmakers/x:1"), options: empty),
            WorkloadAllowList.ImageRegistriesRule, "docker.io/meshmakers/x:1");
    }
}
