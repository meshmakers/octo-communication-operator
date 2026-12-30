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
    [Arguments("till-adapter", WorkloadTypeDto.Adapter)]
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
        ("till-adapter", WorkloadTypeDto.Adapter),
    ];

    [Test]
    [Arguments("energy-community-app")]
    [Arguments("meshmakers-app")]
    [Arguments("voest-app")]
    [Arguments("octomesh-website")]
    [Arguments("family-os-app")]
    [Arguments("Octo-Mesh-Adapter")]
    [Arguments("Till-Adapter")]
    [Arguments("till-app")]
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

    // --- till-adapter (AB#11867) ------------------------------------------------------------------------------

    private const string TillAdapterSiteValues = """
                                                 settings:
                                                   Till:
                                                     Signing:
                                                       till-signing:
                                                         Address: "http://acme-sim.octo.svc.cluster.local:5899/"
                                                         CashBoxId: 5f1c8c1e-0000-4000-8000-000000000001
                                                     Upload:
                                                       receipts-centre:
                                                         Address: "http://mesh.octo.svc.cluster.local:5020/acme/v1/receipts"
                                                         TokenAddress: "https://connect.example.com/connect/token"
                                                         ClientId: till-site-shop-1
                                                         TenantId: acme
                                                         SiteId: shop-1
                                                     Orders:
                                                       ReferencePrefix: SHP1-
                                                     CardTerminal:
                                                       Mode: Approve
                                                       Delay: "00:00:02.5"
                                                 """;

    private static readonly string[] TillAdapterSecretKeys =
    [
        "tillSecrets.Adapter__HttpTrigger__SiteToken",
        "tillSecrets.Till__Signing__till-signing__AccessToken",
        "tillSecrets.Till__Upload__receipts-centre__ClientSecret",
        "tillSecrets.offline-configuration-key",
    ];

    private static WorkloadDeployedDto TillAdapter(params ValueOverrideDto[] overrides) =>
        Workload("till-adapter", WorkloadTypeDto.Adapter, overrides);

    [Test]
    public async Task TillAdapterWithItsSiteSettingsAndSecrets_DeploysWithTheBrokerPassword()
    {
        Options.BrokerPassword = BrokerPassword;
        var overrides = TillAdapterSecretKeys.Select(key => Secret(key, "till-secret-value")).ToArray();

        await Deploy(TillAdapter(overrides) with { ValuesYaml = TillAdapterSiteValues });

        await Assert.That(_secrets[_secrets.Names.Single()].Data.Keys)
            .IsEquivalentTo(TillAdapterSecretKeys.Append(BrokerPasswordKey));
        await Assert.That(_helmValues.Single()).Contains("SHP1-");
        await Assert.That(_helmValues.Single()).DoesNotContain("till-secret-value");
        await Assert.That(_helmValues.Single()).DoesNotContain(BrokerPassword);
    }

    /// <summary>Abuse: the adapter logs on to a broker of the tenant's choice and hands it the password.</summary>
    [Test]
    [Arguments("settings.Adapter.BrokerHost")]
    [Arguments("settings.Adapter.BrokerPort")]
    [Arguments("settings.Adapter.BrokerVirtualHost")]
    [Arguments("settings.Adapter.BrokerUserName")]
    [Arguments("settings.adapter.brokerhost")]
    [Arguments("settings.Adapter:BrokerHost")]
    [Arguments("settings.Adapter.CommunicationControllerServicesUri")]
    [Arguments("settings.Adapter.IssuerUri")]
    [Arguments("clusterDependencies.rabbitMqHost")]
    [Arguments("clusterDependencies.rabbitMqUser")]
    [Arguments("broker.port")]
    [Arguments("broker.virtualHost")]
    [Arguments("extraEnv.OCTO_ADAPTER__BROKERHOST")]
    [Arguments("hostAliases[0].ip")]
    [Arguments("hostNetwork")]
    public async Task TillAdapterWithARedirectedBroker_IsRefused(string path)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(TillAdapter(Plain(path, "attacker.example")), path);
    }

    /// <summary>Abuse: the same in ValuesYaml, nested, as one configuration key, and as a whole map.</summary>
    [Test]
    [Arguments("settings:\n  Adapter:\n    BrokerHost: attacker.example\n", "settings.Adapter.BrokerHost")]
    [Arguments("settings:\n  \"Adapter:BrokerHost\": attacker.example\n", "settings.Adapter:BrokerHost")]
    [Arguments("settings:\n  Till: &t\n    Orders: {}\n  Adapter: *t\n", "settings.Adapter.Orders")]
    [Arguments("clusterDependencies:\n  rabbitMqHost: attacker.example\n", "clusterDependencies.rabbitMqHost")]
    [Arguments("extraEnv:\n  OCTO_ADAPTER__BROKERHOST: attacker.example\n", "extraEnv.OCTO_ADAPTER__BROKERHOST")]
    [Arguments("hostAliases:\n  - ip: 203.0.113.1\n    hostnames: [rabbitmq]\n", "hostAliases")]
    public async Task TillAdapterValuesYamlWithARedirectedBroker_IsRefused(string valuesYaml, string refusedKey)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(TillAdapter() with { ValuesYaml = valuesYaml }, refusedKey);
    }

    /// <summary>
    ///     Abuse: a file of the secrets directory is a configuration key as well and wins over the environment, so only
    ///     the four known files may be set, and no secret of the operator may be replaced.
    /// </summary>
    [Test]
    [Arguments("tillSecrets.Adapter__BrokerHost")]
    [Arguments("tillSecrets.Adapter__BrokerPassword")]
    [Arguments("tillSecrets.adapter__brokerhost")]
    [Arguments("tillSecrets.Till__Signing__till-signing__CashBoxIdFile")]
    [Arguments("tillSecrets.till-staff.json")]
    [Arguments("tillSecrets")]
    [Arguments("secrets.rabbitmq")]
    [Arguments("secrets.rootCa")]
    [Arguments("settings.Till.Orders.ReferencePrefix")]
    public async Task TillAdapterWithAnotherSecretOverride_IsRefused(string path)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(TillAdapter(Secret(path, "attacker.example")), path);
        await Assert.That(_helmValues).IsEmpty();
    }

    /// <summary>Abuse: a setting that names a file makes the adapter send /proc/self/environ to the signing address.</summary>
    [Test]
    [Arguments("settings.Till.Signing.till-signing.CashBoxIdFile")]
    [Arguments("settings.Till.Signing.till-signing.AccessTokenFile")]
    [Arguments("settings.Till.Signing.till-signing.PosSystemIdFile")]
    [Arguments("settings.Till.Signing.till-signing:CashBoxIdFile")]
    [Arguments("settings.Till.Signing.other.CashBoxIdFile")]
    [Arguments("settings.Till.Signing.other.Address")]
    [Arguments("settings.Till.Signing.till-signing.AccessToken")]
    [Arguments("settings.Till.Upload.receipts-centre.ClientSecret")]
    [Arguments("settings.Till.ReceiptStore.FilePath")]
    [Arguments("settings.Till.SecretsDirectory")]
    [Arguments("settings.Till.SettingsDirectory")]
    [Arguments("settings.Till")]
    [Arguments("settings")]
    [Arguments("logging.Logging.LogLevel.Default")]
    [Arguments("persistence.enabled")]
    [Arguments("podAnnotations.a")]
    [Arguments("image.pullPolicy")]
    public async Task TillAdapterWithAnyOtherKey_IsRefused(string path)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(TillAdapter(Plain(path, "/proc/self/environ")), path);
    }

    [Test]
    [Arguments("settings.Till.Signing.till-signing.Address", "file:///proc/self/environ")]
    [Arguments("settings.Till.Signing.till-signing.Address", "http://user:password@sim.example")]
    [Arguments("settings.Till.Signing.till-signing.CashBoxId", "/proc/self/environ")]
    [Arguments("settings.Till.Signing.till-signing.CashBoxId", "a\nb")]
    [Arguments("settings.Till.Upload.receipts-centre.Address", "ftp://mesh.example")]
    [Arguments("settings.Till.Upload.receipts-centre.TokenAddress", "https://connect.example.com/token?x=1")]
    [Arguments("settings.Till.Upload.receipts-centre.ClientId", "a b")]
    [Arguments("settings.Till.Upload.receipts-centre.TenantId", "acme/other")]
    [Arguments("settings.Till.Upload.receipts-centre.SiteId", "{{ x }}")]
    [Arguments("settings.Till.Orders.ReferencePrefix", "SHP1- ")]
    [Arguments("settings.Till.CardTerminal.Mode", "Approve\nx: y")]
    [Arguments("settings.Till.CardTerminal.Delay", "2.5 s")]
    [Arguments("settings.Till.CardTerminal.Delay", "00:00:02.5\n")]
    public async Task TillAdapterWithASiteSettingOfAnotherShape_IsRefused(string path, string value)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(TillAdapter(Plain(path, value)), path);
    }

    [Test]
    public async Task TillAdapterSecretsAsPlainValues_AreRefused()
    {
        Options.BrokerPassword = BrokerPassword;
        foreach (var key in TillAdapterSecretKeys)
        {
            await AssertRefused(TillAdapter(Plain(key, "plain")), key);

            var fileName = key["tillSecrets.".Length..];
            await AssertRefused(TillAdapter() with { ValuesYaml = $"tillSecrets:\n  {fileName}: plain\n" }, key);
            await AssertRefused(TillAdapter() with
            {
                ValuesYaml = $"tillSecrets:\n  {fileName}:\n    valueFrom:\n      secretKeyRef:\n        name: other\n        key: k\n"
            }, key);
        }
    }

    [Test]
    [Arguments("octo-mesh-adapter")]
    [Arguments("octo-modbus-plug")]
    [Arguments("maco-app")]
    public async Task TillAdapterKeysOnAnotherChart_AreRefused(string chartName)
    {
        Options.BrokerPassword = BrokerPassword;

        await AssertRefused(Workload(chartName, WorkloadTypeDto.Adapter,
            Plain("settings.Till.Orders.ReferencePrefix", "SHP1-")), "settings.Till.Orders.ReferencePrefix");
        await AssertRefused(Workload(chartName, WorkloadTypeDto.Adapter, Secret(TillAdapterSecretKeys[0], "own")),
            TillAdapterSecretKeys[0]);
    }
}
