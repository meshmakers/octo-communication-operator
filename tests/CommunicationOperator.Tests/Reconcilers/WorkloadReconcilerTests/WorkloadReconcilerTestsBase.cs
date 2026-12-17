using Meshmakers.Octo.Communication.Operator.Diagnostics;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

internal abstract class WorkloadReconcilerTestsBase
{
    protected const string TenantId = "acme";
    protected const string DeploymentSiteName = "default";
    protected const string DeploymentSiteRtId = "65d5c447b420da3fb12381a1";
    protected const string WorkloadName = "voest-app";
    protected const string WorkloadRtId = "65d5c447b420da3fb12381b1";
    protected const string DeploymentSiteNamespace = "octo";

    protected readonly IHelmRunner Helm;
    protected readonly IDeploymentSiteKubernetesGateway Gateway;
    protected readonly IWorkloadDiagnosticsCollector Diagnostics;
    protected readonly IOperatorHubInvoker Hub;
    protected readonly IServiceProvider ServiceProvider;
    protected readonly OperatorOptions Options;

    /// <summary>The operator's workload allow-list (AB#10274 piece C); Audit with empty lists unless a test sets it.</summary>
    protected readonly WorkloadAllowListOptions AllowList = new();
    protected readonly WorkloadReconciler Reconciler;

    protected static k8s.Models.V1Secret OperatorSecret(string workloadRtId = WorkloadRtId,
        string managedBy = "communication-operator", string tenantLabel = TenantId) => new()
    {
        Metadata = new k8s.Models.V1ObjectMeta
        {
            Labels = new Dictionary<string, string>
            {
                ["octo-mesh.meshmakers.io/tenant"] = tenantLabel,
                ["octo-mesh.meshmakers.io/workload-rt-id"] = workloadRtId,
                ["octo-mesh.meshmakers.io/managed-by"] = managedBy,
            },
        },
    };

    /// <summary>
    ///     The env entry of the MCP server allow-list as the adapter chart renders it from the operator's --set; a mesh
    ///     adapter release without it is refused (<see cref="WorkloadMcpServerAllowListProof" />).
    /// </summary>
    protected static string McpServerAllowListEnvironmentEntry(string renderedValue = "") =>
        $"            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
        $"              value: \"{renderedValue}\"\n";

    protected WorkloadReconcilerTestsBase()
    {
        Helm = Substitute.For<IHelmRunner>();
        Helm.PullAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => $"/pulled/{call.ArgAt<string>(0)}-{call.ArgAt<string>(1)}.tgz");
        Helm.ShowCrdsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(string.Empty);
        // Default: the dry run renders one container with the cluster's (empty) MCP server allow-list and no chart
        // version of its own, so the deploy installs the workload's version and every rendered-release proof passes.
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease(null,
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" + McpServerAllowListEnvironmentEntry(),
                []));
        Gateway = Substitute.For<IDeploymentSiteKubernetesGateway>();
        Gateway.ListSecretMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<k8s.Models.V1ObjectMeta>());
        Diagnostics = Substitute.For<IWorkloadDiagnosticsCollector>();
        // Default: collector returns nothing, so a HelmException from the
        // real install propagates verbatim without enrichment. Individual
        // tests override this to assert the enrichment path.
        Diagnostics.CollectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(string.Empty);
        // Default: the release owns no Deployments, i.e. a first install — no live replica count to
        // pin (AB#5350). Stated explicitly rather than relying on NSubstitute's default for a
        // collection-returning member, because every replicaCount assertion in this suite depends
        // on which of the pin's branches is taken.
        Gateway.GetDeploymentReplicasByInstanceAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(Array.Empty<int>());
        Hub = Substitute.For<IOperatorHubInvoker>();
        // Lazy hub resolution mirrors the production wiring (Program.cs uses
        // IServiceProvider to break the OperatorHubService<->WorkloadReconciler
        // singleton cycle). Tests don't exercise the cycle, so a thin
        // ServiceCollection is enough.
        ServiceProvider = new ServiceCollection()
            .AddSingleton(Hub)
            .BuildServiceProvider();
        Options = new OperatorOptions { DeploymentSiteNamespace = DeploymentSiteNamespace };
        Reconciler = new WorkloadReconciler(
            Helm,
            Gateway,
            Diagnostics,
            ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList),
            NullLogger<WorkloadReconciler>.Instance);
    }
}
