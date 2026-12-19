using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

internal class DeployAsyncTests : WorkloadReconcilerTestsBase
{
    private static WorkloadDeployedDto BaseDto(IReadOnlyList<ValueOverrideDto>? overrides = null) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId, WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "voest-app",
        ChartVersion = "1.2.3",
        ValuesYaml = "image:\n  pullPolicy: IfNotPresent\n",
        Values = overrides ?? Array.Empty<ValueOverrideDto>(),
    };

    [Test]
    public async Task DeployAsync_NoSecrets_DoesNotCreateSecret()
    {
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(
            Arg.Any<string>(), Arg.Any<V1Secret>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_NoSecrets_RemovesStaleSecretIfPresent()
    {
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret());

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Gateway.Received(1).DeleteSecretAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_WithSecrets_CreatesSecretWithMatchingKeys()
    {
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "image.tag", Value = "v1", IsSecret = false },
            new ValueOverrideDto { Path = "oauth.clientSecret", Value = "super-secret", IsSecret = true },
            new ValueOverrideDto { Path = "db.password", Value = "p@ss", IsSecret = true },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Gateway.Received(1).CreateSecretAsync(
            Arg.Any<string>(),
            Arg.Is<V1Secret>(s =>
                s.Data.Count == 2
                && s.Data.ContainsKey("oauth.clientSecret")
                && s.Data.ContainsKey("db.password")
                && s.Type == "Opaque"
                && s.Metadata.Labels["octo-mesh.meshmakers.io/tenant"] == TenantId
                && s.Metadata.Labels["octo-mesh.meshmakers.io/deployment-site-rt-id"] == DeploymentSiteRtId
                && s.Metadata.Labels["octo-mesh.meshmakers.io/workload-rt-id"] == WorkloadRtId
                && s.Metadata.Annotations["octo-mesh.meshmakers.io/workload-name"] == WorkloadName),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_WorkloadNameWithSpaces_LandsInAnnotationVerbatim()
    {
        // Workload names from the CK entity can contain spaces or
        // punctuation (e.g. "meshtest Adapter"). The K8s apiserver
        // used to reject those when used as a label value. Now the
        // workload's identity label is the WorkloadRtId (always
        // DNS-safe) and the user-facing name lands in an annotation
        // verbatim.
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "x", Value = "y", IsSecret = true },
        }) with { WorkloadName = "meshtest Adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Gateway.Received(1).CreateSecretAsync(
            Arg.Any<string>(),
            Arg.Is<V1Secret>(s =>
                s.Metadata.Labels["octo-mesh.meshmakers.io/workload-rt-id"] == WorkloadRtId
                && s.Metadata.Annotations["octo-mesh.meshmakers.io/workload-name"] == "meshtest Adapter"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    [Arguments("65d5c447b420da3fb12381ff", "communication-operator")]
    [Arguments(WorkloadRtId, "someone-else")]
    [Arguments("", "")]
    public async Task DeployAsync_ASecretOfItsNameThatIsNotItsOperatorSecret_IsRefusedAndLeftAlone(
        string labelledWorkloadRtId, string labelledManager)
    {
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret(labelledWorkloadRtId, labelledManager));

        await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(new[]
        {
            new ValueOverrideDto { Path = "x", Value = "y", IsSecret = true },
        }), CancellationToken.None)).Throws<WorkloadSecretReferenceException>();

        await Gateway.DidNotReceiveWithAnyArgs().DeleteSecretAsync(default!, default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("other_tenant")]
    [Arguments("")]
    public async Task DeployAsync_TheOperatorSecretOfAnotherTenantWithTheSameReleaseName_IsRefusedAndLeftAlone(
        string tenantLabel)
    {
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret(tenantLabel: tenantLabel));

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(new[]
        {
            new ValueOverrideDto { Path = "x", Value = "y", IsSecret = true },
        }), CancellationToken.None)).Throws<WorkloadSecretReferenceException>();

        await Assert.That(refusal!.Message).Contains("is not the operator Secret of");
        await Gateway.DidNotReceiveWithAnyArgs().DeleteSecretAsync(default!, default!, default);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
    }

    [Test]
    public async Task DeployAsync_NoSecrets_ASecretOfItsNameThatIsNotItsOperatorSecret_IsRefusedAndLeftAlone()
    {
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret("65d5c447b420da3fb12381ff"));

        await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(), CancellationToken.None))
            .Throws<WorkloadSecretReferenceException>();

        await Gateway.DidNotReceiveWithAnyArgs().DeleteSecretAsync(default!, default!, default);
    }

    [Test]
    public async Task DeployAsync_WithSecrets_ReplacesExistingSecret()
    {
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret());

        await Reconciler.DeployAsync(BaseDto(new[]
        {
            new ValueOverrideDto { Path = "x", Value = "y", IsSecret = true },
        }), CancellationToken.None);

        await Gateway.Received(1).DeleteSecretAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await Gateway.Received(1).CreateSecretAsync(
            Arg.Any<string>(), Arg.Any<V1Secret>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_RegistersRepoAndRunsUpgrade()
    {
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Helm.Received(1).EnsureRepoAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>(),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_RunsDryRunBeforeRealInstall()
    {
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        // Pre-flight (dry-run) must come first so misconfigurations surface
        // in seconds instead of waiting for the atomic timeout.
        Received.InOrder(() =>
        {
            Helm.UpgradeInstallDryRunAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>());
            Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
        });
    }

    [Test]
    public async Task DeployAsync_DryRunFails_SkipsRealInstall()
    {
        Helm.UpgradeInstallDryRunAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new HelmException("upgrade --install --dry-run=server rel",
                1, string.Empty, "Error: admission webhook denied request"));

        await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(), CancellationToken.None))
            .Throws<HelmException>();

        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(
            default!, default!, default!, default!, default!, default!, default!, default);
    }

    [Test]
    public async Task DeployAsync_RealInstallFails_CollectsDiagnostics()
    {
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .ThrowsAsync(new HelmException("upgrade --install rel",
                1, string.Empty, "Error: release failed, context deadline exceeded"));

        await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(), CancellationToken.None))
            .Throws<HelmException>();

        var expectedRelease = WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);
        await Diagnostics.Received(1).CollectAsync(
            DeploymentSiteNamespace, expectedRelease, Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_RealInstallFails_EnrichesExceptionWithDiagnostics()
    {
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .ThrowsAsync(new HelmException("upgrade --install rel",
                1, string.Empty, "Error: context deadline exceeded"));
        Diagnostics.CollectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns("Pod x container 'app' waiting: ImagePullBackOff — pull access denied");

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(), CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(ex!.StdErr).Contains("context deadline exceeded");
        await Assert.That(ex!.StdErr).Contains("Pod diagnostics:");
        await Assert.That(ex!.StdErr).Contains("ImagePullBackOff");
    }

    [Test]
    public async Task DeployAsync_RealInstallFails_NoDiagnostics_RethrowsOriginalException()
    {
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .ThrowsAsync(new HelmException("upgrade --install rel",
                1, string.Empty, "Error: context deadline exceeded"));
        // Default collector returns empty string — no enrichment.

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(BaseDto(), CancellationToken.None))
            .Throws<HelmException>();

        // Same StdErr as original — no "Pod diagnostics:" suffix.
        await Assert.That(ex!.StdErr).IsEqualTo("Error: context deadline exceeded");
    }

    [Test]
    public async Task DeployAsync_ForwardsAuthFromRepository()
    {
        var dto = BaseDto() with
        {
            RepositoryUsername = "octo-bot",
            RepositoryPassword = "pat-abc",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).EnsureRepoAsync(
            Arg.Any<string>(),
            Arg.Is<string>(url => url == "https://meshmakers.github.io/charts"),
            Arg.Is<string?>(u => u == "octo-bot"),
            Arg.Is<string?>(p => p == "pat-abc"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeployAsync_InvokesUpgradeWithCorrectReleaseAndChartRef()
    {
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        var expectedRelease = WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Is<string>(r => r == expectedRelease),
            Arg.Is<string>(chart => chart.EndsWith("/voest-app-1.2.3.tgz")),
            Arg.Is<string>(v => v == "1.2.3"),
            Arg.Is<string>(n => n == DeploymentSiteNamespace),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_PassesContextBaseAndOverrideValuesFiles()
    {
        // 3 files passed: workload-identity context (tenantId is always set
        // on the DTO) + base ValuesYaml + structured overrides.
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "image.tag", Value = "abc", IsSecret = false },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyList<string>>(files => files.Count == 3),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_EmptyValuesYaml_OnlyContextFilePassed()
    {
        // ValuesYaml empty + no structured overrides → just the workload-
        // identity context file remains (tenantId is always present).
        var dto = BaseDto() with { ValuesYaml = string.Empty };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyList<string>>(files =>
                files.Count == 1 && files[0].EndsWith("values-context.yaml")),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_WithWorkloadIdentity_AlwaysWritesContextFile()
    {
        // The context builder always emits a tenantId / adapterRtId block
        // when both are set, so a workload that has its identity (which
        // any real workload does) but no ValuesYaml and no cluster
        // context still gets a single values file passed to helm.
        var dto = BaseDto() with { ValuesYaml = string.Empty };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyList<string>>(files => files.Count == 1),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_WithOperatorContext_PassesContextFileFirst()
    {
        Options.InstancePrefix = "test-2";
        Options.ClusterDependencies.MongodbHost = "mongo:27017";

        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "image.tag", Value = "v1", IsSecret = false },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        // 3 files: context (operator defaults) + base ValuesYaml + structured overrides.
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyList<string>>(files =>
                files.Count == 3
                && files[0].EndsWith("values-context.yaml")
                && files[1].EndsWith("values-base.yaml")
                && files[2].EndsWith("values-overrides.yaml")),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_LlmGatewayUrl_ClusterDefaultInContextFile_AdapterOverrideInLaterFile()
    {
        // AB#8452: the cluster default of the LLM gateway travels in the context file (lowest layer); a per-adapter
        // ValueOverride with Path llmGatewayUrl lands in the overrides file, which helm applies later, so it wins.
        Options.LlmGatewayUrl = "https://ai.cluster-default.example";
        var contents = new List<string>();
        Helm.UpgradeInstallAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Do<IReadOnlyList<string>>(files => contents.AddRange(files.Select(File.ReadAllText))),
                Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(Task.CompletedTask);

        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "llmGatewayUrl", Value = "https://ai.adapter-override.example", IsSecret = false },
        });

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Assert.That(contents.Count).IsEqualTo(3);
        await Assert.That(contents[0]).Contains("https://ai.cluster-default.example");
        await Assert.That(contents[2]).Contains("https://ai.adapter-override.example");
        await Assert.That(contents[2]).DoesNotContain("https://ai.cluster-default.example");
    }

    [Test]
    public async Task DeployAsync_Hibernated_PinsReplicaCountToZeroViaSetValues()
    {
        // AB#4917: a redeploy of a hibernated workload must not resurrect it.
        // --set beats every -f values layer, so the pin has to travel via
        // setValues — both on the pre-flight dry-run and the real install.
        // Hibernation is now the first branch of the AB#5350 replica rule; the
        // branches themselves are covered in ReplicaCountPinTests.
        var dto = BaseDto() with { Hibernated = true };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("replicaCount") && set["replicaCount"] == "0"),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("replicaCount") && set["replicaCount"] == "0"),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    [Arguments("octo-mesh-adapter", "Enforce", "Off")]
    [Arguments("octo-mesh-adapter", "Enforce", "AuditOnly")]
    [Arguments("octo-mesh-adapter", "AuditOnly", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", "AuditOnly")]
    [Arguments("octo-eda-adapter", "AuditOnly", "Off")]
    public async Task DeployAsync_EngineAdapter_PassesClusterWriteModeAsLowerBoundOverWorkloadValues(
        string chart, string clusterMode, string workloadMode)
    {
        // The EDA adapter hosts the runtime engine too, so the same bound reaches its chart.
        // AB#10093, Odin's decision 6720715: a workload may not lower the default writer mode below the cluster's.
        // The workload tries both of its own layers (ValuesYaml and a ValueOverride), also on the bound's own path;
        // the bound travels with --set, which helm applies after every -f file, so the workload cannot reach it.
        Options.DefaultWriteMode = clusterMode;
        RenderAdapterWithMode(clusterMode);
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "dataPermissions.defaultWriteMode", Value = workloadMode },
            new ValueOverrideDto { Path = "dataPermissions.minimumWriteMode", Value = "Off" },
        }) with
        {
            ChartName = chart,
            ValuesYaml = $"dataPermissions:\n  defaultWriteMode: \"{workloadMode}\"\n  minimumWriteMode: \"Off\"\n",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("dataPermissions.minimumWriteMode") && set["dataPermissions.minimumWriteMode"] == clusterMode),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("dataPermissions.minimumWriteMode") && set["dataPermissions.minimumWriteMode"] == clusterMode),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    private void RenderAdapterWithMode(string? mode) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" + McpServerAllowListEnvironmentEntry() +
                (mode is null
                    ? string.Empty
                    : $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"{mode}\"\n"),
                []));

    [Test]
    [Arguments("octo-mesh-adapter", null)]
    [Arguments("octo-mesh-adapter", "AuditOnly")]
    [Arguments("octo-mesh-adapter", "Off")]
    [Arguments("octo-eda-adapter", null)]
    [Arguments("octo-eda-adapter", "AuditOnly")]
    [Arguments("octo-eda-adapter", "Off")]
    public async Task DeployAsync_EnforceCluster_RenderedAdapterBelowTheBound_IsRefusedBeforeSecretAndInstall(
        string chart, string? renderedMode)
    {
        // An EDA chart released before it renders no mode; under an Enforce cluster it is refused as well.
        // Kassandra round 1, finding 1: the workload pins a chart version that does not read the bound (renders no mode
        // or its own lower one). The --set alone would be dropped without an error; the rendered release is refused.
        Options.DefaultWriteMode = "Enforce";
        RenderAdapterWithMode(renderedMode);
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "secrets.x", Value = "s", IsSecret = true },
        }) with { ChartName = chart };

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(ex!.Message).Contains("Enforce");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("octo-mesh-adapter")]
    [Arguments("octo-eda-adapter")]
    public async Task DeployAsync_EnforceCluster_RenderedAdapterAtTheBound_Installs(string chart)
    {
        Options.DefaultWriteMode = "Enforce";
        RenderAdapterWithMode("Enforce");
        var dto = BaseDto() with { ChartName = chart };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_OtherChart_IsNotJudgedByTheWriteModeBound()
    {
        Options.DefaultWriteMode = "Enforce";
        RenderAdapterWithMode(null);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_MeshAdapterWithoutClusterMode_PassesAuditOnlyAsLowerBound()
    {
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "dataPermissions.defaultWriteMode", Value = "Off" },
        }) with { ChartName = "octo-mesh-adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("dataPermissions.minimumWriteMode") && set["dataPermissions.minimumWriteMode"] == "AuditOnly"),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_OtherChart_PassesNoWriteModeBound()
    {
        Options.DefaultWriteMode = "Enforce";

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("dataPermissions.minimumWriteMode")),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    // AB#10577: the mode of the per-type writer sets follows the default writer mode's lower bound, but only while the
    // cluster sets one (operator.typeRolesMode).
    private void RenderAdapterWithTypeRolesMode(string? typeRolesMode) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry() +
                (typeRolesMode is null
                    ? string.Empty
                    : $"            - name: {WorkloadWriteModeBound.TypeRolesEnvironmentVariable}\n              value: \"{typeRolesMode}\"\n"),
                []));

    [Test]
    [Arguments("octo-mesh-adapter", "Enforce", "Off")]
    [Arguments("octo-mesh-adapter", "Enforce", "AuditOnly")]
    [Arguments("octo-mesh-adapter", "AuditOnly", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", "Off")]
    [Arguments("octo-eda-adapter", "Enforce", "AuditOnly")]
    [Arguments("octo-eda-adapter", "AuditOnly", "Off")]
    public async Task DeployAsync_EngineAdapter_PassesClusterTypeRolesModeAsLowerBoundOverWorkloadValues(
        string chart, string clusterMode, string workloadMode)
    {
        // AB#10577 abuse case: a workload tries to lower the per-type writer sets below the cluster's mode through both
        // of its own layers, also on the bound's own path; the bound travels with --set and wins.
        Options.TypeRolesMode = clusterMode;
        RenderAdapterWithTypeRolesMode(clusterMode);
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "dataPermissions.typeRolesMode", Value = workloadMode },
            new ValueOverrideDto { Path = "dataPermissions.minimumTypeRolesMode", Value = "Off" },
        }) with
        {
            ChartName = chart,
            ValuesYaml = $"dataPermissions:\n  typeRolesMode: \"{workloadMode}\"\n  minimumTypeRolesMode: \"Off\"\n",
        };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("dataPermissions.minimumTypeRolesMode") &&
                set["dataPermissions.minimumTypeRolesMode"] == clusterMode),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_MeshAdapterWithoutClusterTypeRolesMode_PassesNoTypeRolesBound()
    {
        // AB#10577 invariant: the default changes nothing - no bound is passed and nothing is judged.
        RenderAdapterWithTypeRolesMode(null);
        var dto = BaseDto() with { ChartName = "octo-mesh-adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("dataPermissions.minimumTypeRolesMode")),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    [Arguments(null)]
    [Arguments("AuditOnly")]
    [Arguments("Off")]
    public async Task DeployAsync_EnforceTypeRolesCluster_RenderedAdapterBelowTheBound_IsRefusedBeforeSecretAndInstall(
        string? renderedMode)
    {
        // AB#10577 abuse case: a workload pins an adapter chart that drops dataPermissions.minimumTypeRolesMode (renders
        // no mode or a lower one); the rendered release is refused before any secret or install.
        Options.TypeRolesMode = "Enforce";
        RenderAdapterWithTypeRolesMode(renderedMode);
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "secrets.x", Value = "s", IsSecret = true },
        }) with { ChartName = "octo-mesh-adapter" };

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(ex!.Message).Contains("Type roles mode (AB#10577)");
        await Assert.That(ex.Message).Contains("dataPermissions.minimumTypeRolesMode");
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task DeployAsync_NoClusterTypeRolesMode_WorkloadBoundOff_IsRefused()
    {
        // AB#10577 abuse case (Kassandra round 1, adapter chart): without a cluster mode the operator passes no --set, so
        // the chart takes the workload's own dataPermissions.minimumTypeRolesMode "Off" and renders Off. The rendered
        // release is checked against the engine default AuditOnly and refused.
        RenderAdapterWithTypeRolesMode("Off");
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "dataPermissions.minimumTypeRolesMode", Value = "Off" },
            new ValueOverrideDto { Path = "dataPermissions.typeRolesMode", Value = "Off" },
        }) with { ChartName = "octo-mesh-adapter" };

        var ex = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();

        await Assert.That(ex!.Message).Contains("Type roles mode (AB#10577)");
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task DeployAsync_NoClusterTypeRolesMode_WorkloadRaisesToEnforce_Installs()
    {
        // Raising stays allowed without a cluster mode.
        RenderAdapterWithTypeRolesMode("Enforce");
        var dto = BaseDto(new[]
        {
            new ValueOverrideDto { Path = "dataPermissions.typeRolesMode", Value = "Enforce" },
        }) with { ChartName = "octo-mesh-adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("dataPermissions.minimumTypeRolesMode")),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_AuditOnlyTypeRolesCluster_RenderedOff_IsRefused()
    {
        Options.TypeRolesMode = "AuditOnly";
        RenderAdapterWithTypeRolesMode("Off");
        var dto = BaseDto() with { ChartName = "octo-mesh-adapter" };

        await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadWriteModeBoundException>();
    }

    [Test]
    public async Task DeployAsync_InvalidTypeRolesMode_BindsEnforce()
    {
        // AB#10577 abuse case: a typo set outside the chart never weakens the bound (fail closed).
        Options.TypeRolesMode = "off";
        RenderAdapterWithTypeRolesMode("Enforce");
        var dto = BaseDto() with { ChartName = "octo-mesh-adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set =>
                set.ContainsKey("dataPermissions.minimumTypeRolesMode") &&
                set["dataPermissions.minimumTypeRolesMode"] == "Enforce"),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_EnforceTypeRolesCluster_RenderedAdapterAtTheBound_Installs()
    {
        Options.TypeRolesMode = "Enforce";
        RenderAdapterWithTypeRolesMode("Enforce");
        var dto = BaseDto() with { ChartName = "octo-mesh-adapter" };

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_OtherChart_PassesNoTypeRolesBound()
    {
        Options.TypeRolesMode = "Enforce";
        RenderAdapterWithTypeRolesMode(null);

        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("dataPermissions.minimumTypeRolesMode")),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_NotHibernated_DoesNotSetReplicaCount()
    {
        // Default DTO has Hibernated = false and the base class leaves the
        // release with no Deployments, i.e. a first install (AB#5350) — nothing
        // is running to preserve, so the chart / values layers own the replica
        // count and no --set pin must be emitted.
        await Reconciler.DeployAsync(BaseDto(), CancellationToken.None);

        await Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("replicaCount")),
            Arg.Any<CancellationToken>());
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(set => !set.ContainsKey("replicaCount")),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }

    [Test]
    public async Task DeployAsync_NoOperatorContextButHasWorkloadIdentity_StillEmitsContextFile()
    {
        // OperatorOptions in the base class are empty, but the DTO always
        // carries TenantId / WorkloadName — so the context layer is built
        // anyway and ordered before the base ValuesYaml.
        var dto = BaseDto();

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        // 2 files: identity context + base ValuesYaml.
        await Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Is<IReadOnlyList<string>>(files =>
                files.Count == 2
                && files[0].EndsWith("values-context.yaml")
                && files[1].EndsWith("values-base.yaml")),
            Arg.Any<IReadOnlyDictionary<string, string>>(),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());
    }
}
