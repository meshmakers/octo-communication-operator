using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     The checks of write mode, type roles mode, read guard and MCP server list judge every pod a release can create,
///     whatever object carries it, and every name .NET configuration binds to the setting.
/// </summary>
internal class ModeCheckCoverageTests
{
    private const string ClusterList = "https://mcp.example.test";

    /// <summary>One check: the variable it proves, a value it refuses, a value it accepts and its violations.</summary>
    public sealed record ModeCheck(string Variable, string Refused, string Accepted,
        Func<HelmRenderedRelease, IReadOnlyList<string>> Violations)
    {
        public override string ToString() => Variable;
    }

    private static readonly ModeCheck[] EngineModes =
    [
        new(WorkloadWriteModeBound.EnvironmentVariable, "Off", "Enforce",
            release => WorkloadWriteModeBound.Violations(release, "Enforce")),
        new(WorkloadWriteModeBound.TypeRolesEnvironmentVariable, "Off", "Enforce",
            release => WorkloadWriteModeBound.Violations(release, "Enforce",
                WorkloadWriteModeBound.TypeRolesEnvironmentVariable, WorkloadContextValuesBuilder.MinimumTypeRolesModePath)),
        new(WorkloadWriteModeBound.ReadGuardEnvironmentVariable, "Off", "Enforce",
            release => WorkloadWriteModeBound.ReadGuardViolations(release, "Enforce"))
    ];

    private static readonly ModeCheck ServerList = new(WorkloadMcpServerAllowListProof.EnvironmentVariable,
        "https://other.example.test", ClusterList,
        release => WorkloadMcpServerAllowListProof.Violations(release, ClusterList));

    private static readonly string[] OtherPodCarriers =
    [
        "apiVersion: v1\nkind: ReplicationController\nmetadata:\n  name: other\nspec:\n  template:\n    spec:\n",
        "apiVersion: v1\nkind: PodTemplate\nmetadata:\n  name: other\ntemplate:\n    spec:\n",
        "apiVersion: example.test/v1\nkind: Worker\nmetadata:\n  name: other\nspec:\n  podTemplate:\n    spec:\n",
        "apiVersion: example.test/v1\nkind: Workers\nmetadata:\n  name: other\nspec:\n  groups:\n  - template:\n"
    ];

    public static IEnumerable<Func<ModeCheck>> EngineModeChecks() =>
        EngineModes.Select(check => (Func<ModeCheck>)(() => check));

    public static IEnumerable<Func<ModeCheck>> AllChecks() =>
        EngineModes.Append(ServerList).Select(check => (Func<ModeCheck>)(() => check));

    public static IEnumerable<Func<(ModeCheck Check, string Carrier)>> ChecksAndPodCarriers() =>
        from check in EngineModes.Append(ServerList)
        from carrier in OtherPodCarriers
        select (Func<(ModeCheck, string)>)(() => (check, carrier));

    public static IEnumerable<Func<(ModeCheck Check, string Name)>> OtherNamesOfTheSetting() =>
        from check in EngineModes
        let key = check.Variable["OCTO_".Length..]
        from name in new[]
        {
            check.Variable.ToLowerInvariant(), check.Variable.Replace("__", ":"), $"Octo_{key.ToLowerInvariant()}", key,
            key.Replace("__", ":").ToLowerInvariant(), $"DOTNET_{key}", $"ASPNETCORE_{key}"
        }
        select (Func<(ModeCheck, string)>)(() => (check, name));

    private static string Containers(string environment) =>
        "      containers:\n      - name: app\n        image: registry.example.test/app:1\n" + environment;

    private static string Entry(string name, string value) => $"        - name: {name}\n          value: \"{value}\"\n";

    private static string Adapter(string environment) =>
        "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
        Containers(environment);

    private static string CorrectAdapter(ModeCheck check, string moreEntries = "", string moreLines = "") =>
        Adapter("        env:\n" + Entry(check.Variable, check.Accepted) + moreEntries + moreLines);

    private static string ConfigMap(string key) =>
        $"---\napiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: settings\ndata:\n  {key}: \"Off\"\n";

    private static string EnvFrom(string prefix) =>
        $"        envFrom:\n        - prefix: \"{prefix}\"\n          configMapRef:\n            name: settings\n";

    private static HelmRenderedRelease Release(string manifest) => new("1.0.0", manifest, []);

