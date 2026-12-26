using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     The two openings of <see cref="WorkloadTenantValueKeys" /> for workloads that receive cluster secrets (AB#10774,
///     the false refusals of adapter CD 177805): the LLM gateway URL in a strict shape, and an image repository the
///     cluster lists for exactly the workload's tenant, with a plain tag. Every abuse case stays refused before any
///     secret, repository or helm run.
/// </summary>
internal class TenantValueKeysExceptionsTests : WorkloadReconcilerTestsBase
{
    private const string ListedRepository = "meshmakers/fda-seen-adapter";

    private static WorkloadDeployedDto AdapterDto(string valuesYaml = "", IReadOnlyList<ValueOverrideDto>? overrides = null,
        string tenantId = TenantId) => new()
    {
        TenantId = tenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "octo-mesh-adapter",
        ChartVersion = "1.2.3",
        ReceivesClusterSecrets = true,
        ValuesYaml = valuesYaml,
        Values = overrides ?? Array.Empty<ValueOverrideDto>(),
    };

    private static ValueOverrideDto[] Overrides(params (string Path, string Value)[] entries) =>
        entries.Select(entry => new ValueOverrideDto { Path = entry.Path, Value = entry.Value }).ToArray();

    private void ListImageFor(string tenantId, string repository = ListedRepository) =>
        AllowList.ClusterSecretTenantImages.Add(new WorkloadAllowListTenantImageOptions
        {
            TenantId = tenantId,
            Repository = repository,
        });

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

    private async Task AssertDeploys(WorkloadDeployedDto dto)
    {
        RenderAdapter();

        await Reconciler.DeployAsync(dto, CancellationToken.None);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    private async Task AssertRefusedBeforeAnything(WorkloadDeployedDto dto, string refusedText)
    {
        RenderAdapter();

        var refusal = await Assert.That(async () => await Reconciler.DeployAsync(dto, CancellationToken.None))
            .Throws<WorkloadValuesRefusedException>();

        await Assert.That(refusal!.Message).Contains(refusedText);
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().EnsureRepoAsync(default!, default!, default, default, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    // --- llmGatewayUrl (ai-sandbox) ---------------------------------------------------------------------------

    [Test]
    [Arguments("https://ai-services.test-2.mm.cloud")]
    [Arguments("http://octo-ai-services.octo.svc.cluster.local:5020/")]
    [Arguments("https://ai.example.com/gateway/v1")]
    public async Task LlmGatewayUrl_AsValueOverride_Deploys(string url) =>
        await AssertDeploys(AdapterDto(overrides: Overrides(("llmGatewayUrl", url))));

    [Test]
    public async Task LlmGatewayUrl_InValuesYaml_Deploys() =>
        await AssertDeploys(AdapterDto("llmGatewayUrl: https://ai-services.test-2.mm.cloud\n"));

    [Test]
    [Arguments("https://user:password@ai.example.com")]
    [Arguments("https://ai.example.com@attacker.example")]
    [Arguments("https://ai.example.com/?redirect=x")]
    [Arguments("https://ai.example.com/#fragment")]
    [Arguments("file:///var/run/secrets/kubernetes.io/serviceaccount/token")]
    [Arguments("ftp://ai.example.com")]
    [Arguments("ai.example.com")]
    [Arguments("https://ai.example.com/ x")]
    [Arguments("https://ai.example.com/\"quoted\"")]
    [Arguments("https://ai.example.com/$(id)")]
    [Arguments("https://ai.example.com\nhttps://attacker.example")]
    public async Task LlmGatewayUrl_OfAnotherShape_IsRefusedBeforeAnything(string url) =>
        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("llmGatewayUrl", url))),
            "value of key 'llmGatewayUrl' is not an absolute http(s) URL");

    [Test]
    public async Task LlmGatewayUrl_AsAMapping_IsRefusedBeforeAnything() =>
        await AssertRefusedBeforeAnything(AdapterDto("llmGatewayUrl:\n  valueFrom: x\n"), "llmGatewayUrl");

    [Test]
    public async Task LlmGatewayUrl_SecretFlagged_IsRefusedBeforeAnything() =>
        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: [new ValueOverrideDto { Path = "llmGatewayUrl", Value = "https://a.example", IsSecret = true }]),
            "secret-flagged");

    // --- image of a listed tenant (fda-seen) -------------------------------------------------------------------

    [Test]
    public async Task ListedRepositoryAndPlainTag_AsValueOverrides_Deploy()
    {
        ListImageFor(TenantId);

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", ListedRepository),
            ("image.tag", "0.1.2612.1801-main"))));
    }

    [Test]
    public async Task ListedRepositoryAndPlainTag_InValuesYaml_Deploy()
    {
        ListImageFor(TenantId);

        await AssertDeploys(AdapterDto($"image:\n  repository: {ListedRepository}\n  tag: \"3.4.1\"\n"));
    }

    [Test]
    public async Task ListedTenantIdInAnotherCase_StillMatches()
    {
        ListImageFor(TenantId.ToUpperInvariant());

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", ListedRepository))));
    }

    [Test]
    public async Task AnotherTenantNamingTheListedRepository_IsRefusedBeforeAnything()
    {
        ListImageFor("fda-seen");

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", ListedRepository), ("image.tag", "1"))),
            "ValueOverride key 'image.repository'");
    }

    [Test]
    [Arguments("meshmakers/octo-mesh-adapter-evil")]
    [Arguments("attacker/fda-seen-adapter")]
    [Arguments("docker.io/meshmakers/fda-seen-adapter")]
    [Arguments("attacker.example/meshmakers/fda-seen-adapter")]
    [Arguments("meshmakers/fda-seen-adapter:latest")]
    [Arguments("meshmakers/fda-seen-adapter@sha256:0123")]
    [Arguments("Meshmakers/fda-seen-adapter")]
    [Arguments("")]
    public async Task ListedTenantNamingAnotherRepository_IsRefusedBeforeAnything(string repository)
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", repository), ("image.tag", "1"))),
            "is not an image repository the cluster lists for this tenant");
    }

    [Test]
    public async Task ListedRepositoryInOneSourceAndAnotherInTheOther_IsRefusedBeforeAnything()
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto($"image:\n  repository: {ListedRepository}\n",
                Overrides(("image.repository", "attacker/adapter"))),
            "ValueOverride value of key 'image.repository'");
    }

    [Test]
    [Arguments("1.0@sha256:0123456789abcdef")]
    [Arguments("@sha256:0123456789abcdef")]
    [Arguments("a/b")]
    [Arguments("1.0:latest")]
    [Arguments("-leading-dash")]
    [Arguments(".leading-dot")]
    [Arguments("tag with blank")]
    [Arguments("x\ny")]
    public async Task TagOfAnotherShape_IsRefusedBeforeAnything(string tag)
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", ListedRepository), ("image.tag", tag))),
            "image.tag");
    }

    [Test]
    public async Task TagLongerThan128Characters_IsRefusedBeforeAnything()
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", ListedRepository), ("image.tag", new string('a', 129)))),
            "is not a plain image tag");
    }

    [Test]
    public async Task TagWithoutTheListedRepository_IsRefusedBeforeAnything()
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.tag", "0.0.1-old"))),
            "is set without an image.repository the cluster lists");
    }

    [Test]
    [Arguments("image.privateRegistry", "attacker.example")]
    [Arguments("image.registry", "attacker.example")]
    [Arguments("image.pullPolicy", "Always")]
    [Arguments("image.digest", "sha256:0123")]
    [Arguments("command", "sh")]
    [Arguments("args", "-c")]
    [Arguments("livenessProbe.exec.command", "id")]
    [Arguments("volumes", "x")]
    public async Task OtherImageOrCodeKeys_StayRefusedForAListedTenant(string path, string value)
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", ListedRepository), (path, value))),
            $"key '{path}'");
    }

    [Test]
    public async Task RegistryInValuesYaml_StaysRefusedForAListedTenant()
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(
            AdapterDto($"image:\n  privateRegistry: attacker.example\n  repository: {ListedRepository}\n"),
            "image.privateRegistry");
    }

    [Test]
    public async Task ImageRepositoryAsAMapping_IsRefusedBeforeAnything()
    {
        ListImageFor(TenantId);

        await AssertRefusedBeforeAnything(AdapterDto("image:\n  repository:\n    a: b\n"),
            "is not an image repository the cluster lists for this tenant");
    }

    [Test]
    public async Task WithoutAnyEntry_EveryImageKeyIsRefusedAsBefore() =>
        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", ListedRepository), ("image.tag", "1"))),
            "ValueOverride key 'image.tag'");

    // --- AB#11745: a listed repository with a registry host (DILOS adapter of a tenant on a private registry) ----

    private const string Acr = "salzburgdev.azurecr.io";
    private const string HostRepository = Acr + "/meshmakers/octo-dilos-adapter";

    private void ListHostRepositoryWithBareRegistry()
    {
        ListImageFor(TenantId, HostRepository);
        AllowList.ImageRegistries.Add(Acr);
    }

    [Test]
    public async Task ListedHostRepository_InValuesYaml_Deploys() // R1
    {
        ListHostRepositoryWithBareRegistry();

        await AssertDeploys(AdapterDto($"image:\n  repository: {HostRepository}\n"));
    }

    [Test]
    public async Task ListedHostRepositoryAndPlainTag_AsValueOverrides_Deploy() // R1
    {
        ListHostRepositoryWithBareRegistry();

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", HostRepository),
            ("image.tag", "3.5.106"))));
    }

    [Test]
    public async Task HostRepositoryWhileOnlyTheHostLessOneIsListed_IsRefusedBeforeAnything() // R2
    {
        ListImageFor(TenantId, "meshmakers/octo-dilos-adapter");
        AllowList.ImageRegistries.Add(Acr);

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.repository", HostRepository))),
            "is not an image repository the cluster lists for this tenant");
    }

    [Test]
    public async Task HostLessRepositoryWhileOnlyTheHostOneIsListed_IsRefusedBeforeAnything()
    {
        ListHostRepositoryWithBareRegistry();

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", "meshmakers/octo-dilos-adapter"))),
            "is not an image repository the cluster lists for this tenant");
    }

    [Test]
    [Arguments("")] // R3: no registry listed
    [Arguments("other.azurecr.io")]
    [Arguments(Acr + "/meshmakers")] // an entry with a path qualifies no host
    [Arguments("azurecr.io")]
    [Arguments(Acr + ".evil.com")]
    public async Task ListedHostRepositoryWithoutItsBareRegistry_IsRefusedBeforeAnything(string registry)
    {
        ListImageFor(TenantId, HostRepository);
        if (registry.Length > 0)
        {
            AllowList.ImageRegistries.Add(registry);
        }

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.repository", HostRepository))),
            "ValueOverride key 'image.repository'");
    }

    [Test]
    public async Task ListedHostRepositoryWithOperatorImageRegistrySet_IsRefusedBeforeAnything() // R4
    {
        ListHostRepositoryWithBareRegistry();
        Options.ImageRegistry = Acr;

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.repository", HostRepository))),
            "ValueOverride key 'image.repository'");
    }

    [Test]
    public async Task HostLessListedRepositoryWithOperatorImageRegistrySet_StillDeploys()
    {
        ListImageFor(TenantId);
        Options.ImageRegistry = "docker.mm.cloud";

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", ListedRepository))));
    }

    [Test]
    [Arguments("image:\n  privateRegistry: salzburgdev.azurecr.io\n  repository: meshmakers/octo-dilos-adapter\n")] // R5
    [Arguments("image:\n  privateRegistry: salzburgdev.azurecr.io\n  repository: salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter\n")]
    [Arguments("image:\n  privateRegistry: \"\"\n  repository: salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter\n")]
    public async Task PrivateRegistryNextToAListedHostRepository_StaysRefused(string valuesYaml)
    {
        ListHostRepositoryWithBareRegistry();

        await AssertRefusedBeforeAnything(AdapterDto(valuesYaml), "image.privateRegistry");
    }

    [Test]
    public async Task AnotherTenantNamingTheListedHostRepository_IsRefusedBeforeAnything() // R6
    {
        ListImageFor("lkv", HostRepository);
        AllowList.ImageRegistries.Add(Acr);

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.repository", HostRepository))),
            "ValueOverride key 'image.repository'");
    }

    [Test]
    [Arguments("SALZBURGDEV.AZURECR.IO/meshmakers/octo-dilos-adapter")] // R7
    [Arguments("Salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter")]
    [Arguments("salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter/")]
    [Arguments(" salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter")]
    [Arguments("index.docker.io/meshmakers/octo-dilos-adapter")]
    [Arguments("salzburgdev.azurecr.io:443/meshmakers/octo-dilos-adapter")]
    [Arguments("salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter:latest")]
    public async Task VariantOfTheListedHostRepository_IsRefusedBeforeAnything(string repository)
    {
        ListHostRepositoryWithBareRegistry();

        await AssertRefusedBeforeAnything(AdapterDto(overrides: Overrides(("image.repository", repository))),
            "is not an image repository the cluster lists for this tenant");
    }

    [Test]
    public async Task UpperCaseHostEntry_OpensNoTenantValue()
    {
        // An entry the start refuses (upper-case host) never opens a tenant value, even when it got into the options.
        ListImageFor(TenantId, "SALZBURGDEV.AZURECR.IO/meshmakers/octo-dilos-adapter");
        AllowList.ImageRegistries.Add(Acr);

        await AssertRefusedBeforeAnything(
            AdapterDto(overrides: Overrides(("image.repository", "SALZBURGDEV.AZURECR.IO/meshmakers/octo-dilos-adapter"))),
            "ValueOverride key 'image.repository'");
    }

    [Test]
    public async Task WorkloadWithoutClusterSecrets_IsNotJudged() // R8
    {
        var dto = AdapterDto(overrides: Overrides(("image.repository", HostRepository), ("image.privateRegistry", Acr))) with
        {
            ReceivesClusterSecrets = false,
            ChartName = "plain-app", // reads neither the broker password nor the OCR licence key
        };

        await Assert.That(WorkloadTenantValueKeys.Violations(dto, Options, AllowList)).IsEmpty();
    }

    // --- AB#11745, Tyr's case of PR #72: a chart whose own values default image.privateRegistry (octo-dilos-adapter
    // has its own chart) would put that registry in front of the listed host. The operator passes the key empty with
    // --set, which beats the chart default and every values file, so the pod runs exactly the listed repository.

    private Task InstalledWithPrivateRegistry(string? expected) =>
        Helm.Received(1).UpgradeInstallAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(setValues => expected == null
                ? !setValues.ContainsKey(WorkloadTenantValueKeys.ImagePrivateRegistryKey)
                : setValues.ContainsKey(WorkloadTenantValueKeys.ImagePrivateRegistryKey) &&
                  setValues[WorkloadTenantValueKeys.ImagePrivateRegistryKey] == expected),
            Arg.Any<string?>(), Arg.Any<CancellationToken>(), Arg.Any<bool>());

    private Task RenderedWithPrivateRegistry(string expected) =>
        Helm.Received(1).UpgradeInstallDryRunAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Is<IReadOnlyDictionary<string, string>>(setValues =>
                setValues.ContainsKey(WorkloadTenantValueKeys.ImagePrivateRegistryKey) &&
                setValues[WorkloadTenantValueKeys.ImagePrivateRegistryKey] == expected),
            Arg.Any<CancellationToken>());

    [Test]
    public async Task ListedHostRepositoryInValuesYaml_PassesAnEmptyPrivateRegistry()
    {
        ListHostRepositoryWithBareRegistry();

        await AssertDeploys(AdapterDto($"image:\n  repository: {HostRepository}\n  tag: \"3.5.106\"\n"));

        await RenderedWithPrivateRegistry(string.Empty);
        await InstalledWithPrivateRegistry(string.Empty);
    }

    [Test]
    public async Task ListedHostRepositoryAsValueOverride_PassesAnEmptyPrivateRegistry()
    {
        ListHostRepositoryWithBareRegistry();

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", HostRepository),
            ("image.tag", "3.5.106"))));

        await RenderedWithPrivateRegistry(string.Empty);
        await InstalledWithPrivateRegistry(string.Empty);
    }

    [Test]
    public async Task HostLessListedRepository_PassesNoPrivateRegistry()
    {
        // Regression: a host-less entry keeps the cluster registry the chart or the operator context puts in front.
        ListImageFor(TenantId);
        AllowList.ImageRegistries.Add(Acr);

        await AssertDeploys(AdapterDto(overrides: Overrides(("image.repository", ListedRepository))));

        await InstalledWithPrivateRegistry(null);
    }

    [Test]
    public async Task HostEntryListedButNotNamed_PassesNoPrivateRegistry()
    {
        // The chart's own image stays as it is when the workload does not name the listed host repository.
        ListHostRepositoryWithBareRegistry();

        await AssertDeploys(AdapterDto("resources:\n  limits:\n    cpu: 500m\n"));

        await InstalledWithPrivateRegistry(null);
    }

    [Test]
    public async Task WorkloadWithoutClusterSecrets_GetsNoForcedPrivateRegistry()
    {
        ListHostRepositoryWithBareRegistry();
        var dto = AdapterDto(overrides: Overrides(("image.repository", HostRepository))) with
        {
            ReceivesClusterSecrets = false,
            ChartName = "plain-app",
        };

        await Assert.That(WorkloadTenantValueKeys.NamesListedHostRepository(dto, Options, AllowList)).IsFalse();
    }
}
