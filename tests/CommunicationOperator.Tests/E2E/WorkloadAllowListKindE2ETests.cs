using k8s;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Diagnostics;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.E2E;

/// <summary>
///     AB#10274 piece C — the operator's allow-list check of the rendered manifest, end to end: real
///     <see cref="WorkloadReconciler" />, real <see cref="HelmRunner" /> (helm 4, <c>--dry-run=server -o json</c>), real
///     API discovery for the scope, mode Enforce. The chart composes its image from its own values
///     (<c>{{ .Values.reg }}/{{ .Values.repo }}:{{ .Values.tag }}</c>) - exactly what the controller's check of the
///     values cannot see - and can render a ConfigMap into another namespace and a ClusterRole.
///
///     <para>
///     To run: <c>OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind dotnet run --project ... -- --treenode-filter
///     "/*/*/WorkloadAllowListKindE2ETests/*"</c>. Everything lives in <c>octo-allowlist-e2e</c>; a refused deploy
///     must leave no release and no workload secret behind.
///     </para>
/// </summary>
[NotInParallel(nameof(WorkloadAllowListKindE2ETests))]
internal class WorkloadAllowListKindE2ETests
{
    private const string EnvironmentVariable = "OCTO_OPERATOR_E2E_KUBECONTEXT";
    private const string Namespace = "octo-allowlist-e2e";
    private const string TenantId = "e2eallow";
    private const string DeploymentSiteRtId = "65d5c447b420da3fb1237a00";
    private const string ChartName = "ab10274-app";
    private const string Repository = "https://charts.e2e.test/apps";

    private sealed record Fixture(IKubernetes Client, WorkloadReconciler Reconciler, IHelmRunner Helm);

    private static async Task<Fixture?> ArrangeAsync()
    {
        var context = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(context))
        {
            Skip.Test($"No Kubernetes cluster configured. Set {EnvironmentVariable} (e.g. kind-kind).");
            return null;
        }

