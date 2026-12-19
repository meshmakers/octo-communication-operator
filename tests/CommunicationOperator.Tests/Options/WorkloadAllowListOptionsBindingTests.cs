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
}
