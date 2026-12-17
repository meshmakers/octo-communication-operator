using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     The bounds and the server list proof on the unchanged output of <c>helm template</c> for the octo-mesh-adapter
///     chart (<c>RenderedCharts/</c>), rendered with the <c>--set</c> values the operator passes for a cluster in
///     AuditOnly/Warn and for one in Enforce. The chart lives in the octo-mesh-adapter repository, so render the files
///     again when its environment block changes.
/// </summary>
internal class RenderedAdapterChartTests
{
    private const string ClusterList = "https://mcp.example.test";
    private const string AuditOnlyCluster = "octo-mesh-adapter-auditonly.yaml";
    private const string EnforceCluster = "octo-mesh-adapter-enforce.yaml";

    private static async Task<HelmRenderedRelease> RenderedAdapter(string fileName)
    {
        var resourceName = $"{typeof(RenderedAdapterChartTests).Namespace}.RenderedCharts.{fileName}";
        await using var stream = typeof(RenderedAdapterChartTests).Assembly.GetManifestResourceStream(resourceName)!;
        using var reader = new StreamReader(stream);
        return new HelmRenderedRelease("0.5.0", await reader.ReadToEndAsync(), []);
    }

    [Test]
    [Arguments(AuditOnlyCluster, "AuditOnly", "Warn", true)]
    [Arguments(AuditOnlyCluster, "Enforce", "Enforce", false)]
    [Arguments(EnforceCluster, "AuditOnly", "Warn", true)]
    [Arguments(EnforceCluster, "Enforce", "Enforce", true)]
    public async Task TheRenderedAdapter_IsHeldToEveryBound(string fileName, string writeBound, string readBound,
        bool isAccepted)
    {
        var release = await RenderedAdapter(fileName);

        var writeMode = WorkloadWriteModeBound.Violations(release, writeBound);
        var typeRoles = WorkloadWriteModeBound.Violations(release, writeBound,
            WorkloadWriteModeBound.TypeRolesEnvironmentVariable, WorkloadContextValuesBuilder.MinimumTypeRolesModePath);
        var readGuard = WorkloadWriteModeBound.ReadGuardViolations(release, readBound);

        foreach (var violations in new[] { writeMode, typeRoles, readGuard })
        {
            await Assert.That(violations.Count).IsEqualTo(isAccepted ? 0 : 1);
        }
    }

    [Test]
    [Arguments(WorkloadMcpServerAllowListProof.ChartRule.MustRender)]
    [Arguments(WorkloadMcpServerAllowListProof.ChartRule.MayRenderWithoutEnvFrom)]
    [Arguments(WorkloadMcpServerAllowListProof.ChartRule.MayRender)]
    public async Task TheRenderedAdapter_IsHeldToTheClusterList(WorkloadMcpServerAllowListProof.ChartRule rule)
    {
        var release = await RenderedAdapter(EnforceCluster);

        await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, ClusterList, rule)).IsEmpty();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, "https://other.example.test", rule))
            .HasSingleItem();
    }
}
