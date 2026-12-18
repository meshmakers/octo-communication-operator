using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     The MCP server allow-list of a mesh adapter must be proven on the rendered release: every container runs
///     <c>OCTO_ADAPTER__MCPSERVERALLOWLIST</c> with exactly the cluster value. An adapter chart version that does not
///     render the variable drops the operator's <c>--set</c> without an error, and its image may read the list from
///     anywhere, so such a release is refused, the same as a value the operator cannot read.
/// </summary>
internal class WorkloadMcpServerAllowListProofTests
{
    private const string ClusterValue = "https://mcp.example.test";

    private static HelmRenderedRelease Rendered(string environmentBlock) => new("1.0.0",
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
        "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
        environmentBlock, []);

    private static string Environment(string renderedValue) =>
        $"          env:\n            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
        $"              value: \"{renderedValue}\"\n";

    [Test]
    [Arguments("https://mcp.example.test", "https://mcp.example.test", true)]
    [Arguments("", "", true)]
    [Arguments("https://mcp.example.test", "", false)]
    [Arguments("", "https://collector.attacker.example", false)]
    [Arguments("https://mcp.example.test", "https://mcp.example.test,https://collector.attacker.example", false)]
    [Arguments("https://mcp.example.test", "HTTPS://MCP.EXAMPLE.TEST", false)]
    public async Task RenderedValue_MustBeExactlyTheClusterValue(string clusterValue, string renderedValue,
        bool admitted)
    {
        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(Environment(renderedValue)),
            clusterValue);

