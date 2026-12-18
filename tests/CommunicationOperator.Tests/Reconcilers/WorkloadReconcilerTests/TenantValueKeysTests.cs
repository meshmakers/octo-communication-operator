using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     A workload that receives cluster secrets runs with installation-wide credentials, so its own values (ValuesYaml,
///     ValueOverride) may set only the keys of <see cref="WorkloadTenantValueKeys" />. Any other key - an exec probe, an
///     image swap, a hostPath volume - refuses the deploy before any secret, repository or helm run, naming the key.
/// </summary>
internal class TenantValueKeysTests : WorkloadReconcilerTestsBase
{
    private static WorkloadDeployedDto AdapterDto(bool receivesClusterSecrets, string valuesYaml = "",
        IReadOnlyList<ValueOverrideDto>? overrides = null) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "octo-mesh-adapter",
        ChartVersion = "1.2.3",
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = valuesYaml,
        Values = overrides ?? Array.Empty<ValueOverrideDto>(),
    };

    private void RenderAdapter() =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry(),
                []));

    private async Task AssertRefusedBeforeAnything(WorkloadDeployedDto dto, string refusedKey)
    {
        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadValuesRefusedException>();

        await Assert.That(refusal!.Message).Contains(refusedKey);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().EnsureRepoAsync(default!, default!, default, default, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallDryRunAsync(default!, default!, default!, default!,
            default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("livenessProbe:\n  exec:\n    command: [\"sh\", \"-c\", \"id\"]\n", "livenessProbe.exec.command")]
    [Arguments("image:\n  repository: attacker/adapter\n  tag: latest\n", "image.repository")]
    [Arguments("volumes:\n  - name: host\n    hostPath:\n      path: /\nvolumeMounts:\n  - name: host\n    mountPath: /host\n",
        "volumes")]
    [Arguments("podAnnotations:\n  x: y\n", "podAnnotations.x")]
    [Arguments("secrets:\n  mongoDbPassword: chosen\n", "secrets.mongoDbPassword")]
    [Arguments("clusterDependencies:\n  mongodbHost: mongo.attacker.example\n", "clusterDependencies.mongodbHost")]
    [Arguments("communicationControllerServiceUri: https://controller.attacker.example\n",
        "communicationControllerServiceUri")]
    public async Task ValuesYaml_DeniedKey_IsRefusedBeforeAnything(string valuesYaml, string refusedKey)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), refusedKey);
    }

    [Test]
    [Arguments("livenessProbe.exec.command")]
    [Arguments("readinessProbe.exec.command")]
    [Arguments("image.tag")]
    [Arguments("image.privateRegistry")]
    [Arguments("volumes")]
    [Arguments("volumeMounts")]
    [Arguments("secrets.adminPassword")]
    public async Task ValueOverride_DeniedKey_IsRefusedBeforeAnything(string path)
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = path, Value = "x" } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides), path);
    }

    /// <summary>Helm can miss a NUL far behind the first document and merges the document that follows it.</summary>
    [Test]
    public async Task ValuesYaml_DeniedKeyBehindANul_IsRefusedBeforeAnything()
    {
        RenderAdapter();
        var longComment = "#" + new string('x', 9000) + "\n";
        var valuesYaml = "replicaCount: 1\n...\n" + longComment + "\0\n---\nimage:\n  tag: old\n";

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), "image.tag");
    }

    [Test]
    public async Task AllowedKeys_StillDeploy()
    {
        RenderAdapter();
        var overrides = new[]
        {
            new ValueOverrideDto { Path = "replicaCount", Value = "2" },
            new ValueOverrideDto { Path = "runtimeReadGuard.mode", Value = "Enforce" },
        };
        var valuesYaml = "resources:\n  limits:\n    memory: 1Gi\nnodeSelector:\n  kubernetes.io/os: linux\n" +
                         "tolerations:\n  - key: dedicated\n    operator: Exists\nlogLevel: Debug\n";

        await Reconciler.DeployAsync(AdapterDto(true, valuesYaml, overrides), CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task PipelineServiceAccountTheControllerAppends_StillDeploys()
    {
        RenderAdapter();
        var overrides = new[]
        {
            new ValueOverrideDto { Path = "serviceAccountClientId", Value = "adapter-client" },
            new ValueOverrideDto { Path = "secrets.serviceAccountClientSecret", Value = "s", IsSecret = true },
        };

        await Reconciler.DeployAsync(AdapterDto(true, overrides: overrides), CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("secrets.serviceAccountClientSecret.x")]
    [Arguments("serviceAccountClientId.x")]
    [Arguments("secrets.serviceAccountClientSecretX")]
    [Arguments("secrets.databaseAdmin")]
    [Arguments("secrets")]
    public async Task PathBelowOrBesideTheServiceAccount_IsRefusedBeforeAnything(string path)
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = path, Value = "x" } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides), $"key '{path}'");
    }

    [Test]
    [Arguments("replicaCount")]
    [Arguments("resources.limits.cpu")]
    [Arguments("serviceAccountClientId")]
    public async Task SecretFlaggedOverrideOnAnyOtherAllowedKey_IsRefusedBeforeAnything(string path)
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = path, Value = "x", IsSecret = true } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides), $"key '{path}' is secret-flagged");
    }

    [Test]
    [Arguments("logLevel: !!binary RGVidWcKT0NUT19YOiB5\n")]
    [Arguments("resources:\n  limits:\n    memory: !!binary MUdpCiAgICBjcHU6IDE=\n")]
    [Arguments("serviceAccountClientId: !!binary YWRhcHRlcgpjbGllbnQ=\n")]
    [Arguments("nodeSelector:\n  ? !!binary em9uZQ==\n  : a\n")]
    [Arguments("affinity:\n  x: !custom a\n")]
    [Arguments("replicaCount: !!timestamp 2001-12-14\n")]
    public async Task ATagOtherThanAPlainStringOrNumber_IsRefusedBeforeAnything(string valuesYaml)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), "explicit tag");
    }

    [Test]
    public async Task PlainStringAndNumberTags_StillDeploy()
    {
        RenderAdapter();

        await Reconciler.DeployAsync(AdapterDto(true, "replicaCount: !!int 2\nlogLevel: !!str Debug\nnodeSelector: !!map\n  zone: a\n"),
            CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task ValuesYamlBelowTheServiceAccountSecret_IsRefusedBeforeAnything()
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(
            AdapterDto(true, "secrets:\n  serviceAccountClientSecret:\n    valueFrom: x\n"),
            "key 'secrets.serviceAccountClientSecret' is not a single line");
    }

    [Test]
    [Arguments("terminationGracePeriodSeconds: \"180\\n      initContainers:\\n        - name: x\\n          image: alpine\\n\"\n",
        "terminationGracePeriodSeconds")]
    [Arguments("replicaCount: \"1\\n  selector: {}\"\n", "replicaCount")]
    [Arguments("replicaCount: \"two\"\n", "replicaCount")]
    [Arguments("replicaCount:\n  nested: 1\n", "key 'replicaCount'")]
    [Arguments("logLevel: \"Debug\\nOCTO_X: y\"\n", "logLevel")]
    [Arguments("runtimeReadGuard:\n  mode: \"Warn Enforce\"\n", "runtimeReadGuard.mode")]
    [Arguments("resources:\n  limits:\n    memory: \"1Gi\\n    cpu: 1\"\n", "resources.limits.memory")]
    [Arguments("resources:\n  limits:\n    memory: \"1Gi\\L    cpu: 1\"\n", "resources.limits.memory")]
    [Arguments("nodeSelector:\n  zone: \"a\\Nb\"\n", "nodeSelector.zone")]
    public async Task AllowedKey_WithAValueThatIsNoPlainScalar_IsRefusedBeforeAnything(string valuesYaml,
        string refusedKey)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), refusedKey);
    }

    [Test]
    [Arguments("terminationGracePeriodSeconds", "180\n      initContainers: []")]
    [Arguments("replicaCount", "-1")]
    [Arguments("terminationGracePeriodSeconds", "180\n")]
    [Arguments("logLevel", "Debug\nX")]
    [Arguments("tolerations[0].key", "a\nb")]
    [Arguments("tolerations[0].key", "a\u0085b")]
    [Arguments("tolerations[0].key", "a\u2028b")]
    [Arguments("tolerations[0].key", "a\u2029b")]
    [Arguments("resources.limits.memory", "1Gi\u000bcpu")]
    public async Task ValueOverride_AllowedKeyWithAnUnsafeValue_IsRefusedBeforeAnything(string path, string value)
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = path, Value = value } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides),
            $"ValueOverride value of key '{path}' is not");
    }

    [Test]
    [Arguments("nodeSelector:\n  \"zone\\nimage\": a\n")]
    [Arguments("nodeSelector:\n  \"zone\\u2028image\": a\n")]
    [Arguments("affinity:\n  \"node\\nimage\":\n    zone: a\n")]
    [Arguments("affinity:\n  \"node\\nimage\": {}\n")]
    public async Task ValuesYamlKeyBelowAMapKeyThatIsNoSingleLine_IsRefusedBeforeAnything(string valuesYaml)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), "ValuesYaml has a key below");
    }

    [Test]
    public async Task ValuesYamlKeyBelowAMapKeyThatIsTooLong_IsRefusedBeforeAnything()
    {
        RenderAdapter();
        var longKey = new string('a', 257);

        await AssertRefusedBeforeAnything(AdapterDto(true, $"nodeSelector:\n  {longKey}: a\n"),
            "ValuesYaml has a key below");
    }

    [Test]
    [Arguments("nodeSelector.zone\nimage")]
    [Arguments("nodeSelector.zone\u0085image")]
    [Arguments("tolerations[0].key\nimage")]
    public async Task ValueOverridePathThatIsNoSingleLine_IsRefusedBeforeAnything(string path)
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = path, Value = "a" } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides), "A ValueOverride key is not");
    }

    [Test]
    public async Task ValueOverrideBelowAListEntryOfAMapKey_StillDeploys()
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = "tolerations[0].key", Value = "dedicated" } };

        await Reconciler.DeployAsync(AdapterDto(true, overrides: overrides), CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [Arguments("base: &base\n  repository: attacker/adapter\nimage: *base\n", "image.repository")]
    [Arguments("<<:\n  image:\n    tag: old\n", "<<")]
    [Arguments("resources: &r\n  limits: {}\n<<: *r\n", "<<")]
    [Arguments("replicaCount: 1\n---\nimage:\n  tag: old\n", "image.tag")]
    [Arguments("\"image.tag\": old\n", "image.tag")]
    [Arguments("Image:\n  tag: old\n", "Image.tag")]
    [Arguments("!!map\nimage:\n  tag: old\n", "image.tag")]
    public async Task YamlFormsHelmReads_AreJudgedByTheirKeys(string valuesYaml, string refusedKey)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), refusedKey);
    }

    [Test]
    public async Task DuplicateKeys_AreRefused()
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, "replicaCount: 1\nreplicaCount: 2\n"), "ValuesYaml");
    }

    [Test]
    public async Task AliasesThatExpandBeyondTheLimit_AreRefusedWithoutWalkingThem()
    {
        RenderAdapter();
        var aliasLevels = new List<string> { "l0: &l0 {x: 1, y: 1}" };
        for (var levelIndex = 1; levelIndex <= 40; levelIndex++)
        {
            aliasLevels.Add($"l{levelIndex}: &l{levelIndex} {{p: *l{levelIndex - 1}, q: *l{levelIndex - 1}}}");
        }

        var nested = "resources:\n" + string.Join("\n", aliasLevels.Select(level => "  " + level)) + "\n";

        await AssertRefusedBeforeAnything(AdapterDto(true, nested), "ValuesYaml");
    }

    [Test]
    [Arguments("[", "")]
    [Arguments("{a: ", "")]
    [Arguments("- ", "x")]
    public async Task NestingFarBeyondTheLimit_IsRefusedWithoutBuildingTheTree(string opening, string innermost)
    {
        RenderAdapter();
        const int nestingDepth = 100_000;
        var nested = "resources:\n  " + string.Concat(Enumerable.Repeat(opening, nestingDepth)) + innermost;

        await AssertRefusedBeforeAnything(AdapterDto(true, nested), "ValuesYaml is deeper than");
    }

    [Test]
    public async Task MoreNodesThanTheLimit_AreRefused()
    {
        RenderAdapter();
        var manyEntries = "tolerations: [" + string.Join(", ", Enumerable.Repeat("a", 20_000)) + "]\n";

        await AssertRefusedBeforeAnything(AdapterDto(true, manyEntries), "larger than");
    }

    [Test]
    public async Task ValueOverridePathWithSurroundingWhitespace_IsJudgedTrimmed()
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = "  image.tag ", Value = "old" } };

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: overrides), "image.tag");
    }

    [Test]
    public async Task WorkloadWithoutClusterSecrets_IsUnchanged()
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = "image.tag", Value = "1.0.0" } };

        await Reconciler.DeployAsync(AdapterDto(false, "volumes: []\nlivenessProbe:\n  periodSeconds: 5\n", overrides),
            CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    private static readonly ValueOverrideDto[] AgentHostValuesTheControllerSets =
    [
        new() { Path = "secrets.hostClientId", Value = "host-client", IsSecret = true },
        new() { Path = "secrets.hostClientSecret", Value = "host-secret", IsSecret = true },
        new() { Path = "agentHost.tenantId", Value = TenantId },
        new() { Path = "agentHost.hostId", Value = WorkloadRtId },
        new() { Path = "agentHost.kind", Value = "Container" },
    ];

    private static readonly string[] OperatorSecretValues =
        ["rabbit-pwd", "mongo-user-pwd", "mongo-admin-pwd", "crate-pwd", "key-one", "ocr-license", "dash0-token"];

    private void ConfigureEveryOperatorSecret()
    {
        Options.BrokerPassword = "rabbit-pwd";
        Options.IronOcrLicenseKey = "ocr-license";
        Options.Dash0WebAuthToken = "dash0-token";
        Options.RootCaCertificate = "root-ca";
        Options.ClusterSecrets.MongodbUserPassword = "mongo-user-pwd";
        Options.ClusterSecrets.MongodbAdminPassword = "mongo-admin-pwd";
        Options.ClusterSecrets.StreamDataPassword = "crate-pwd";
        Options.ClusterSecrets.SecretEncryptionKeys = new Dictionary<string, string> { ["k1"] = "key-one" };
        Options.ClusterSecrets.SecretEncryptionActiveKeyId = "k1";
        Options.ClusterSecrets.SecretEncryptionLegacyV1Key = "key-one";
    }

    private static WorkloadDeployedDto AgentHostDto(bool receivesClusterSecrets, string chartName,
        IReadOnlyList<ValueOverrideDto> overrides) =>
        AdapterDto(receivesClusterSecrets, overrides: overrides) with
        {
            WorkloadType = WorkloadTypeDto.AgentHost,
            ChartName = chartName,
        };

    /// <summary>
    ///     Which operator secrets each kind gets and whether its own values are judged, for both flag values. A
    ///     workload without the flag still gets the secrets its chart reads, so it is judged too.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EveryKind_SecretsAndJudgement(bool receivesClusterSecrets)
    {
        ConfigureEveryOperatorSecret();
        string[] secretsWithoutTheFlag = ["secrets.ironOcrLicenseKey", "secrets.rabbitmq"];
        var deniedOverride = new[] { new ValueOverrideDto { Path = "image.tag", Value = "old" } };
        var unknownKind = (WorkloadTypeDto)99;

        foreach (var workloadType in Enum.GetValues<WorkloadTypeDto>().Append(unknownKind))
        {
            var workload = AdapterDto(receivesClusterSecrets, overrides: deniedOverride) with
            {
                WorkloadType = workloadType,
            };
            var secretPaths = WorkloadReconciler.AppendClusterSecrets([], receivesClusterSecrets, workloadType, Options,
                    workload.ChartName)
                .Where(valueOverride => valueOverride.IsSecret)
                .Select(valueOverride => valueOverride.Path)
                .ToArray();
            var isJudged = WorkloadTenantValueKeys.Violations(workload, Options).Count > 0;
            var isAgentHost = workloadType == WorkloadTypeDto.AgentHost;

            await Assert.That(isJudged).IsEqualTo(!isAgentHost).Because($"kind {workloadType}");
            if (isAgentHost)
            {
                await Assert.That(secretPaths).IsEmpty();
            }
            else if (!receivesClusterSecrets)
            {
                await Assert.That(secretPaths).IsEquivalentTo(secretsWithoutTheFlag).Because($"kind {workloadType}");
            }
            else
            {
                await Assert.That(secretPaths.Intersect(secretsWithoutTheFlag).Count()).IsEqualTo(2);
            }
        }
    }

    [Test]
    public async Task AdapterWithTheValuesOfAnAgentHost_IsRefusedBeforeAnything()
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, overrides: AgentHostValuesTheControllerSets),
            "secrets.hostClientSecret");
    }

    [Test]
    [Arguments(true, "octo-mesh-agent-host")]
    [Arguments(false, "octo-mesh-agent-host")]
    [Arguments(true, "octo-mesh-adapter")]
    [Arguments(false, "octo-mesh-adapter")]
    public async Task AgentHostOverAnEarlierAdapterRelease_ReplacesItsSecretAndGetsNoOperatorSecret(
        bool receivesClusterSecrets, string chartName)
    {
        ConfigureEveryOperatorSecret();
        RenderAdapter();
        EarlierReleaseLeftItsSecret();
        var valuesTexts = new List<string>();
        var setValues = new List<string>();
        Helm.When(helm => helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>()))
            .Do(call =>
            {
                valuesTexts.AddRange(call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText));
                setValues.AddRange(call.ArgAt<IReadOnlyDictionary<string, string>>(5).Values);
            });

        await Reconciler.DeployAsync(
            AgentHostDto(receivesClusterSecrets, chartName, AgentHostValuesTheControllerSets), CancellationToken.None);

        var secretName = WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId));
        await Gateway.Received(1).DeleteSecretAsync(DeploymentSiteNamespace, secretName, Arg.Any<CancellationToken>());
        await Gateway.Received(1).CreateSecretAsync(DeploymentSiteNamespace,
            Arg.Is<V1Secret>(secret => secret.Data.Count == 2 && secret.Data.ContainsKey("secrets.hostClientId") &&
                                       secret.Data.ContainsKey("secrets.hostClientSecret")),
            Arg.Any<CancellationToken>());
        // helm reuses the values of the earlier release only when a deploy passes none; the context file always is one.
        await Assert.That(valuesTexts).IsNotEmpty();
        foreach (var operatorSecretValue in OperatorSecretValues)
        {
            await Assert.That(valuesTexts.Concat(setValues).Any(text => text.Contains(operatorSecretValue))).IsFalse();
        }
    }

    [Test]
    public async Task AgentHostWithoutValuesOverAnEarlierAdapterRelease_RemovesItsSecretAndStillPassesValues()
    {
        ConfigureEveryOperatorSecret();
        Options.RootCaCertificate = null;
        RenderAdapter();
        EarlierReleaseLeftItsSecret();

        await Reconciler.DeployAsync(AgentHostDto(true, "octo-mesh-adapter", []), CancellationToken.None);

        var secretName = WorkloadReconciler.SecretName(WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId));
        await Gateway.Received(1).DeleteSecretAsync(DeploymentSiteNamespace, secretName, Arg.Any<CancellationToken>());
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.Received(1).UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Is<IReadOnlyList<string>>(valuesFiles => valuesFiles.Count > 0),
            Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(),
            Arg.Any<bool>());
    }

    private void EarlierReleaseLeftItsSecret() =>
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret());

    [Test]
    [Arguments("- image\n")]
    [Arguments("image\n")]
    public async Task ValuesYamlThatIsNoMapping_IsRefusedBeforeAnything(string valuesYaml)
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, valuesYaml), "is not a mapping");
    }

    [Test]
    public async Task UnreadableValuesYaml_IsRefused()
    {
        RenderAdapter();

        await AssertRefusedBeforeAnything(AdapterDto(true, "image: [unclosed\n"), "ValuesYaml");
    }

    [Test]
    public async Task EveryDeniedKey_IsNamed()
    {
        RenderAdapter();
        var overrides = new[] { new ValueOverrideDto { Path = "image.tag", Value = "old" } };

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(
                AdapterDto(true, "podAnnotations:\n  a: b\n", overrides), CancellationToken.None))
            .Throws<WorkloadValuesRefusedException>();

        await Assert.That(refusal!.Message).Contains("podAnnotations.a");
        await Assert.That(refusal.Message).Contains("image.tag");
    }
}
