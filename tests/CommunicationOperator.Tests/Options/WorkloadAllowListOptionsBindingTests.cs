using Meshmakers.Octo.Communication.Operator.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Tests.Options;

/// <summary>
/// AB#10274 piece C, abuse case 12: the operator reads the controller's section and variable names; only a missing
/// mode means Audit, any other value than Audit or Enforce stops the start.
/// </summary>
internal class WorkloadAllowListOptionsBindingTests
{
    private static WorkloadAllowListOptions Resolve(Dictionary<string, string?> values)
    {
        // The same source the operator host adds: OCTO_-prefixed variables with the prefix stripped (Program.cs).
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection().AddWorkloadAllowList(configuration).BuildServiceProvider();
        return services.GetRequiredService<IOptions<WorkloadAllowListOptions>>().Value;
    }

    [Test]
    public async Task NoValues_IsAuditWithEmptyLists()
    {
        var options = Resolve([]);

        await Assert.That(options.Mode).IsEqualTo(WorkloadAllowListMode.Audit);
        await Assert.That(options.HelmRepositories).IsEmpty();
        await Assert.That(options.ImageRegistries).IsEmpty();
        await Assert.That(options.ClusterScopedCharts).IsEmpty();
    }

    [Test]
    public async Task ControllerVariableNames_BindAllKeys()
    {
        var options = Resolve(new Dictionary<string, string?>
        {
            ["WorkloadAllowList:Mode"] = "Enforce",
            ["WorkloadAllowList:HelmRepositories:0"] = "https://meshmakers.github.io/charts",
            ["WorkloadAllowList:ImageRegistries:0"] = "docker.io/meshmakers",
            ["WorkloadAllowList:ClusterScopedCharts:0:RepositoryUrl"] = "https://meshmakers.github.io/apps",
            ["WorkloadAllowList:ClusterScopedCharts:0:ChartName"] = "platform-crds",
            // The controller-only key is accepted and ignored.
            ["WorkloadAllowList:ClusterSecretCharts:0:ChartName"] = "energy-community",
        });

        await Assert.That(options.Mode).IsEqualTo(WorkloadAllowListMode.Enforce);
        await Assert.That(options.HelmRepositories).IsEquivalentTo(["https://meshmakers.github.io/charts"]);
        await Assert.That(options.ImageRegistries).IsEquivalentTo(["docker.io/meshmakers"]);
        await Assert.That(options.ClusterScopedCharts[0].ChartName).IsEqualTo("platform-crds");
    }