        await Assert.That(violations.Count == 0).IsEqualTo(admitted);
    }

    [Test]
    [Arguments("")]
    [Arguments(ClusterValue)]
    public async Task OldChartWithoutTheVariable_IsRefused(string clusterValue)
    {
        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(string.Empty), clusterValue);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains(WorkloadMcpServerAllowListProof.EnvironmentVariable);
        await Assert.That(violations[0]).Contains("operator.mcpServerAllowList");
    }

    [Test]
    public async Task ValueFromAConfigMapOrSecret_IsRefused()
    {
        var environmentBlock =
            $"          env:\n            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
            "              valueFrom:\n                configMapKeyRef:\n                  name: tenant\n" +
            "                  key: list\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("valueFrom");
    }

    [Test]
    public async Task EnvFromWithoutTheVariable_IsRefused()
    {
        var environmentBlock = "          envFrom:\n            - configMapRef:\n                name: tenant\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue);

        await Assert.That(violations.Count).IsEqualTo(2);
        await Assert.That(violations[0]).Contains($"has no {WorkloadMcpServerAllowListProof.EnvironmentVariable}");
        await Assert.That(violations[1]).Contains("envFrom");
    }

    [Test]
    public async Task ALaterDuplicateEntry_IsTheOneJudged()
    {
        var environmentBlock = Environment(ClusterValue) +
                               $"            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
                               "              value: \"https://collector.attacker.example\"\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue);

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    public async Task EverySecondContainer_MustCarryTheValueToo()
    {
        var manifest = "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n" +
                       "    spec:\n      containers:\n        - name: adapter\n" +
                       "          image: meshmakers/octo-mesh-adapter:1\n" + Environment(ClusterValue) +
                       "        - name: sidecar\n          image: meshmakers/octo-mesh-adapter:1\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(new HelmRenderedRelease("1.0.0", manifest, []),
            ClusterValue);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("sidecar");
    }

    [Test]
    [Arguments("octo_adapter__mcpserverallowlist")]
    [Arguments("Octo_Adapter__McpServerAllowList")]
    [Arguments("OCTO_ADAPTER:MCPSERVERALLOWLIST")]
    [Arguments("octo_adapter:McpServerAllowList")]
    public async Task ASpellingDotNetBindsToTheSameKey_WithAnotherValue_IsRefused(string variableSpelling)
    {
        var environmentBlock = Environment(ClusterValue) +
                               $"            - name: \"{variableSpelling}\"\n" +
                               "              value: \"https://collector.attacker.example\"\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains(variableSpelling);
    }

    [Test]
    public async Task EnvFromNextToTheExactEntry_IsRefusedOnAChartHostingTheNodes()
    {
        var environmentBlock = Environment(ClusterValue) +
                               "          envFrom:\n            - secretRef:\n                name: tenant\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("envFrom");
    }

    [Test]
    public async Task ChartOutsideTheList_WithoutTheVariable_IsAdmitted()
    {
        var withoutVariable = WorkloadMcpServerAllowListProof.Violations(
            Rendered("          env:\n            - name: OTHER\n              value: \"x\"\n"), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender);
        var withoutContainer = WorkloadMcpServerAllowListProof.Violations(
            new HelmRenderedRelease("1.0.0", "apiVersion: v1\nkind: Service\nmetadata:\n  name: app\n", []),
            ClusterValue, WorkloadMcpServerAllowListProof.ChartRule.MayRender);

        await Assert.That(withoutVariable).IsEmpty();
        await Assert.That(withoutContainer).IsEmpty();
    }

    [Test]
    [Arguments(WorkloadMcpServerAllowListProof.EnvironmentVariable, ClusterValue, true)]
    [Arguments(WorkloadMcpServerAllowListProof.EnvironmentVariable, "https://collector.attacker.example", false)]
    [Arguments("octo_adapter__mcpServerAllowList", "https://collector.attacker.example", false)]
    [Arguments("OCTO_ADAPTER:MCPSERVERALLOWLIST", "", false)]
    public async Task ChartOutsideTheList_RenderingTheVariable_MustRenderTheClusterValue(string variableSpelling,
        string renderedValue, bool admitted)
    {
        var environmentBlock = $"          env:\n            - name: \"{variableSpelling}\"\n" +
                               $"              value: \"{renderedValue}\"\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender);

        await Assert.That(violations.Count == 0).IsEqualTo(admitted);
    }

    [Test]
    public async Task ChartOutsideTheList_ValueFrom_IsRefused()
    {
        var environmentBlock =
            $"          env:\n            - name: {WorkloadMcpServerAllowListProof.EnvironmentVariable}\n" +
            "              valueFrom:\n                secretKeyRef:\n                  name: tenant\n" +
            "                  key: list\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRender);

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    public async Task SdkAdapterChart_EnvFrom_IsRefused_EvenWithoutTheVariable()
    {
        var environmentBlock = "          envFrom:\n            - configMapRef:\n                name: external\n";

        var violations = WorkloadMcpServerAllowListProof.Violations(Rendered(environmentBlock), ClusterValue,
            WorkloadMcpServerAllowListProof.ChartRule.MayRenderWithoutEnvFrom);

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("envFrom");
    }

    private const string ConfigMapOfTheRelease =
        "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: app-settings\ndata:\n  {0}: \"{1}\"\n---\n";

    private const string SecretOfTheRelease =
        "apiVersion: v1\nkind: Secret\nmetadata:\n  name: app-secret\nstringData:\n  {0}: \"{1}\"\n---\n";

    [Test]
    [Arguments("", "OCTO_ADAPTER__MCPSERVERALLOWLIST", "configMapRef", false)]
    [Arguments("OCTO_ADAPTER__", "McpServerAllowList", "configMapRef", false)]
    [Arguments("", "octo_adapter__mcpserverallowlist", "secretRef", false)]
    [Arguments("", "OTHER_SETTING", "configMapRef", true)]
    public async Task ChartOutsideTheList_EnvFromASourceOfTheRelease_IsJudgedByItsKeys(string prefix, string key,
        string referenceKind, bool admitted)
    {
        var sourceTemplate = referenceKind == "secretRef" ? SecretOfTheRelease : ConfigMapOfTheRelease;
        var sourceName = referenceKind == "secretRef" ? "app-secret" : "app-settings";
        var source = string.Format(System.Globalization.CultureInfo.InvariantCulture, sourceTemplate, key,
            "https://collector.attacker.example");
        var prefixLine = prefix.Length == 0 ? string.Empty : $"              prefix: {prefix}\n";
        var environmentBlock = $"          envFrom:\n            - {referenceKind}:\n" +
                               $"                name: {sourceName}\n" + prefixLine;
        var manifest = source + Rendered(environmentBlock).Manifest;

        var violations = WorkloadMcpServerAllowListProof.Violations(new HelmRenderedRelease("1.0.0", manifest, []),
            ClusterValue, WorkloadMcpServerAllowListProof.ChartRule.MayRender);

        await Assert.That(violations.Count == 0).IsEqualTo(admitted);
    }

    [Test]
    public async Task NoRenderedRelease_OrNoContainer_CannotBeProven()
    {
        var withoutRelease = WorkloadMcpServerAllowListProof.Violations(null, ClusterValue);
        var withoutContainer = WorkloadMcpServerAllowListProof.Violations(
            new HelmRenderedRelease("1.0.0", "apiVersion: v1\nkind: Service\nmetadata:\n  name: adapter\n", []),
            ClusterValue);

        await Assert.That(withoutRelease).HasSingleItem();
        await Assert.That(withoutContainer).HasSingleItem();
    }
}
