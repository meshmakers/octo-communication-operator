using System.Security.Cryptography;
using System.Text;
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
using NSubstitute;
using TUnit.Core;

namespace Meshmakers.Octo.Communication.Operator.Tests.E2E;

/// <summary>
///     The generic app chart <c>octo-mesh-app</c> (octo-helm-core) deployed through the real reconciler and the real helm
///     binary into a kind cluster, with a config file and secret values as the communication controller sends them for a
///     workload's <c>ConfigFile</c>:
///     <list type="bullet">
///         <item>the clear-text secret is in the release's operator Secret only: in no ConfigMap, no <c>helm get values</c>,
///         no manifest, no helm revision description, no pod annotation and no operator, helm runner or helm process log
///         line;</item>
///         <item>the pod receives the config file, the secret env variable, the secret file and a PVC (Recreate);</item>
///         <item>a changed config or secret value rolls the pod, an unchanged redeploy does not;</item>
///         <item>a config the validator refuses fails the pre-upgrade hook Job, so helm aborts before the Deployment
///         changes: the very same pod keeps running.</item>
///     </list>
///
///     <para>
///     <b>To run:</b>
///     <code>
///     OCTO_OPERATOR_E2E_KUBECONTEXT=kind-kind \
///       dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj \
///       -c DebugL --no-build --treenode-filter "/*/*/GenericAppChartKindE2ETests/*"
///     </code>
///     Needs helm 4 on PATH, the image <c>busybox:1.36</c> pullable by the cluster, and the chart: the folder in
///     <c>OCTO_OPERATOR_E2E_APP_CHART</c>, else <c>octo-helm-core/src/octo-mesh-app</c> found next to this repository.
///     Every precondition skips rather than passes when unmet.
///     </para>
/// </summary>
internal class GenericAppChartKindE2ETests
{
    private const string ContextVariable = "OCTO_OPERATOR_E2E_KUBECONTEXT";
    private const string ChartVariable = "OCTO_OPERATOR_E2E_APP_CHART";
    private const string Namespace = "octo-generic-app-e2e";
    private const string TenantId = "e2eappconfig";
    private const string DeploymentSiteRtId = "65d5c447b420da3fb1237e2e";
    private const string WorkloadRtId = "65d5c447b420da3fb1238e2e";
    private const string WorkloadName = "e2e-generic-app";
    private const string ChartName = "octo-mesh-app";
    private const string Image = "busybox";
    private const string ImageTag = "1.36";

    private const string ApiKey = "e2e-ApiKey-only-in-the-operator-secret-7f3a";
    private const string DbPassword = "e2e-DbPassword-only-in-the-operator-secret-91c2";

