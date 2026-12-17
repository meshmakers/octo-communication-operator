using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     An agent host workload goes through the same deploy path as an adapter or application: tenant namespace,
///     chart-version keep on a reconciliation, replica pin, stale Helm lock recovery. Its host client reaches the pod
///     only through the per-release Secret, never as a plain value in a values file, and the operator adds none of
///     the cluster's credentials. A kind this operator does not know is never deployed.
/// </summary>
internal class AgentHostWorkloadDeployTests : WorkloadReconcilerTestsBase
{
    private const string ChartName = "octo-mesh-agent-host";
    private const string HostClientSecret = "host-client-secret-value";

    private string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);

    public AgentHostWorkloadDeployTests()
    {
        // The dry run renders a Deployment that reads only the release's own Secret (AB#11118 Secret reference check).
        RenderWith(SecretKeyRefManifest(WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId))));
    }

    private void RenderWith(string manifest, IReadOnlyList<HelmRenderedHook>? hooks = null) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease(null, manifest, hooks ?? []));

    private static string SecretKeyRefManifest(string secret) => $$"""
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: agent-host
        spec:
          template:
            spec:
              containers:
                - name: host
                  image: registry/agent-host:1
                  env:
                    - name: HOST_CLIENT_SECRET
                      valueFrom:
                        secretKeyRef:
                          name: {{secret}}
                          key: secrets.hostClientSecret
        """;

    private static string PodSpecManifest(string podSpec) => $"""
        apiVersion: apps/v1
        kind: Deployment
        metadata:
          name: agent-host
        spec:
          template:
            spec:
        {podSpec}
        """;

    /// <summary>The four reference forms, each naming another release's Secret in the same namespace.</summary>
    public static IEnumerable<Func<string>> ForeignSecretReferences()
    {
        yield return () => SecretKeyRefManifest("other-release-octo-secrets");
        yield return () => PodSpecManifest("""
                  containers:
                    - name: host
                      image: registry/agent-host:1
                      envFrom:
                        - secretRef:
                            name: other-release-octo-secrets
            """);
        yield return () => PodSpecManifest("""
                  containers:
                    - name: host
                      image: registry/agent-host:1
                  volumes:
                    - name: stolen
                      secret:
                        secretName: other-release-octo-secrets
            """);
        yield return () => PodSpecManifest("""
                  initContainers:
                    - name: init
                      image: registry/agent-host:1
                  containers:
                    - name: host
                      image: registry/agent-host:1
                  volumes:
                    - name: stolen
                      projected:
                        sources:
                          - secret:
                              name: other-release-octo-secrets
            """);
    }

    [Test]
    [MethodDataSource(nameof(ForeignSecretReferences))]
    public async Task AbuseCase_ReferenceToAnotherReleasesSecret_IsRefusedBeforeAnySecretOrInstall(string manifest)
    {
        RenderWith(manifest);

        var thrown = await Assert.That(() => Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<AgentHostSecretReferenceException>();

        await Assert.That(thrown!.Message).Contains("other-release-octo-secrets");
        await Assert.That(thrown.Message).DoesNotContain(HostClientSecret);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
    }

    [Test]
    public async Task AbuseCase_ReferenceInAHook_IsRefused()
    {
        RenderWith(SecretKeyRefManifest(WorkloadReconciler.SecretName(Release)),
            [new HelmRenderedHook("templates/hook.yaml", SecretKeyRefManifest("other-release-octo-secrets"), ["pre-install"])]);

        await Assert.That(() => Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<AgentHostSecretReferenceException>();
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
    }

    [Test]
    public async Task AbuseCase_NoRenderedRelease_IsRefused()
    {
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns((HelmRenderedRelease)null!);

        await Assert.That(() => Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<AgentHostSecretReferenceException>();
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
    }

    [Test]
    public async Task Deploy_ReferencesToTheChartsOwnReleaseScopedSecret_AreAllowed()
    {
        var own = $"{Release}-tls";
        var podSpec = string.Join("\n",
            "      containers:",
            "        - name: host",
            "          image: registry/agent-host:1",
            "          envFrom:",
            "            - secretRef:",
            $"                name: {WorkloadReconciler.SecretName(Release)}",
            "      volumes:",
            "        - name: tls",
            "          secret:",
            $"            secretName: {own}");
        RenderWith($"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {own}\n---\n{PodSpecManifest(podSpec)}");

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
            DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Deploy_AnAdapterThatReferencesAnotherReleasesSecret_IsRefusedByTheCheckOfEveryWorkload()
    {
        RenderWith(SecretKeyRefManifest("other-release-octo-secrets"));

        await Assert.That(() => Reconciler.DeployAsync(
                Dto(type: WorkloadTypeDto.Adapter, receivesClusterSecrets: false), CancellationToken.None))
            .Throws<WorkloadSecretReferenceException>();

        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
    }

    [Test]
    public async Task AbuseCase_HookRendersASecretUnderALongerReleaseName_IsRefusedByTheCheckOfEveryWorkload()
    {
        var hookSecret = $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {Release}-other\n";
        RenderWith(SecretKeyRefManifest(WorkloadReconciler.SecretName(Release)),
            [new HelmRenderedHook("templates/hook.yaml", hookSecret, ["pre-install"])]);

        await Assert.That(() => Reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<WorkloadSecretReferenceException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
    }

    private static WorkloadDeployedDto Dto(string chartVersion = "1.0.0", bool isReconciliation = false,
        WorkloadTypeDto type = WorkloadTypeDto.AgentHost, bool receivesClusterSecrets = true) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = "agent-host",
        WorkloadType = type,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = ChartName,
        ChartVersion = chartVersion,
        IsReconciliation = isReconciliation,
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = "agentHost:\n  kind: Container\n",
        Values =
        [
            new ValueOverrideDto { Path = "secrets.hostClientId", Value = "octo-agent-host-workload-x", IsSecret = true },
            new ValueOverrideDto { Path = "secrets.hostClientSecret", Value = HostClientSecret, IsSecret = true },
        ],
    };

    [Test]
    public async Task Deploy_GoesToTheTenantNamespace_EvenWithAPlatformNamespace()
    {
        Options.PlatformNamespace = "octo-platform";

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
            DeploymentSiteNamespace, Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Deploy_HostClientGoesIntoTheReleaseSecret_NeverAsAPlainValue()
    {
        Options.BrokerPassword = "rabbit-pwd";
        Options.ClusterSecrets.MongodbUserPassword = "mongo-user-pwd";
        var valuesText = new List<string>();
        Helm.When(h => h.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>()))
            .Do(call => valuesText.AddRange(call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText)));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.Received(1).CreateSecretAsync(DeploymentSiteNamespace,
            Arg.Is<V1Secret>(s => s.Data.Count == 2 && s.Data.ContainsKey("secrets.hostClientId") &&
                                  s.Data.ContainsKey("secrets.hostClientSecret")),
            Arg.Any<CancellationToken>());
        await Assert.That(valuesText.Count).IsGreaterThan(0);
        foreach (var text in valuesText)
        {
            await Assert.That(text).DoesNotContain(HostClientSecret);
            await Assert.That(text).DoesNotContain("rabbit-pwd");
            await Assert.That(text).DoesNotContain("mongo-user-pwd");
        }
    }

    [Test]
    public async Task Reconcile_Unpinned_KeepsTheInstalledChartVersion()
    {
        Helm.GetInstalledChartVersionAsync(Arg.Any<string>(), ChartName, DeploymentSiteNamespace,
            Arg.Any<CancellationToken>()).Returns("0.9.1");

        await Reconciler.DeployAsync(Dto(string.Empty, isReconciliation: true), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), "0.9.1",
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Deploy_ScaledRelease_PinsTheLiveReplicaCount()
    {
        Gateway.GetDeploymentReplicasByInstanceAsync(DeploymentSiteNamespace, Release, Arg.Any<CancellationToken>())
            .Returns(new[] { 1 });

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => set["replicaCount"] == "1"), Arg.Any<string?>(),
            Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task Deploy_StalePendingLock_IsCleared()
    {
        Helm.GetLatestReleaseRevisionAsync(Release, DeploymentSiteNamespace, Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(5, "pending-upgrade"));
        Gateway.GetSecretCreationTimestampAsync(DeploymentSiteNamespace, $"sh.helm.release.v1.{Release}.v5",
            Arg.Any<CancellationToken>()).Returns(DateTime.UtcNow - TimeSpan.FromHours(1));

        await Reconciler.DeployAsync(Dto(), CancellationToken.None);

        await Gateway.Received(1).DeleteSecretAsync(DeploymentSiteNamespace, $"sh.helm.release.v1.{Release}.v5",
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deploy_UnknownWorkloadType_InstallsNothing()
    {
        await Assert.That(() => Reconciler.DeployAsync(Dto(type: (WorkloadTypeDto)99), CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
    }

    /// <summary>
    ///     O1 (AB#11118): the gate follows the declared kinds, not the enum. A kind that is defined in
    ///     <see cref="WorkloadTypeDto"/> but not declared by this operator is refused before any helm run.
    /// </summary>
    [Test]
    public async Task Deploy_ADefinedButUndeclaredWorkloadType_InstallsNothing()
    {
        var reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkloadReconciler>.Instance)
        {
            DeclaredWorkloadTypes = [WorkloadTypeDto.Adapter, WorkloadTypeDto.Application, WorkloadTypeDto.AdapterPool]
        };

        await Assert.That(() => reconciler.DeployAsync(Dto(), CancellationToken.None))
            .Throws<InvalidOperationException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
    }

    /// <summary>
    ///     O1 (AB#11118): every kind the operator declares to the controller is deployed, every other kind of the enum
    ///     is refused before helm - the declaration and the deploy gate admit the same kinds.
    /// </summary>
    [Test]
    public async Task EveryDeclaredKindDeploys_EveryOtherKindIsRefused()
    {
        var declared = Meshmakers.Octo.Communication.Operator.Services.OperatorHubService.SupportedWorkloadTypes;
        foreach (var type in Enum.GetValues<WorkloadTypeDto>().Append((WorkloadTypeDto)99))
        {
            Helm.ClearReceivedCalls();
            if (declared.Contains(type))
            {
                // Only an agent host may set these values next to the cluster-secrets flag (WorkloadTenantValueKeys).
                var receivesClusterSecrets = type == WorkloadTypeDto.AgentHost;
                await Reconciler.DeployAsync(Dto(type: type, receivesClusterSecrets: receivesClusterSecrets),
                    CancellationToken.None);
                await Helm.Received(1).UpgradeInstallAsync(Release, Arg.Any<string>(), Arg.Any<string>(),
                    Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(),
                    Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
            }
            else
            {
                await Assert.That(() => Reconciler.DeployAsync(Dto(type: type), CancellationToken.None))
                    .Throws<InvalidOperationException>();
                await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!,
                    default!, default!, default!, default);
            }
        }

        await Assert.That(declared).Contains(WorkloadTypeDto.AgentHost);
    }
}