    [Test]
    public async Task OctoPrefixedEnvironmentVariable_ReachesTheSection()
    {
        Environment.SetEnvironmentVariable("OCTO_WORKLOADALLOWLIST__IMAGEREGISTRIES__0", "docker.mm.cloud");
        try
        {
            var configuration = new ConfigurationBuilder().AddEnvironmentVariables(prefix: "OCTO_").Build();
            var options = new ServiceCollection().AddWorkloadAllowList(configuration).BuildServiceProvider()
                .GetRequiredService<IOptions<WorkloadAllowListOptions>>().Value;

            await Assert.That(options.ImageRegistries).IsEquivalentTo(["docker.mm.cloud"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OCTO_WORKLOADALLOWLIST__IMAGEREGISTRIES__0", null);
        }
    }

    [Test]
    [Arguments("Audit", WorkloadAllowListMode.Audit)]
    [Arguments(" enforce ", WorkloadAllowListMode.Enforce)]
    [Arguments("ENFORCE", WorkloadAllowListMode.Enforce)]
    public async Task ValidMode_Binds(string text, WorkloadAllowListMode expected)
    {
        var options = Resolve(new Dictionary<string, string?> { ["WorkloadAllowList:Mode"] = text });

        await Assert.That(options.Mode).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Enforcee")]
    [Arguments("")]
    [Arguments("0")]
    [Arguments("1")]
    [Arguments("false")]
    [Arguments("LogOnly")]
    public async Task InvalidMode_StopsTheStart(string text)
    {
        await Assert.That(() => Resolve(new Dictionary<string, string?> { ["WorkloadAllowList:Mode"] = text }))
            .Throws<Exception>()
            .WithMessageContaining("WorkloadAllowList:Mode");
    }

    [Test]
    public async Task TenantImages_Bind()
    {
        var options = Resolve(new Dictionary<string, string?>
        {
            ["WorkloadAllowList:ClusterSecretTenantImages:0:TenantId"] = "fda-seen",
            ["WorkloadAllowList:ClusterSecretTenantImages:0:Repository"] = "meshmakers/fda-seen-adapter",
        });

        await Assert.That(options.ClusterSecretTenantImages.Count).IsEqualTo(1);
        await Assert.That(options.ClusterSecretTenantImages[0].TenantId).IsEqualTo("fda-seen");
        await Assert.That(options.ClusterSecretTenantImages[0].Repository).IsEqualTo("meshmakers/fda-seen-adapter");
    }

    [Test]
    [Arguments("fda-seen", "docker.io/meshmakers/fda-seen-adapter")]
    [Arguments("fda-seen", "localhost:5000/meshmakers/fda-seen-adapter")]
    [Arguments("fda-seen", "fda-seen-adapter")]
    [Arguments("fda-seen", "meshmakers/fda-seen-adapter:latest")]
    [Arguments("fda-seen", "meshmakers/fda-seen-adapter@sha256:0123")]
    [Arguments("fda-seen", "Meshmakers/Fda-Seen-Adapter")]
    [Arguments("fda-seen", "")]
    [Arguments("", "meshmakers/fda-seen-adapter")]
    [Arguments("*", "meshmakers/fda-seen-adapter")]
    public async Task InvalidTenantImage_StopsTheStart(string tenantId, string repository)
    {
        await Assert.That(() => Resolve(new Dictionary<string, string?>
            {
                ["WorkloadAllowList:ClusterSecretTenantImages:0:TenantId"] = tenantId,
                ["WorkloadAllowList:ClusterSecretTenantImages:0:Repository"] = repository,
            }))
            .Throws<Exception>()
            .WithMessageContaining("WorkloadAllowList:ClusterSecretTenantImages");
    }

    // --- AB#11745: a tenant image repository with a registry host ------------------------------------------------

    private const string Acr = "salzburgdev.azurecr.io";
    private const string DilosRepository = Acr + "/meshmakers/octo-dilos-adapter";

    private static WorkloadAllowListOptions ResolveWithHost(string repository, string[] imageRegistries,
        string? operatorImageRegistry = null, string? mode = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["WorkloadAllowList:ClusterSecretTenantImages:0:TenantId"] = "lkv",
            ["WorkloadAllowList:ClusterSecretTenantImages:0:Repository"] = repository,
            ["WorkloadAllowList:Mode"] = mode,
            ["Operator:ImageRegistry"] = operatorImageRegistry,
        };
        for (var i = 0; i < imageRegistries.Length; i++)
        {
            values[$"WorkloadAllowList:ImageRegistries:{i}"] = imageRegistries[i];
        }

        // The operator host binds both sections (Program.cs); the validation reads Operator:ImageRegistry.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection()
            .Configure<OperatorOptions>(configuration.GetSection("Operator"))
            .AddWorkloadAllowList(configuration)
            .BuildServiceProvider();
        return services.GetRequiredService<IOptions<WorkloadAllowListOptions>>().Value;
    }

    private static async Task AssertStartRefused(string repository, string[] imageRegistries,
        string? operatorImageRegistry = null, string? mode = null) =>
        await Assert.That(() => ResolveWithHost(repository, imageRegistries, operatorImageRegistry, mode))
            .Throws<Exception>()
            .WithMessageContaining("WorkloadAllowList:ClusterSecretTenantImages");

    [Test]
    [Arguments(DilosRepository, Acr)] // E1
    [Arguments(DilosRepository, "SALZBURGDEV.AZURECR.IO/")] // E7, the list entry is normalized
    [Arguments(Acr + ":5000/meshmakers/x", Acr + ":5000")] // E5, the listed port
    [Arguments("index.docker.io/meshmakers/x", "docker.io")] // E8, a Docker Hub alias of a listed entry
    [Arguments("localhost:5000/meshmakers/x", "localhost:5000")]
    public async Task RepositoryWithAListedBareRegistryHost_Binds(string repository, string registry)
    {
        var options = ResolveWithHost(repository, [registry]);

        await Assert.That(options.ClusterSecretTenantImages[0].Repository).IsEqualTo(repository);
    }

    [Test]
    public async Task HostLessRepository_StillBindsWithoutAnyRegistry() =>
        await Assert.That(ResolveWithHost("meshmakers/fda-seen-adapter", []).ClusterSecretTenantImages.Count)
            .IsEqualTo(1);

    [Test]
    [Arguments(Acr + "/evil")] // E2, one path component
    [Arguments(Acr + ".evil.com/meshmakers/x")] // E3, a longer host
    [Arguments("evil.com/" + Acr + "/x")] // E4, the listed host as a path
    [Arguments("azurecr.io/meshmakers/x")] // a suffix of the listed host
    [Arguments(Acr + ":5000/meshmakers/x")] // E5, a port that is not listed
    [Arguments(DilosRepository + ":latest")] // E6
    [Arguments(DilosRepository + "@sha256:0123")]
    [Arguments("https://" + DilosRepository)]
    [Arguments("user@" + DilosRepository)]
    [Arguments("user:pw@" + DilosRepository)]
    [Arguments(Acr + "/meshmakers/../octo-dilos-adapter")]
    [Arguments(Acr + "/meshmakers/octo..dilos")]
    [Arguments(Acr + "/meshmakers/octo dilos")]
    [Arguments(Acr + "/meshmakers/octo-dilos-adapter\n")]
    [Arguments(" " + DilosRepository)]
    [Arguments(Acr + "/meshmakers/{{ .Values.x }}")]
    [Arguments("SALZBURGDEV.AZURECR.IO/meshmakers/octo-dilos-adapter")] // E7, the entry's own host in upper case
    [Arguments("Salzburgdev.azurecr.io/meshmakers/octo-dilos-adapter")]
    [Arguments(Acr + "/Meshmakers/octo-dilos-adapter")]
    [Arguments(Acr + "./meshmakers/x")]
    [Arguments("-" + Acr + "/meshmakers/x")]
    [Arguments(Acr + "//meshmakers/x")]
    public async Task RepositoryWithAnotherHostOrShape_StopsTheStart(string repository) =>
        await AssertStartRefused(repository, [Acr]);

    [Test]
    [Arguments("index.docker.io/meshmakers/x")] // E8, an alias without docker.io listed
    [Arguments("docker.io/meshmakers/x")]
    public async Task DockerHubHostWithoutDockerIoListed_StopsTheStart(string repository) =>
        await AssertStartRefused(repository, [Acr]);

    [Test]
    [Arguments(Acr + "/customer-x", Acr + "/customer-x/app")] // E9, an entry with a path qualifies no host
    [Arguments(Acr + "/customer-x", DilosRepository)]
    [Arguments("docker.io/meshmakers", "docker.io/meshmakers/x")]
    public async Task RegistryEntryWithAPath_QualifiesNoHost(string registry, string repository) =>
        await AssertStartRefused(repository, [registry]);

    [Test]
    public async Task HostWithoutAnyImageRegistry_StopsTheStart() => // E10
        await AssertStartRefused(DilosRepository, []);

    [Test]
    [Arguments("Audit")] // E11
    [Arguments("Enforce")]
    public async Task UnlistedHost_StopsTheStartInEveryMode(string mode) =>
        await AssertStartRefused(DilosRepository, ["other.azurecr.io"], mode: mode);

    [Test]
    [Arguments("salzburgdev.azurecr.io")] // E12
    [Arguments("docker.mm.cloud")]
    public async Task HostWithOperatorImageRegistrySet_StopsTheStart(string operatorImageRegistry) =>
        await AssertStartRefused(DilosRepository, [Acr], operatorImageRegistry);

    [Test]
    public async Task HostLessRepository_StillBindsWithOperatorImageRegistrySet() =>
        await Assert.That(ResolveWithHost("meshmakers/fda-seen-adapter", [], "docker.mm.cloud")
            .ClusterSecretTenantImages.Count).IsEqualTo(1);
}