    [Test]
    [MethodDataSource(nameof(AllChecks))]
    public async Task ACorrectAdapter_Passes(ModeCheck check)
    {
        await Assert.That(check.Violations(Release(CorrectAdapter(check)))).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(ChecksAndPodCarriers))]
    public async Task APodInAnyOtherObject_IsJudged(ModeCheck check, string carrier)
    {
        var otherPod = carrier + Containers("        env:\n" + Entry(check.Variable, check.Refused));

        var violations = check.Violations(Release(CorrectAdapter(check) + "---\n" + otherPod));

        await Assert.That(violations).HasSingleItem();
        await Assert.That(violations[0]).Contains("'other', container 'app'");
    }

    [Test]
    [MethodDataSource(nameof(AllChecks))]
    public async Task ASchemaThatNamesContainers_IsNoPod(ModeCheck check)
    {
        const string schema = "---\napiVersion: example.test/v1\nkind: Schema\nmetadata:\n  name: s\nspec:\n" +
                              "  properties:\n    containers:\n      type: array\n";

        await Assert.That(check.Violations(Release(CorrectAdapter(check) + schema))).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(OtherNamesOfTheSetting))]
    public async Task AnotherNameOfTheSetting_IsJudgedNextToTheExactEntry(ModeCheck check, string name)
    {
        await Assert.That(check.Violations(Release(CorrectAdapter(check, Entry(name, check.Refused))))).HasSingleItem();
        await Assert.That(check.Violations(Release(CorrectAdapter(check, Entry(name, check.Accepted))))).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(OtherNamesOfTheSetting))]
    public async Task AnotherNameOfTheSetting_IsJudgedWithoutTheExactEntry(ModeCheck check, string name)
    {
        var release = Release(Adapter("        env:\n" + Entry(name, check.Refused)));

        var violations = check.Variable == WorkloadWriteModeBound.ReadGuardEnvironmentVariable
            ? WorkloadWriteModeBound.ReadGuardViolations(release, "Warn")
            : WorkloadWriteModeBound.Violations(release, "AuditOnly", check.Variable, "bound");

        await Assert.That(violations).HasSingleItem();
    }

    [Test]
    [MethodDataSource(nameof(EngineModeChecks))]
    public async Task AnotherVariable_IsNotJudged(ModeCheck check)
    {
        var otherEntries = Entry(check.Variable + "_OTHER", check.Refused) + Entry("MY_" + check.Variable, check.Refused) +
                           Entry(check.Variable.Replace("__", "_"), check.Refused);

        await Assert.That(check.Violations(Release(CorrectAdapter(check, otherEntries)))).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(EngineModeChecks))]
    public async Task AnEarlierLowerEntryOfTheSameName_IsRefused(ModeCheck check)
    {
        var environment = "        env:\n" + Entry(check.Variable, check.Refused) + Entry(check.Variable, check.Accepted);

        await Assert.That(check.Violations(Release(Adapter(environment)))).HasSingleItem();
    }

    [Test]
    [MethodDataSource(nameof(OtherNamesOfTheSetting))]
    public async Task AnEnvironmentSourceThatCarriesTheSetting_IsRefusedNextToTheExactEntry(ModeCheck check, string name)
    {
        if (name.Contains(':'))
        {
            return;
        }

        var wholeName = CorrectAdapter(check, moreLines: EnvFrom("")) + ConfigMap(name);
        var withPrefix = CorrectAdapter(check, moreLines: EnvFrom(name[..4])) + ConfigMap(name[4..]);

        await Assert.That(check.Violations(Release(wholeName))).HasSingleItem();
        await Assert.That(check.Violations(Release(withPrefix))).HasSingleItem();
    }

    [Test]
    [MethodDataSource(nameof(EngineModeChecks))]
    public async Task AnEnvironmentSourceWithoutTheSetting_PassesNextToTheExactEntry(ModeCheck check)
    {
        var manifest = CorrectAdapter(check, moreLines: EnvFrom("")) + ConfigMap("OTHER_SETTING");

        await Assert.That(check.Violations(Release(manifest))).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(AllChecks))]
    public async Task AListItemWithoutItsOwnType_IsRefused(ModeCheck check)
    {
        foreach (var type in new[] { "apiVersion: v1", "kind: ConfigMap", "apiVersion: v1\n  kind: null" })
        {
            var list = $"---\napiVersion: v1\nkind: ConfigMapList\nitems:\n- {type}\n  metadata:\n    name: c\n";

            await Assert.That(check.Violations(Release(CorrectAdapter(check) + list))).HasSingleItem();
        }
    }
}