    private static string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);

    private sealed record Fixture(
        IKubernetes Client,
        WorkloadReconciler Reconciler,
        IHelmRunner Helm,
        HelmProcessInvoker Invoker,
        CapturingLogger<WorkloadReconciler> ReconcilerLog,
        CapturingLogger<HelmRunner> HelmLog,
        CapturingLogger<HelmProcessInvoker> InvokerLog);

    private static async Task<Fixture> ArrangeAsync()
    {
        var context = Environment.GetEnvironmentVariable(ContextVariable);
        if (string.IsNullOrWhiteSpace(context))
        {
            Skip.Test($"No Kubernetes cluster configured. Set {ContextVariable} to a kubectl context (e.g. kind-kind).");
        }

        var chartDirectory = FindChart();
        if (chartDirectory is null)
        {
            Skip.Test($"The octo-mesh-app chart was not found. Set {ChartVariable} to its folder.");
        }

        var invokerLog = new CapturingLogger<HelmProcessInvoker>();
        var invoker = new HelmProcessInvoker(invokerLog);
        await RequireHelm4Async(invoker);
        Environment.SetEnvironmentVariable("HELM_KUBECONTEXT", context);

        var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(currentContext: context);
        var client = new Kubernetes(config);
        var gateway = new DeploymentSiteKubernetesGateway(client);
        var options = new OperatorOptions { DeploymentSiteNamespace = Namespace };
        var helmLog = new CapturingLogger<HelmRunner>();
        var helm = new LocalChartHelmRunner(
            new HelmRunner(invoker, helmLog, Microsoft.Extensions.Options.Options.Create(options)),
            chartDirectory!);
        var reconcilerLog = new CapturingLogger<WorkloadReconciler>();
        var reconciler = new WorkloadReconciler(
            helm,
            gateway,
            Substitute.For<IWorkloadDiagnosticsCollector>(),
            new ServiceCollection().AddSingleton(Substitute.For<IOperatorHubInvoker>()).BuildServiceProvider(),
            Microsoft.Extensions.Options.Options.Create(options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(new WorkloadAllowListOptions()),
            reconcilerLog);

        await EnsureNamespaceAsync(client);
        await helm.UninstallAsync(Release, Namespace, CancellationToken.None);
        await WaitUntilAsync(async () => (await PodsAsync(client)).Count == 0, "leftover pods to disappear", 120);

        return new Fixture(client, reconciler, helm, invoker, reconcilerLog, helmLog, invokerLog);
    }

    private static string? FindChart()
    {
        var configured = Environment.GetEnvironmentVariable(ChartVariable);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return File.Exists(Path.Combine(configured, "Chart.yaml")) ? configured : null;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "octo-helm-core", "src", ChartName);
            if (File.Exists(Path.Combine(candidate, "Chart.yaml")))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task RequireHelm4Async(HelmProcessInvoker invoker)
    {
        string version;
        try
        {
            version = (await invoker.InvokeAsync(["version", "--short"], CancellationToken.None)).StdOut.Trim();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            Skip.Test("No helm binary on PATH; these tests need helm 4 or newer.");
            return;
        }

        var major = version.TrimStart('v').Split('.').FirstOrDefault();
        if (!int.TryParse(major, out var majorVersion) || majorVersion < 4)
        {
            Skip.Test($"helm '{version}' is older than 4.");
        }
    }

    /// <summary>
    ///     The deploy request as the communication controller builds it for a workload with a config file: the rendered
    ///     file as two non-secret overrides, the projected SECRET attributes as secret overrides. The app checks that it
    ///     received all three and stays up; with <paramref name="validate" /> an init container refuses a config without
    ///     <c>"valid": true</c>.
    /// </summary>
    private static WorkloadDeployedDto Dto(string config, string apiKey = ApiKey, bool validate = false) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://example.test/charts",
        ChartName = ChartName,
        ChartVersion = string.Empty,
        ValuesYaml =
            $$"""
            image:
              repository: {{Image}}
              tag: "{{ImageTag}}"
            command: ["sh", "-c", "test -n \"$API_KEY\" && test -s /etc/octo-app-secrets/db-password && grep -q site /etc/octo-app/settings.json && exec sleep 3600"]
            persistence:
              enabled: true
              size: 16Mi
              keep: false
            validator:
              enabled: {{(validate ? "true" : "false")}}
              image: {{Image}}:{{ImageTag}}
              command: ["sh", "-c", "grep -q '\"valid\": true' /etc/octo-app/settings.json"]
            podSecurityContext:
              fsGroup: 1000
            """,
        Values =
        [
            new ValueOverrideDto { Path = "configFile.name", Value = "settings.json" },
            new ValueOverrideDto { Path = "configFile.content", Value = config },
            new ValueOverrideDto { Path = "secretEnv.API_KEY", Value = apiKey, IsSecret = true },
            new ValueOverrideDto { Path = "secretFiles.db-password", Value = DbPassword, IsSecret = true },
        ],
    };

    private const string ConfigA = "{\"site\": \"A\", \"valid\": true}";
    private const string ConfigB = "{\"site\": \"B\", \"valid\": true}";
    private const string ConfigInvalid = "{\"site\": \"C\", \"valid\": false}";

    [Test]
    [NotInParallel(nameof(GenericAppChartKindE2ETests))]
    public async Task SecretValues_AreInTheOperatorSecretOnly_AndThePodGetsConfigSecretsAndVolume()
    {
        var fixture = await ArrangeAsync();
        try
        {
            // With the validator, so the hook resources (ConfigMap and Job) are part of the release. Abuse case 14:
            // the hook ConfigMap carries only the non-secret config; secret files reach the hook Job only from the
            // operator Secret. The ConfigMaps are also sampled while the hook runs, before helm deletes them.
            var client = fixture.Client;
            var seenWhileDeploying = new List<string>();
            using var sampling = new CancellationTokenSource();
            var sampler = Task.Run(async () =>
            {
                while (!sampling.IsCancellationRequested)
                {
                    seenWhileDeploying.Add(KubernetesJson.Serialize(
                        await client.CoreV1.ListNamespacedConfigMapAsync(Namespace)));
                    await Task.Delay(200);
                }
            });
            await fixture.Reconciler.DeployAsync(Dto(ConfigA, validate: true), CancellationToken.None);
            await sampling.CancelAsync();
            await sampler;

            var pod = (await ReadyPodsAsync(client)).Single();
            var configMaps = await client.CoreV1.ListNamespacedConfigMapAsync(Namespace);
            var operatorSecret = await client.CoreV1.ReadNamespacedSecretAsync(WorkloadReconciler.SecretName(Release),
                Namespace);
            var values = await HelmAsync(fixture, "get", "values", Release, "--namespace", Namespace, "--all", "-o", "yaml");
            var manifest = await HelmAsync(fixture, "get", "manifest", Release, "--namespace", Namespace);
            var hooks = await HelmAsync(fixture, "get", "hooks", Release, "--namespace", Namespace);
            var history = await HelmAsync(fixture, "history", Release, "--namespace", Namespace, "-o", "json");
            var deployment = (await client.AppsV1.ListNamespacedDeploymentAsync(Namespace)).Items.Single();
            var pvcs = await client.CoreV1.ListNamespacedPersistentVolumeClaimAsync(Namespace);

            var outsideTheSecret = string.Join("\n",
                KubernetesJson.Serialize(configMaps), values, manifest, hooks, history,
                string.Join("\n", seenWhileDeploying),
                KubernetesJson.Serialize(pod), KubernetesJson.Serialize(deployment), AllLogs(fixture));

            using var _ = Assert.Multiple();
            await Assert.That(outsideTheSecret).DoesNotContain(ApiKey);
            await Assert.That(outsideTheSecret).DoesNotContain(DbPassword);
            await Assert.That(outsideTheSecret).DoesNotContain(Sha256(ApiKey));
            await Assert.That(outsideTheSecret).DoesNotContain(Sha256(DbPassword));
            await Assert.That(Encoding.UTF8.GetString(operatorSecret.Data["secretEnv.API_KEY"])).IsEqualTo(ApiKey);
            await Assert.That(Encoding.UTF8.GetString(operatorSecret.Data["secretFiles.db-password"]))
                .IsEqualTo(DbPassword);
            await Assert.That(configMaps.Items.Any(c => c.Data?.Values.Contains(ConfigA) == true)).IsTrue();
            await Assert.That(pod.Metadata.Annotations["checksum/secrets"]).Matches("^[0-9a-f]{64}$");
            await Assert.That(deployment.Spec.Strategy.Type).IsEqualTo("Recreate");
            await Assert.That(pvcs.Items.Count).IsEqualTo(1);
            await Assert.That(history).Contains(WorkloadReconciler.DeployStampPrefix);
            // The hook ran and its ConfigMap was seen: the grep above covered it.
            await Assert.That(hooks).Contains("kind: ConfigMap");
            await Assert.That(hooks).Contains("kind: Job");
            await Assert.That(seenWhileDeploying.Any(c => c.Contains("-validate", StringComparison.Ordinal))).IsTrue();
        }
        finally
        {
            await CleanUpAsync(fixture);
        }
    }

    [Test]
    [NotInParallel(nameof(GenericAppChartKindE2ETests))]
    public async Task ChangedConfigOrSecret_RollsThePod_AnUnchangedRedeployDoesNot()
    {
        var fixture = await ArrangeAsync();
        try
        {
            var client = fixture.Client;
            await fixture.Reconciler.DeployAsync(Dto(ConfigA), CancellationToken.None);
            var first = (await ReadyPodsAsync(client)).Single();

            // Same values, other ValuesYaml text: a new revision, but the pod template is unchanged.
            await fixture.Reconciler.DeployAsync(
                Dto(ConfigA) with { ValuesYaml = Dto(ConfigA).ValuesYaml + "\n# unchanged\n" }, CancellationToken.None);
            var unchanged = (await ReadyPodsAsync(client)).Single();

            await fixture.Reconciler.DeployAsync(Dto(ConfigB), CancellationToken.None);
            var afterConfig = (await ReadyPodsAsync(client)).Single();

            await fixture.Reconciler.DeployAsync(Dto(ConfigB, apiKey: "rotated-" + ApiKey), CancellationToken.None);
            var afterSecret = (await ReadyPodsAsync(client)).Single();

            using var _ = Assert.Multiple();
            await Assert.That(unchanged.Metadata.Uid).IsEqualTo(first.Metadata.Uid);
            await Assert.That(afterConfig.Metadata.Uid).IsNotEqualTo(first.Metadata.Uid);
            await Assert.That(afterConfig.Metadata.Annotations["checksum/config"])
                .IsNotEqualTo(first.Metadata.Annotations["checksum/config"]);
            await Assert.That(afterConfig.Metadata.Annotations["checksum/secrets"])
                .IsEqualTo(first.Metadata.Annotations["checksum/secrets"]);
            await Assert.That(afterSecret.Metadata.Uid).IsNotEqualTo(afterConfig.Metadata.Uid);
            await Assert.That(afterSecret.Metadata.Annotations["checksum/secrets"])
                .IsNotEqualTo(afterConfig.Metadata.Annotations["checksum/secrets"]);
        }
        finally
        {
            await CleanUpAsync(fixture);
        }
    }

    [Test]
    [NotInParallel(nameof(GenericAppChartKindE2ETests))]
    public async Task ConfigTheValidatorRefuses_FailsTheRollout_AndThePreviousReleaseKeepsRunning()
    {
        var fixture = await ArrangeAsync();
        try
        {
            var client = fixture.Client;
            await fixture.Reconciler.DeployAsync(Dto(ConfigA, validate: true), CancellationToken.None);
            var running = (await ReadyPodsAsync(client)).Single();

            // The validator hook Job fails, so helm aborts the upgrade before the Deployment changes and rolls back.
            await Assert.That(async () =>
                    await fixture.Reconciler.DeployAsync(Dto(ConfigInvalid, validate: true), CancellationToken.None))
                .Throws<Exception>();

            var latest = await fixture.Helm.GetLatestReleaseRevisionAsync(Release, Namespace, CancellationToken.None);
            var configMaps = await client.CoreV1.ListNamespacedConfigMapAsync(Namespace);
            var hooks = await HelmAsync(fixture, "get", "hooks", Release, "--namespace", Namespace);
            var stillRunning = await ReadyPodsAsync(client);
            var jobs = await client.BatchV1.ListNamespacedJobAsync(Namespace);

            using var _ = Assert.Multiple();
            await Assert.That(latest!.Status).IsEqualTo("deployed");
            // The pre-upgrade hook Job refused the config before helm touched the Deployment: the very same pod still
            // runs, also with persistence (strategy Recreate), and the failed Job is kept for diagnosis.
            await Assert.That(stillRunning.Select(p => p.Metadata.Uid)).Contains(running.Metadata.Uid);
            await Assert.That(stillRunning.Single().Metadata.Annotations["checksum/config"])
                .IsEqualTo(running.Metadata.Annotations["checksum/config"]);
            await Assert.That(jobs.Items.Any(j => j.Metadata.Name.EndsWith("-validate", StringComparison.Ordinal) &&
                                                   j.Status?.Failed > 0)).IsTrue();
            await Assert.That(configMaps.Items.Any(c => c.Data?.Values.Contains(ConfigA) == true)).IsTrue();
            await Assert.That(configMaps.Items
                .Where(c => !c.Metadata.Name.EndsWith("-validate", StringComparison.Ordinal))
                .Any(c => c.Data?.Values.Contains(ConfigInvalid) == true)).IsFalse();
            // Abuse case 14: the hook resources left by the failed validation hold no clear-text secret.
            await Assert.That(KubernetesJson.Serialize(configMaps) + hooks + AllLogs(fixture)).DoesNotContain(ApiKey);
            await Assert.That(KubernetesJson.Serialize(configMaps) + hooks + AllLogs(fixture)).DoesNotContain(DbPassword);
        }
        finally
        {
            await CleanUpAsync(fixture);
        }
    }

    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    private static string AllLogs(Fixture fixture) => string.Join("\n",
        fixture.ReconcilerLog.TextsWithExceptions.Select(e => e.Text)
            .Concat(fixture.HelmLog.TextsWithExceptions.Select(e => e.Text))
            .Concat(fixture.InvokerLog.TextsWithExceptions.Select(e => e.Text)));

    private static async Task<string> HelmAsync(Fixture fixture, params string[] arguments) =>
        (await fixture.Invoker.InvokeAsync(arguments, CancellationToken.None)).StdOut;

    private static async Task<IReadOnlyList<V1Pod>> PodsAsync(IKubernetes client) =>
        (await client.CoreV1.ListNamespacedPodAsync(Namespace,
            labelSelector: $"app.kubernetes.io/instance={Release}")).Items.ToList();

    /// <summary>The pods of the release that are Ready and not terminating, once exactly the expected rollout settled.</summary>
    private static async Task<IReadOnlyList<V1Pod>> ReadyPodsAsync(IKubernetes client)
    {
        IReadOnlyList<V1Pod> ready = [];
        await WaitUntilAsync(async () =>
        {
            var pods = await PodsAsync(client);
            ready = pods.Where(p => p.Metadata.DeletionTimestamp is null &&
                                    p.Status?.Conditions?.Any(c => c.Type == "Ready" && c.Status == "True") == true)
                .ToList();
            return ready.Count > 0 && pods.All(p => ready.Contains(p) || p.Metadata.DeletionTimestamp is not null) &&
                   pods.Count(p => p.Metadata.DeletionTimestamp is null) == ready.Count;
        }, "the release's pods to be ready", 180);
        return ready;
    }

    private sealed class LocalChartHelmRunner(IHelmRunner inner, string chartDirectory) : IHelmRunner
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
            inner.UpgradeInstallAsync(release, Resolve(chart), string.Empty, @namespace, valuesFiles, setValues,
                description, cancellationToken, skipCrds);

        public Task<HelmRenderedRelease> UpgradeInstallDryRunAsync(string release, string chart, string version,
            string @namespace, IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues,
            CancellationToken cancellationToken) =>
            inner.UpgradeInstallDryRunAsync(release, Resolve(chart), string.Empty, @namespace, valuesFiles, setValues,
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
            chart.EndsWith($"/{ChartName}", StringComparison.Ordinal) ? chartDirectory : chart;
    }

    private static async Task EnsureNamespaceAsync(IKubernetes client)
    {
        try
        {
            await client.CoreV1.ReadNamespaceAsync(Namespace);
        }
        catch (HttpOperationException e) when (e.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            await client.CoreV1.CreateNamespaceAsync(new V1Namespace { Metadata = new V1ObjectMeta { Name = Namespace } });
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        throw new TimeoutException($"Timed out after {timeoutSeconds}s waiting for {what}.");
    }

    private static async Task CleanUpAsync(Fixture fixture)
    {
        await fixture.Helm.UninstallAsync(Release, Namespace, CancellationToken.None);
        foreach (var job in (await fixture.Client.BatchV1.ListNamespacedJobAsync(Namespace)).Items)
        {
            await fixture.Client.BatchV1.DeleteNamespacedJobAsync(job.Metadata.Name, Namespace,
                propagationPolicy: "Background");
        }

        foreach (var configMap in (await fixture.Client.CoreV1.ListNamespacedConfigMapAsync(Namespace)).Items
                 .Where(c => c.Metadata.Name.EndsWith("-validate", StringComparison.Ordinal)))
        {
            await fixture.Client.CoreV1.DeleteNamespacedConfigMapAsync(configMap.Metadata.Name, Namespace);
        }

        foreach (var secret in (await fixture.Client.CoreV1.ListNamespacedSecretAsync(Namespace)).Items
                 .Where(s => s.Metadata.Name.StartsWith(Release, StringComparison.Ordinal)))
        {
            await fixture.Client.CoreV1.DeleteNamespacedSecretAsync(secret.Metadata.Name, Namespace);
        }
    }
}
