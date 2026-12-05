using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     AB#10093 (Kassandra round 1, finding 1): the lower bound of the default writer mode must be proven on the rendered
///     release - a pinned chart version that does not read <c>dataPermissions.minimumWriteMode</c> drops the operator's
///     <c>--set</c> without an error.
/// </summary>
internal class WorkloadWriteModeBoundTests
{
    private static string Deployment(string envBlock, string extra = "") =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
        "      initContainers:\n        - name: init\n          image: busybox\n" +
        "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
        envBlock + extra;

    private static string Env(string value) =>
        $"          env:\n            - name: OTHER\n              value: \"x\"\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"{value}\"\n";

    private const string NoEnv = "";

    private static HelmRenderedRelease Rendered(string manifest) => new("1.0.0", manifest, []);

    [Test]
    [Arguments("Enforce", "Enforce", true)]
    [Arguments("Enforce", "AuditOnly", false)]
    [Arguments("Enforce", "Off", false)]
    [Arguments("AuditOnly", "AuditOnly", true)]
    [Arguments("AuditOnly", "Enforce", true)]
    [Arguments("AuditOnly", "Off", false)]
    [Arguments("AuditOnly", "enforce", false)]
    [Arguments("Off", "Off", true)]
    public async Task RenderedMode_IsComparedWithTheBound(string bound, string rendered, bool admitted)
    {
        var violations = WorkloadWriteModeBound.Violations(Rendered(Deployment(Env(rendered))), bound);

        await Assert.That(violations.Count == 0).IsEqualTo(admitted);
    }

    [Test]
    public async Task OldChartWithoutTheVariable_IsRefusedUnderEnforce()
    {
        // The pinned chart version that predates AB#10093: no variable, the engine runs its default AuditOnly.
        var violations = WorkloadWriteModeBound.Violations(Rendered(Deployment(NoEnv)), "Enforce");

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("Deployment 'adapter', container 'adapter'");
        await Assert.That(violations[0]).Contains("engine default AuditOnly");
    }

    [Test]
    public async Task OldChartWithoutTheVariable_PassesAnAuditOnlyBound()
    {
        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(Deployment(NoEnv)), "AuditOnly")).IsEmpty();
    }

    [Test]
    public async Task MissingVariableWithEnvFrom_IsRefusedUnderAuditOnly()
    {
        var envFrom = "          envFrom:\n            - configMapRef:\n                name: adapter-env\n";

        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(Deployment(envFrom)), "AuditOnly")).HasSingleItem();
    }

    [Test]
    public async Task ValueFrom_IsRefused()
    {
        var env = $"          env:\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n" +
                  "              valueFrom:\n                configMapKeyRef:\n                  name: m\n                  key: k\n";

        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(Deployment(env)), "AuditOnly")).HasSingleItem();
    }

    [Test]
    public async Task LastEntryWins_ADuplicateLowerValueIsRefused()
    {
        // Kubernetes applies the last of two entries with the same name.
        var env = $"          env:\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"Enforce\"\n" +
                  $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"Off\"\n";

        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(Deployment(env)), "Enforce")).HasSingleItem();
    }

    [Test]
    public async Task EveryContainerIsJudged_InitContainersAreNot()
    {
        var second = "        - name: sidecar\n          image: meshmakers/octo-mesh-adapter:1\n";

        var violations = WorkloadWriteModeBound.Violations(Rendered(Deployment(Env("Enforce"), second)), "Enforce");

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("container 'sidecar'");
    }

    [Test]
    public async Task NoContainerAtAll_IsRefusedUnderEnforce_AndPassesAuditOnly()
    {
        var manifest = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: c\ndata:\n  a: b\n";

        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(manifest), "Enforce")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(manifest), "AuditOnly")).IsEmpty();
    }

    [Test]
    public async Task NoRenderedRelease_IsRefusedUnderEnforceOnly()
    {
        await Assert.That(WorkloadWriteModeBound.Violations(null, "Enforce")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.Violations(null, "AuditOnly")).IsEmpty();
        await Assert.That(WorkloadWriteModeBound.Violations(null, "Off")).IsEmpty();
    }

    [Test]
    public async Task UnreadableManifest_IsRefused()
    {
        await Assert.That(WorkloadWriteModeBound.Violations(Rendered("a: [b"), "AuditOnly")).HasSingleItem();
    }

    private static IReadOnlyList<string> TypeRoles(string manifest, string bound) =>
        WorkloadWriteModeBound.Violations(Rendered(manifest), bound,
            WorkloadWriteModeBound.TypeRolesEnvironmentVariable, WorkloadContextValuesBuilder.MinimumTypeRolesModePath);

    private static string TypeRolesEnv(string value) =>
        $"          env:\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"Enforce\"\n" +
        $"            - name: {WorkloadWriteModeBound.TypeRolesEnvironmentVariable}\n              value: \"{value}\"\n";

    [Test]
    [Arguments("Enforce", "Enforce", true)]
    [Arguments("Enforce", "AuditOnly", false)]
    [Arguments("Enforce", "Off", false)]
    [Arguments("AuditOnly", "Enforce", true)]
    [Arguments("AuditOnly", "Off", false)]
    [Arguments("AuditOnly", "enforce", false)]
    [Arguments("Off", "Off", true)]
    public async Task TypeRoles_RenderedMode_IsComparedWithTheBound(string bound, string rendered, bool admitted)
    {
        // AB#10577: the type roles variable is judged on its own - the default writer variable (Enforce here) never
        // stands in for it.
        await Assert.That(TypeRoles(Deployment(TypeRolesEnv(rendered)), bound).Count == 0).IsEqualTo(admitted);
    }

    [Test]
    public async Task TypeRoles_ChartWithOnlyTheDefaultWriterVariable_IsRefusedUnderEnforce()
    {
        // AB#10577 abuse case: an AB#10093 adapter chart renders the default writer mode (here Enforce) but no type roles
        // mode; under an Enforce bound that is the engine default AuditOnly and is refused, naming the bound's path.
        var violations = TypeRoles(Deployment(Env("Enforce")), "Enforce");

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains(WorkloadWriteModeBound.TypeRolesEnvironmentVariable);
        await Assert.That(violations[0]).Contains("dataPermissions.minimumTypeRolesMode");
    }

    [Test]
    public async Task DefaultWriterCheck_IgnoresTheTypeRolesVariable()
    {
        // The two checks stay apart: an Off type roles mode does not satisfy or break the default writer bound.
        var manifest = Deployment(
            $"          env:\n            - name: {WorkloadWriteModeBound.TypeRolesEnvironmentVariable}\n              value: \"Enforce\"\n");

        await Assert.That(WorkloadWriteModeBound.Violations(Rendered(manifest), "Enforce")).HasSingleItem();
    }
}
