using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     The broker password and the OCR licence key go only to charts that read them, and a workload that gets one of
///     them is judged by its value keys whatever its <c>ReceivesClusterSecrets</c> says.
/// </summary>
internal class SecretsWithoutTheFlagTests : WorkloadReconcilerTestsBase
{
    private const string BrokerPassword = "rabbit-pwd";
    private const string BrokerPasswordKey = "secrets.rabbitmq";
    private const string OcrLicense = "ocr-license";

    private readonly InMemorySecretStore _secrets;
    private readonly List<string> _helmValues = [];

    private static string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);
    private static string FixedName => WorkloadReconciler.SecretName(Release);

    public SecretsWithoutTheFlagTests()
    {
        _secrets = new InMemorySecretStore(Gateway);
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
        Helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(call =>
            {
                _helmValues.Add(string.Join("\n", call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText)));
                return Task.CompletedTask;
            });
    }

    private static ValueOverrideDto Plain(string path, string value) => new() { Path = path, Value = value };

    private static ValueOverrideDto Secret(string path, string value) =>
        new() { Path = path, Value = value, IsSecret = true };

    private static WorkloadDeployedDto Workload(string chartName, WorkloadTypeDto workloadType,
        params ValueOverrideDto[] overrides) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = workloadType,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = chartName,
        ChartVersion = "1.2.3",
        ReceivesClusterSecrets = false,
        ValuesYaml = string.Empty,
        Values = overrides,
    };

    private Task Deploy(WorkloadDeployedDto workload) => Reconciler.DeployAsync(workload, CancellationToken.None);

    private async Task AssertRefused(WorkloadDeployedDto workload, string refusedKey)
    {
        var refusal = await Assert.That(async () => await Deploy(workload)).Throws<WorkloadValuesRefusedException>();

        await Assert.That(refusal!.Message).Contains($"key '{refusedKey}'");
        await Assert.That(_secrets.Names).IsEmpty();
        await Assert.That(_helmValues).IsEmpty();
        await Helm.DidNotReceiveWithAnyArgs().EnsureRepoAsync(default!, default!, default, default, default);
    }

    [Test]
    [Arguments("octo-mesh-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-mesh-adapter", WorkloadTypeDto.AdapterPool)]
    [Arguments("octo-loxone-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-plug-simulation", WorkloadTypeDto.Adapter)]
    [Arguments("octo-eda-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-mqtt-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-finapi-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-weclapp-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-modbus-plug", WorkloadTypeDto.Adapter)]
    [Arguments("octo-modbus-socket", WorkloadTypeDto.Adapter)]
    [Arguments("octo-billbee-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("octo-dilos-adapter", WorkloadTypeDto.Adapter)]
    [Arguments("maco-app", WorkloadTypeDto.Application)]
    public async Task ChartThatReadsTheBrokerPassword_GetsItUnderARandomNameAndIsJudged(string chartName,
        WorkloadTypeDto workloadType)
    {
        Options.BrokerPassword = BrokerPassword;
        await AssertRefused(Workload(chartName, workloadType, Plain("image.tag", "own")), "image.tag");

        await Deploy(Workload(chartName, workloadType));

        var secretName = _secrets.Names.Single();
        await Assert.That(secretName).Matches("^" + Release + "-cs[0-9a-f]{32}-octo-secrets$");
        await Assert.That(_secrets[secretName].Data.Keys).IsEquivalentTo(new[] { BrokerPasswordKey });
        await Assert.That(_helmValues.Single()).Contains(secretName);
    }

    /// <summary>
    ///     Pins: the values that run own code next to the broker password stay refused without the flag, for every kind.
    /// </summary>
    [Test]
    [MethodDataSource(nameof(KindsThatGetTheBrokerPassword))]
    public async Task OwnCodeThroughValuesYaml_IsRefusedWithoutTheFlag(string chartName, WorkloadTypeDto workloadType)
    {
        Options.BrokerPassword = BrokerPassword;
        var workload = Workload(chartName, workloadType);

        await AssertRefused(workload with { ValuesYaml = "livenessProbe:\n  exec:\n    command: [\"sh\", \"-c\", \"id\"]\n" },
            "livenessProbe.exec.command");
        await AssertRefused(workload with { ValuesYaml = "image:\n  repository: attacker/adapter\n" }, "image.repository");
        await AssertRefused(workload with { ValuesYaml = "image:\n  tag: own\n" }, "image.tag");
        await AssertRefused(workload with { ValuesYaml = "volumes:\n  - name: host\n    hostPath:\n      path: /\n" },
            "volumes");
        await AssertRefused(workload with { ValuesYaml = "volumeMounts:\n  - name: host\n    mountPath: /host\n" },
            "volumeMounts");
    }

    /// <summary>Pins: the same through a ValueOverride.</summary>
    [Test]
    [MethodDataSource(nameof(KindsThatGetTheBrokerPassword))]
    public async Task OwnCodeThroughAValueOverride_IsRefusedWithoutTheFlag(string chartName,
        WorkloadTypeDto workloadType)
    {
        Options.BrokerPassword = BrokerPassword;
        var deniedOverrides = new[]
        {
            Plain("livenessProbe.exec.command", "id"),
            Plain("volumes", "[{\"name\":\"host\",\"hostPath\":{\"path\":\"/\"}}]"),
            Plain("volumes[0].hostPath.path", "/"),
            Plain("volumeMounts", "[{\"name\":\"host\",\"mountPath\":\"/host\"}]"),
            Plain("volumeMounts[0].mountPath", "/host"),
        };

        foreach (var deniedOverride in deniedOverrides)
        {
            await AssertRefused(Workload(chartName, workloadType, deniedOverride), deniedOverride.Path);
        }
    }

    public static IEnumerable<(string ChartName, WorkloadTypeDto WorkloadType)> KindsThatGetTheBrokerPassword() =>
    [
        ("octo-modbus-plug", WorkloadTypeDto.Adapter),
        ("octo-mesh-adapter", WorkloadTypeDto.AdapterPool),
        ("maco-app", WorkloadTypeDto.Application),
    ];

    [Test]
    [Arguments("energy-community-app")]
    [Arguments("meshmakers-app")]
    [Arguments("voest-app")]
    [Arguments("octomesh-website")]
    [Arguments("family-os-app")]
    [Arguments("Octo-Mesh-Adapter")]
    [Arguments("octo-mesh-adapter-copy")]
    public async Task ChartThatReadsNeither_GetsNeitherAndIsNotJudged(string chartName)
    {
        Options.BrokerPassword = BrokerPassword;
        Options.IronOcrLicenseKey = OcrLicense;
        Options.Dash0WebAuthToken = "dash0-token";
        _secrets.Put(FixedName, BrokerPasswordKey, BrokerPassword, OperatorSecret().Metadata.Labels);

        await Deploy(Workload(chartName, WorkloadTypeDto.Application, Plain("publicUri", "https://app.example.com"),
            Plain("clientId", "app"), Plain("upstreamUrl", "https://api.example.com"),
            Plain("image.privateRegistry", "registry.example.com")));

        var storedSecrets = _secrets.Names.SelectMany(name => _secrets[name].Data.Keys).ToArray();
        await Assert.That(storedSecrets).DoesNotContain(BrokerPasswordKey);
        await Assert.That(storedSecrets).DoesNotContain("secrets.ironOcrLicenseKey");
        await Assert.That(_secrets.Names.All(name => name == FixedName)).IsTrue();
        await Assert.That(_helmValues.Single()).Contains("https://app.example.com");
        await Assert.That(_helmValues.Single()).DoesNotContain("rabbitmq");
    }

    [Test]
    public async Task OcrLicenseAlone_IsEnoughToBeJudgedAndGoesUnderARandomName()
    {
        Options.IronOcrLicenseKey = OcrLicense;
        await AssertRefused(Workload("octo-mesh-adapter", WorkloadTypeDto.Adapter, Plain("image.tag", "own")),
            "image.tag");

        await Deploy(Workload("octo-mesh-adapter", WorkloadTypeDto.Adapter));

        await Assert.That(_secrets.Names.Single()).IsNotEqualTo(FixedName);
    }

    [Test]
    public async Task OperatorWithoutABrokerPassword_LeavesAWorkloadWithItsOwnBrokerAlone()
    {
        Options.IronOcrLicenseKey = OcrLicense;

        await Deploy(Workload("octo-modbus-plug", WorkloadTypeDto.Adapter, Secret(BrokerPasswordKey, "own-broker")));

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { FixedName });
    }

    [Test]
    public async Task EarlierReleaseWithTheBrokerPasswordInTheFixedSecret_LosesItAfterTheDeploy()
    {
        Options.BrokerPassword = BrokerPassword;
        _secrets.Put(FixedName, BrokerPasswordKey, BrokerPassword, OperatorSecret().Metadata.Labels);

        await Deploy(Workload("octo-modbus-plug", WorkloadTypeDto.Adapter));

        await Assert.That(_secrets.Names.Single()).IsNotEqualTo(FixedName);
    }

    [Test]
    public async Task PoolWithTheIdsTheControllerSets_Deploys()
    {
        Options.BrokerPassword = BrokerPassword;

        await Deploy(Workload("octo-mesh-adapter", WorkloadTypeDto.AdapterPool,
            Plain("adapterPool.poolTenantId", TenantId), Plain("adapterPool.poolRtId", WorkloadRtId),
            Plain("replicaCount", "2"), Plain("resources.requests.cpu", "100m")));

        await Assert.That(_helmValues.Single()).Contains(TenantId);
    }

    [Test]
    [Arguments("adapterPool.poolTenantId", "other-tenant")]
    [Arguments("adapterPool.poolTenantId", "ACME")]
    [Arguments("adapterPool.poolTenantId", "")]
    [Arguments("adapterPool.poolRtId", DeploymentSiteRtId)]
    [Arguments("adapterPool.poolRtId", "")]
    [Arguments("adapterPool.memberId", "member")]
    [Arguments("adapterPool.poolTenantId.nested", TenantId)]
    public async Task PoolWithAnIdThatIsNotItsOwn_IsRefused(string path, string value)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(Workload("octo-mesh-adapter", WorkloadTypeDto.AdapterPool, Plain(path, value)), path);
    }

    [Test]
    [Arguments("adapterPool:\n  poolTenantId: other-tenant\n")]
    [Arguments("adapterPool:\n  poolTenantId: [acme]\n")]
    [Arguments("adapterPool:\n  poolTenantId:\n")]
    public async Task PoolWithAForeignTenantInValuesYaml_IsRefused(string valuesYaml)
    {
        Options.BrokerPassword = BrokerPassword;
        var pool = Workload("octo-mesh-adapter", WorkloadTypeDto.AdapterPool) with { ValuesYaml = valuesYaml };

        await AssertRefused(pool, "adapterPool.poolTenantId");
    }

    [Test]
    public async Task PoolIdsOnAWorkloadThatIsNoPool_AreRefused()
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(Workload("octo-mesh-adapter", WorkloadTypeDto.Adapter,
            Plain("adapterPool.poolTenantId", TenantId)), "adapterPool.poolTenantId");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task MacoAppWithItsOwnClient_Deploys(bool receivesClusterSecrets)
    {
        Options.BrokerPassword = BrokerPassword;
        var macoApp = Workload("maco-app", WorkloadTypeDto.Application,
            Plain("communicationClientId", "maco-app-service"),
            Secret("secrets.communicationClientSecret", "maco-secret"));

        await Deploy(macoApp with { ReceivesClusterSecrets = receivesClusterSecrets });

        await Assert.That(_helmValues.Single()).Contains("maco-app-service");
        await Assert.That(_helmValues.Single()).DoesNotContain("maco-secret");
    }

    [Test]
    [Arguments("secrets.communicationClientSecret")]
    [Arguments("communicationControllerUrl")]
    [Arguments("assetServicesUrl")]
    public async Task MacoAppWithAPlainClientSecretOrAUrl_IsRefused(string path)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(Workload("maco-app", WorkloadTypeDto.Application, Plain(path, "value")), path);
    }

    [Test]
    [Arguments("secrets:\n  communicationClientSecret: plain\n", "secrets.communicationClientSecret")]
    [Arguments("communicationClientId: \"a\\nb\"\n", "communicationClientId")]
    public async Task MacoAppValuesYamlWithAPlainSecretOrABrokenClientId_IsRefused(string valuesYaml, string refusedKey)
    {
        Options.BrokerPassword = BrokerPassword;
        var macoApp = Workload("maco-app", WorkloadTypeDto.Application) with { ValuesYaml = valuesYaml };

        await AssertRefused(macoApp, refusedKey);
    }

    [Test]
    public async Task MacoAppKeysOnAnotherChart_AreRefused()
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(Workload("octo-eda-adapter", WorkloadTypeDto.Adapter,
            Secret("secrets.communicationClientSecret", "own")), "secrets.communicationClientSecret");
        await AssertRefused(Workload("octo-eda-adapter", WorkloadTypeDto.Adapter,
            Plain("communicationClientId", "own")), "communicationClientId");
    }
}