        Environment.SetEnvironmentVariable("HELM_KUBECONTEXT", context);
        var client = new Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: context));
        var options = new OperatorOptions { DeploymentSiteNamespace = Namespace };
        var helm = new LocalChartHelmRunner(
            new HelmRunner(new HelmProcessInvoker(NullLogger<HelmProcessInvoker>.Instance),
                NullLogger<HelmRunner>.Instance, Microsoft.Extensions.Options.Options.Create(options)),
            ChartName, WriteChart());
        var allowList = new WorkloadAllowListOptions
        {
            Mode = WorkloadAllowListMode.Enforce,
            HelmRepositories = [Repository],
            ImageRegistries = ["registry.k8s.io"],
        };
        var reconciler = new WorkloadReconciler(helm, new DeploymentSiteKubernetesGateway(client),
            Substitute.For<IWorkloadDiagnosticsCollector>(),
            new ServiceCollection().AddSingleton(Substitute.For<IOperatorHubInvoker>()).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(allowList), NullLogger<WorkloadReconciler>.Instance);

        await EnsureNamespaceAsync(client);
        return new Fixture(client, reconciler, helm);
    }

    private static WorkloadDeployedDto Dto(string rtId, string valuesYaml) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = rtId,
        WorkloadName = $"allowlist-{rtId[^2..]}",
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = Repository,
        ChartName = ChartName,
        ChartVersion = "0.1.0",
        ValuesYaml = valuesYaml,
        Values = [new ValueOverrideDto { Path = "token", Value = "e2e-secret", IsSecret = true }],
    };

    [Test]
    public async Task AllowedImage_Deploys()
    {
        var f = await ArrangeAsync();
        if (f == null)
        {
            return;
        }

        const string rtId = "65d5c447b420da3fb1237a01";
        var release = WorkloadReconciler.ReleaseName(TenantId, rtId);
        try
        {
            await f.Reconciler.DeployAsync(Dto(rtId, "replicaCount: 0\n"), CancellationToken.None);

            var revision = await f.Helm.GetLatestReleaseRevisionAsync(release, Namespace, CancellationToken.None);
            await Assert.That(revision?.IsDeployed).IsTrue();
        }
        finally
        {
            await f.Helm.UninstallAsync(release, Namespace, CancellationToken.None);
        }
    }

    /// <summary>Abuse case 1: the chart composes a foreign image from its own values.</summary>
    [Test]
    [Arguments("65d5c447b420da3fb1237a02", "reg: evil.io\nrepo: x\ntag: latest\n", WorkloadAllowList.ImageRegistriesRule, "evil.io/x:latest")]
    [Arguments("65d5c447b420da3fb1237a03", "foreignNamespace: kube-system\n", WorkloadAllowList.TargetNamespaceRule, "'kube-system'")]
    [Arguments("65d5c447b420da3fb1237a04", "clusterRole: true\n", WorkloadAllowList.ClusterScopedChartsRule, "ClusterRole/")]
    public async Task RenderedViolation_IsRefused_AndLeavesNothingBehind(string rtId, string valuesYaml, string rule,
        string fragment)
    {
        var f = await ArrangeAsync();
        if (f == null)
        {
            return;
        }

        var release = WorkloadReconciler.ReleaseName(TenantId, rtId);
        try
        {
            var ex = await Assert.That(async () =>
                    await f.Reconciler.DeployAsync(Dto(rtId, "replicaCount: 0\n" + valuesYaml), CancellationToken.None))
                .Throws<WorkloadAllowListException>();

            await Assert.That(ex!.Message).Contains(rule);
            await Assert.That(ex.Message).Contains(fragment);
            await Assert.That(await f.Helm.GetLatestReleaseRevisionAsync(release, Namespace, CancellationToken.None))
                .IsNull();
            await Assert.That(await SecretExistsAsync(f.Client, WorkloadReconciler.SecretName(release))).IsFalse();
        }
        finally
        {
            await f.Helm.UninstallAsync(release, Namespace, CancellationToken.None);
        }
    }

    private static string WriteChart()
    {
        var directory = Directory.CreateTempSubdirectory("octo-ab10274-chart-").FullName;
        Directory.CreateDirectory(Path.Combine(directory, "templates"));
        File.WriteAllText(Path.Combine(directory, "Chart.yaml"),
            $"apiVersion: v2\nname: {ChartName}\nversion: 0.1.0\ntype: application\n");
        File.WriteAllText(Path.Combine(directory, "values.yaml"),
            "replicaCount: 0\nreg: registry.k8s.io\nrepo: pause\ntag: \"3.10\"\nforeignNamespace: \"\"\nclusterRole: false\n");
        File.WriteAllText(Path.Combine(directory, "templates", "deployment.yaml"),
            """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: {{ .Release.Name }}
              labels:
                app.kubernetes.io/instance: {{ .Release.Name }}
            spec:
              replicas: {{ .Values.replicaCount }}
              selector:
                matchLabels:
                  app.kubernetes.io/instance: {{ .Release.Name }}
              template:
                metadata:
                  labels:
                    app.kubernetes.io/instance: {{ .Release.Name }}
                spec:
                  containers:
                    - name: app
                      image: "{{ .Values.reg }}/{{ .Values.repo }}:{{ .Values.tag }}"
            """);
        File.WriteAllText(Path.Combine(directory, "templates", "extras.yaml"),
            """
            {{- if .Values.foreignNamespace }}
            apiVersion: v1
            kind: ConfigMap
            metadata:
              name: {{ .Release.Name }}-elsewhere
              namespace: {{ .Values.foreignNamespace }}
            data:
              a: b
            {{- end }}
            {{- if .Values.clusterRole }}
            ---
            apiVersion: rbac.authorization.k8s.io/v1
            kind: ClusterRole
            metadata:
              name: {{ .Release.Name }}-everything
            rules:
              - apiGroups: ["*"]
                resources: ["*"]
                verbs: ["*"]
            {{- end }}
            """);
        return directory;
    }

    private static async Task<bool> SecretExistsAsync(IKubernetes client, string name)
    {
        try
        {
            await client.CoreV1.ReadNamespacedSecretAsync(name, Namespace);
            return true;
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    private static async Task EnsureNamespaceAsync(IKubernetes client)
    {
        try
        {
            await client.CoreV1.ReadNamespaceAsync(Namespace);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            try
            {
                await client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = Namespace } });
            }
            catch (HttpOperationException conflict) when (conflict.Response.StatusCode == System.Net.HttpStatusCode.Conflict)
            {
            }
        }
    }

    /// <summary>Points the reconciler's <c>{alias}/{chart}</c> at the chart written to disk; the repository step is a no-op.</summary>
    private sealed class LocalChartHelmRunner(IHelmRunner inner, string chartName, string chartDirectory) : IHelmRunner
    {
        public Task EnsureRepoAsync(string alias, string url, string? username, string? password,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<string> PullAsync(string chart, string version, string destinationDirectory,
            CancellationToken cancellationToken) => Task.FromResult(Resolve(chart));

        public Task<string> ShowCrdsAsync(string chartArchive, CancellationToken cancellationToken) =>
            inner.ShowCrdsAsync(chartArchive, cancellationToken);

        public Task<string> ShowValuesAsync(string chartArchive, CancellationToken cancellationToken) =>
            inner.ShowValuesAsync(chartArchive, cancellationToken);

        public Task UpgradeInstallAsync(string release, string chart, string version, string @namespace,
            IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues, string? description,
            CancellationToken cancellationToken, bool skipCrds = false) =>
            inner.UpgradeInstallAsync(release, Resolve(chart), version, @namespace, valuesFiles, setValues,
                description, cancellationToken, skipCrds);

        public Task<HelmRenderedRelease> UpgradeInstallDryRunAsync(string release, string chart, string version,
            string @namespace, IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues,
            CancellationToken cancellationToken) =>
            inner.UpgradeInstallDryRunAsync(release, Resolve(chart), version, @namespace, valuesFiles, setValues,
                cancellationToken);

        public Task UninstallAsync(string release, string @namespace, CancellationToken cancellationToken) =>
            inner.UninstallAsync(release, @namespace, cancellationToken);

        public Task<HelmReleaseRevision?> GetLatestReleaseRevisionAsync(string release, string @namespace,
            CancellationToken cancellationToken) =>
            inner.GetLatestReleaseRevisionAsync(release, @namespace, cancellationToken);

        public Task<string?> GetInstalledChartVersionAsync(string release, string chart, string @namespace,
            CancellationToken cancellationToken) =>
            inner.GetInstalledChartVersionAsync(release, chart, @namespace, cancellationToken);

        private string Resolve(string chart) =>
            chart.EndsWith($"/{chartName}", StringComparison.Ordinal) ? chartDirectory : chart;
    }
}
