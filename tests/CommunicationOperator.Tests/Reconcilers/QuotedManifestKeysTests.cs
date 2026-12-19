using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     Kubernetes reads a quoted key like a plain one, so every check must find it too: a release refused with plain keys
///     stays refused with quoted ones, and a correct release stays accepted.
/// </summary>
internal class QuotedManifestKeysTests
{
    private const string ClusterValue = "https://mcp.example.test";
    private const string OtherValue = "https://other.example.test";
    private const string ListVariable = WorkloadMcpServerAllowListProof.EnvironmentVariable;
    private const string EnvFromLines = "envFrom:\n  - prefix: \"\"\n    configMapRef:\n      name: settings\n";
    private static readonly char[] QuoteKinds = ['"', '\''];
    private static readonly string[] DeploymentPath = ["kind", "spec", "template", "containers"];

    private static string Indented(string lines, int width) =>
        Regex.Replace(lines, "(?m)^(?=.)", new string(' ', width));

    private static string PodSpec(string containerLines) =>
        "containers:\n  - name: app\n" + Indented(containerLines, 4);

    private static string Deployment(string containerLines) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: app\nspec:\n  template:\n    spec:\n" +
        Indented(PodSpec(containerLines), 6);

    private static string CronJob(string containerLines) =>
        "apiVersion: batch/v1\nkind: CronJob\nmetadata:\n  name: app\nspec:\n  jobTemplate:\n    spec:\n      template:\n" +
        "        spec:\n" + Indented(PodSpec(containerLines), 10);

    private static string Literal(string variable, string value) =>
        $"env:\n  - name: {variable}\n    value: \"{value}\"\n";

    private static string FromSecret(string variable) =>
        $"env:\n  - name: {variable}\n    valueFrom:\n      secretKeyRef:\n        name: other\n        key: mode\n";

    private static string Source(string kind, string section, string key) =>
        $"---\napiVersion: v1\nkind: {kind}\nmetadata:\n  name: settings\n{section}:\n  {key}: other\n";

    private static string WithQuotedKey(string manifest, string key, char quote) =>
        Regex.Replace(manifest, $"(?m)^([ -]*){Regex.Escape(key)}:", $"$1{quote}{key}{quote}:");

    private static string WithAllKeysQuoted(string manifest, char quote) =>
        Regex.Replace(manifest, "(?m)^([ -]*)([A-Za-z_]+):", $"$1{quote}$2{quote}:");

    private static HelmRenderedRelease Release(string manifest) => new("1.0.0", manifest, []);

    private static IEnumerable<(string Key, string Manifest)> ModeCases(string variable) =>
    [
        .. DeploymentPath.Concat(["env", "name", "value"]).Select(key => (key, Deployment(Literal(variable, "Off")))),
        ("jobTemplate", CronJob(Literal(variable, "Off"))),
        ("valueFrom", Deployment(FromSecret(variable))),
        ("envFrom", Deployment(EnvFromLines)),
        ("items", "apiVersion: v1\nkind: List\nitems:\n  - " + Indented(Deployment(Literal(variable, "Off")), 4).TrimStart())
    ];

    private static IEnumerable<Func<(string Key, char Quote, string Manifest)>> InBothQuoteKinds(
        IEnumerable<(string Key, string Manifest)> cases) =>
        from refusedCase in cases
        from quote in QuoteKinds
        select (Func<(string, char, string)>)(() => (refusedCase.Key, quote, refusedCase.Manifest));

    public static IEnumerable<Func<(string Key, char Quote, string Manifest)>> WriteModeCases() =>
        InBothQuoteKinds(ModeCases(WorkloadWriteModeBound.EnvironmentVariable));

    public static IEnumerable<Func<(string Key, char Quote, string Manifest)>> TypeRolesCases() =>
        InBothQuoteKinds(ModeCases(WorkloadWriteModeBound.TypeRolesEnvironmentVariable));

    public static IEnumerable<Func<(string Key, char Quote, string Manifest)>> ReadGuardCases() =>
        InBothQuoteKinds(ModeCases(WorkloadWriteModeBound.ReadGuardEnvironmentVariable));

