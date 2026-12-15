using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     AB#11141: the lower bound of the node read guard mode must be proven on the rendered release - an adapter chart
///     version that does not read <c>runtimeReadGuard.minimumMode</c> drops the operator's <c>--set</c> without an error.
///     The engine reads <c>OCTO_RUNTIMEREADGUARD__MODE</c> case-insensitively and runs any other text as Warn.
/// </summary>
internal class WorkloadReadGuardModeBoundTests
{
    private static HelmRenderedRelease Rendered(string envBlock) => new("1.0.0",
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
        "      initContainers:\n        - name: init\n          image: busybox\n" +
        "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" + envBlock, []);

    private static string Env(string value) =>
        $"          env:\n            - name: {WorkloadWriteModeBound.ReadGuardEnvironmentVariable}\n              value: \"{value}\"\n";

    [Test]
    [Arguments("Enforce", "Enforce", true)]
    [Arguments("Enforce", "enforce", true)]
    [Arguments("Enforce", "Warn", false)]
    [Arguments("Enforce", "Off", false)]
    [Arguments("Enforce", "Strict", false)]
    [Arguments("Warn", "Warn", true)]
    [Arguments("Warn", "Enforce", true)]
    [Arguments("Warn", "Off", false)]
    [Arguments("Warn", "OFF", false)]
    [Arguments("Warn", "Strict", true)]
    [Arguments("Off", "Off", true)]
    public async Task RenderedMode_IsComparedWithTheBound(string bound, string rendered, bool admitted)
    {
        // "Strict" is no mode: the engine runs it as Warn, so it satisfies a Warn bound and fails an Enforce bound.
        var violations = WorkloadWriteModeBound.ReadGuardViolations(Rendered(Env(rendered)), bound);

        await Assert.That(violations.Count == 0).IsEqualTo(admitted);
    }

    [Test]
    public async Task ChartWithoutTheVariable_IsRefusedUnderEnforce_AndPassesWarn()
    {
        var underEnforce = WorkloadWriteModeBound.ReadGuardViolations(Rendered(string.Empty), "Enforce");

        await Assert.That(underEnforce).HasSingleItem();
        await Assert.That(underEnforce[0]).Contains("engine default Warn");
        await Assert.That(underEnforce[0]).Contains("runtimeReadGuard.minimumMode");
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(Rendered(string.Empty), "Warn")).IsEmpty();
    }

    [Test]
    public async Task WriteModeVariableAlone_DoesNotSatisfyTheReadBound()
    {
        var writeOnly = $"          env:\n            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"Enforce\"\n";

        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(Rendered(writeOnly), "Enforce")).HasSingleItem();
    }

    [Test]
    public async Task EnvFromOrValueFrom_IsRefusedUnderWarn()
    {
        var envFrom = "          envFrom:\n            - configMapRef:\n                name: adapter-env\n";
        var valueFrom = $"          env:\n            - name: {WorkloadWriteModeBound.ReadGuardEnvironmentVariable}\n" +
                        "              valueFrom:\n                configMapKeyRef:\n                  name: m\n                  key: k\n";

        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(Rendered(envFrom), "Warn")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(Rendered(valueFrom), "Warn")).HasSingleItem();
    }

    [Test]
    public async Task NoRenderedRelease_IsRefusedOnlyUnderEnforce()
    {
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(null, "Enforce")).HasSingleItem();
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(null, "Warn")).IsEmpty();
    }

    [Test]
    [Arguments("Off", 0)]
    [Arguments(" off ", 0)]
    [Arguments("Warn", 1)]
    [Arguments("Enforce", 2)]
    [Arguments("ENFORCE", 2)]
    [Arguments("", 1)]
    [Arguments(null, 1)]
    [Arguments("AuditOnly", 1)]
    public async Task ReadGuardRank_FollowsTheEngine(string? mode, int expected)
    {
        await Assert.That(WorkloadWriteModeBound.ReadGuardRank(mode)).IsEqualTo(expected);
    }
}