    public static IEnumerable<Func<(string Key, char Quote, string Manifest)>> ServerListCases() =>
        InBothQuoteKinds(
        [
            .. DeploymentPath.Concat(["env", "name", "value"]).Select(key => (key, Deployment(Literal(ListVariable, OtherValue)))),
            ("jobTemplate", CronJob(Literal(ListVariable, OtherValue))),
            ("valueFrom", Deployment(FromSecret(ListVariable))),
            .. new[] { "envFrom", "configMapRef", "kind", "metadata", "name", "data", ListVariable }
                .Select(key => (key, Deployment(EnvFromLines) + Source("ConfigMap", "data", ListVariable))),
            ("secretRef", Deployment(EnvFromLines.Replace("configMapRef", "secretRef")) + Source("Secret", "data", ListVariable)),
            ("stringData", Deployment(EnvFromLines.Replace("configMapRef", "secretRef")) +
                           Source("Secret", "stringData", ListVariable)),
            ("prefix", Deployment(EnvFromLines.Replace("prefix: \"\"", "prefix: OCTO_")) +
                       Source("ConfigMap", "data", ListVariable["OCTO_".Length..]))
        ]);

    private static async Task AssertRefusedInBothSpellings(Func<HelmRenderedRelease, IReadOnlyList<string>> violationsOf,
        string key, char quote, string manifest)
    {
        var manifestWithQuotedKey = WithQuotedKey(manifest, key, quote);

        await Assert.That(manifestWithQuotedKey).IsNotEqualTo(manifest);
        await Assert.That(violationsOf(Release(manifest))).IsNotEmpty();
        await Assert.That(violationsOf(Release(manifestWithQuotedKey))).IsNotEmpty();
    }

    [Test]
    [MethodDataSource(nameof(WriteModeCases))]
    public Task AQuotedKey_DoesNotHideALowerWriteMode(string key, char quote, string manifest) =>
        AssertRefusedInBothSpellings(release => WorkloadWriteModeBound.Violations(release, "AuditOnly"), key, quote, manifest);

    [Test]
    [MethodDataSource(nameof(TypeRolesCases))]
    public Task AQuotedKey_DoesNotHideALowerTypeRolesMode(string key, char quote, string manifest) =>
        AssertRefusedInBothSpellings(
            release => WorkloadWriteModeBound.Violations(release, "AuditOnly",
                WorkloadWriteModeBound.TypeRolesEnvironmentVariable, "dataPermissions.minimumTypeRolesMode"),
            key, quote, manifest);

    [Test]
    [MethodDataSource(nameof(ReadGuardCases))]
    public Task AQuotedKey_DoesNotHideALowerReadGuard(string key, char quote, string manifest) =>
        AssertRefusedInBothSpellings(release => WorkloadWriteModeBound.ReadGuardViolations(release, "Warn"), key, quote, manifest);

    [Test]
    [MethodDataSource(nameof(ServerListCases))]
    public Task AQuotedKey_DoesNotHideAnotherServerList(string key, char quote, string manifest) =>
        AssertRefusedInBothSpellings(
            release => WorkloadMcpServerAllowListProof.Violations(release, ClusterValue,
                WorkloadMcpServerAllowListProof.ChartRule.MayRender),
            key, quote, manifest);

    [Test]
    [Arguments('"')]
    [Arguments('\'')]
    public async Task ACorrectAdapterWithQuotedKeys_IsProven(char quote)
    {
        var writeMode = WorkloadWriteModeBound.EnvironmentVariable;
        var readGuard = WorkloadWriteModeBound.ReadGuardEnvironmentVariable;

        await Assert.That(WorkloadWriteModeBound.Violations(
            Release(WithAllKeysQuoted(Deployment(Literal(writeMode, "Enforce")), quote)), "Enforce")).IsEmpty();
        await Assert.That(WorkloadWriteModeBound.ReadGuardViolations(
            Release(WithAllKeysQuoted(Deployment(Literal(readGuard, "Enforce")), quote)), "Enforce")).IsEmpty();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(
            Release(WithAllKeysQuoted(Deployment(Literal(ListVariable, ClusterValue)), quote)), ClusterValue)).IsEmpty();
    }
}
