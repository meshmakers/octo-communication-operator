using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     Inside one document only the forms of YAML are read that Kubernetes and the YAML library take the same way; every
///     other form refuses the release, before a tree is built.
/// </summary>
internal class RenderedManifestFormsTests
{
    private const string HiddenValue = "do-not-show-me";
    private const string ConfigMap = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: settings\n";
    private const int LevelsThatEndTheProcess = 100_000;
    private const string TooManyLevelsOrNodes = "a document with too many levels or nodes";

    private static string WithData(string dataLines) => ConfigMap + "data:\n" + dataLines;

    private static string? ProblemOf(string manifest) => RenderedManifestDocuments.Read(manifest).Problem;

    private static string? DataValue(string manifest)
    {
        var root = (YamlMappingNode)RenderedManifestDocuments.Read(manifest).Roots.Single();
        var data = (YamlMappingNode)root.Children[new YamlScalarNode("data")];
        return ((YamlScalarNode)data.Children.Single().Value).Value;
    }

    /// <summary>A form of a value, written below <c>data</c>, and the text both readers take it for.</summary>
    public static IEnumerable<Func<(string Form, string ExpectedValue)>> ReadableValues() =>
    [
        () => ("key: word", "word"),
        () => ("key: two words, (a) [b] {c} & d=e;f|g", "two words, (a) [b] {c} & d=e;f|g"),
        () => ("key: word # comment", "word"),
        () => ("key: https://host:5001/a#b?c=d", "https://host:5001/a#b?c=d"),
        () => ("key: $HOME/+x", "$HOME/+x"),
        () => ("key: it's", "it's"),
        () => ("key: äöü\u00a0ß", "äöü\u00a0ß"),
        () => ("key: -c", "-c"),
        () => ("key: -12", "-12"),
        () => ("key: -1.5e+06", "-1.5e+06"),
        () => ("key: -5x", "-5x"),
        () => ("key: --flag=a b", "--flag=a b"),
        () => ("key: --", "--"),
        () => ("key: :8080", ":8080"),
        () => ("key: :b", ":b"),
        () => ("key: true", "true"),
        () => ("key: 0644", "0644"),
        () => ("key: 2026-12-17", "2026-12-17"),
        () => ("key: first words\n    -second & words\n    third", "first words -second & words third"),
        () => ("key: ''", ""),
        () => ("key: 'a: b # c ''d'' {{ e }}'", "a: b # c 'd' {{ e }}"),
        () => ("key: 'first: words\n    second'", "first: words second"),
        () => ("key: \"\"", ""),
        () => ("key: \"a\\tb\\nc \\\"d\\\" \\\\ \\x01 \\u00e4 \\U0001F600\"", "a\tb\nc \"d\" \\ \u0001 ä 😀"),
        () => ("key: \"first words\n    second \\nthird\"", "first words second \nthird"),
        () => ("key: '{\"a\":\"b\",\"c\":[1]}'", "{\"a\":\"b\",\"c\":[1]}"),
        () => ("\"quoted key\": word", "word"),
        () => ("'quoted: key': word", "word"),
        () => ("key with blanks: word", "word"),
        () => (".dockerconfigjson: word", "word"),
        () => ("5g: word", "word"),
        () => ("key: |\n    first\n      second\n\n    ---\n    ? *third\n", "first\n  second\n\n---\n? *third\n"),
        () => ("key: |-\n    first\n    second\n", "first\nsecond"),
        () => ("key: |+\n    first\n", "first\n\n"),
        () => ("key: |2\n     first\n    second\n", " first\nsecond\n"),
        () => ("key: |\n    first\n    \tsecond\n", "first\n\tsecond\n")
    ];

    /// <summary>Forms the two readers take differently somewhere, or nobody needs.</summary>
    public static IEnumerable<Func<string>> RefusedForms() =>
    [
        () => "key: {?kind: " + HiddenValue + "}",
        () => "key: {a: " + HiddenValue + "}",
        () => "key: {\"a\": \"" + HiddenValue + "\"}",
        () => "key: [" + HiddenValue + "]",
        () => "key: [\"" + HiddenValue + "\", plain]",
        () => "key: [\"" + HiddenValue + "\",\n    \"b\"]",
        () => "key: [\"" + HiddenValue + "\",]",
        () => "key: [\"" + HiddenValue + "\" # comment\n    ]",
        () => "key: [[\"" + HiddenValue + "\"]]",
        () => "key: [\"" + HiddenValue + "\": \"b\"]",
        () => "key: [? \"" + HiddenValue + "\"]",
        () => "key: " + HiddenValue + "\n  other: { }",
        () => "key: " + HiddenValue + "\n  other: [ ]",
        () => "? key\n  : " + HiddenValue,
        () => "key: ?" + HiddenValue,
        () => "?key: " + HiddenValue,
        () => "key: " + HiddenValue + "\n    ? more",
        () => "key: ---" + HiddenValue,
        () => "key: -~" + HiddenValue,
        () => "key: :/" + HiddenValue,
        () => "-key: " + HiddenValue,
        () => "--key: " + HiddenValue,
        () => ":key: " + HiddenValue,
        () => "key: &anchor " + HiddenValue,
        () => "key: &anchor\n    a: " + HiddenValue,
        () => "key: &a " + HiddenValue + "\n  other: *a",
        () => "&anchor key: " + HiddenValue,
        () => "key: !!str " + HiddenValue,
        () => "key: ! " + HiddenValue,
        () => "!!str key: " + HiddenValue,
        () => "key: >\n    " + HiddenValue,
        () => "key: >-\n    " + HiddenValue,
        () => "key: | # comment\n    " + HiddenValue,
        () => "key:\t" + HiddenValue,
        () => "key: a\t" + HiddenValue,
        () => "key: \"\\q" + HiddenValue + "\"",
        () => "key: " + HiddenValue + ": b",
        () => "key: " + HiddenValue + " *|: \"",
        () => "word *other: " + HiddenValue,
        () => "word *other:\n    key: " + HiddenValue,
        () => "key:\n    " + HiddenValue + " *other: ",
        () => "key: \"\\/" + HiddenValue + "\"",
        () => "key: |\n   \t" + HiddenValue,
        () => "key: |\n\n    \t" + HiddenValue,
        () => ": " + HiddenValue,
        () => "<<: " + HiddenValue,
        () => "yes: " + HiddenValue,
        () => "1: " + HiddenValue,
        () => "0x1f: " + HiddenValue,
        () => "1e3: " + HiddenValue,
        () => "0_x1f: " + HiddenValue,
        () => "0_b1: " + HiddenValue,
        () => "1e_+5: " + HiddenValue,
        () => "1_e5: " + HiddenValue,
        () => "+_0x1f: " + HiddenValue,
        () => "._inf: " + HiddenValue,
        () => "_: " + HiddenValue,
        () => "null: " + HiddenValue,
        () => "~: " + HiddenValue,
        () => new string('k', 300) + ": " + HiddenValue,
        () => "key: " + HiddenValue + "\n  other: yes",
        () => "key: " + HiddenValue + "\n  other: Off",
        () => "key: " + HiddenValue + "\n  other: True",
        () => "key: " + HiddenValue + "\n..."
    ];

    [Test]
    [MethodDataSource(nameof(ReadableValues))]
    public async Task AReadableValue_IsTakenLikeKubernetesTakesIt(string form, string expectedValue)
    {
        var manifest = WithData("  " + form + "\n");

        await Assert.That(ProblemOf(manifest)).IsNull();
        await Assert.That(DataValue(manifest)).IsEqualTo(expectedValue);
        await Assert.That(DataValue(manifest.Replace("\n", "\r\n"))).IsEqualTo(expectedValue);
    }

    [Test]
    [Arguments("data: {}")]
    [Arguments("data: []")]
    [Arguments("data:")]
    [Arguments("data: null")]
    [Arguments("data: ~")]
    [Arguments("data:\n- a\n- b")]
    [Arguments("data:\n  - --flag\n  - :8080\n  - -1")]
    [Arguments("data:\n  - - a\n    - b\n  -\n    c: d\n  - {}")]
    [Arguments("data:\n    - name: a\n      value: b\n\n    # comment\n    - name: c")]
    [Arguments("data: [\"a\", 'b']")]
    [Arguments("data: [\"sh\",\"-c\",\"a: b, c # d\"]")]
    [Arguments("data:\n  - [ \"a\" ] # comment")]
    [Arguments("# comment: {a: *b}\ndata:\n# comment\n  a: b")]
    public async Task AReadableStructure_IsAccepted(string lines)
    {
        await Assert.That(ProblemOf(ConfigMap + lines)).IsNull();
        await Assert.That(ProblemOf(ConfigMap + lines + "\n")).IsNull();
    }

    [Test]
    [MethodDataSource(nameof(RefusedForms))]
    public async Task AFormOutsideTheSubset_IsRefusedWithoutItsValue(string form)
    {
        var problem = ProblemOf(WithData("  " + form + "\n"));

        await Assert.That(problem).IsNotNull();
        await Assert.That(problem!).DoesNotContain(HiddenValue);
    }

    [Test]
    [Arguments("%YAML 1.1\n")]
    [Arguments("%TAG ! tag:example.test,2026:\n")]
    public async Task ADirective_IsRefused(string directive)
    {
        await Assert.That(ProblemOf(directive + "---\n" + ConfigMap)).IsNotNull();
    }

    [Test]
    public async Task AJsonDocument_IsRefused()
    {
        await Assert.That(ProblemOf("{\"apiVersion\": \"v1\", \"kind\": \"ConfigMap\"}\n")).IsNotNull();
    }

    [Test]
    [Arguments("  a: b\n  key: *alias\n", "an anchor or alias")]
    [Arguments("  a: b\n  key: {x: y}\n", "a flow mapping with entries")]
    [Arguments("  a: b\n  key: [x]\n", "a flow sequence of anything but quoted texts on one line")]
    [Arguments("  a: b\n  key: !!str x\n", "a tag")]
    [Arguments("  a: b\n  key: >\n    x\n", "a folded block text")]
    [Arguments("  a: b\n  key: yes\n", "a boolean not written as true or false")]
    public async Task ARefusal_NamesTheDocumentTheLineAndTheForm(string dataLines, string expectedForm)
    {
        var problem = ProblemOf(ConfigMap + "---\n" + WithData(dataLines));

        await Assert.That(problem).IsNotNull();
        await Assert.That(problem!).Contains("document 2");
        await Assert.That(problem!).Contains("line 12");
        await Assert.That(problem!).Contains(expectedForm);
    }

    [Test]
    public async Task ADeeplyNestedDocument_IsRefusedInsteadOfEndingTheProcess()
    {
        var nestedSequences = string.Concat(Enumerable.Repeat("- ", LevelsThatEndTheProcess)) + "a\n";

        await Assert.That(ProblemOf(nestedSequences)!).Contains(TooManyLevelsOrNodes);
    }

    [Test]
    public async Task NestedMappings_AreReadUpToTheLevelLimit()
    {
        static string NestedMappings(int levels) =>
            string.Concat(Enumerable.Range(0, levels).Select(level => new string(' ', level) + "a:\n"));

        await Assert.That(ProblemOf(NestedMappings(WorkloadAllowList.MaxDepth))).IsNull();
        await Assert.That(ProblemOf(NestedMappings(WorkloadAllowList.MaxDepth + 1))!).Contains(TooManyLevelsOrNodes);
    }

    [Test]
    [Arguments("\"😀 Öl ä 👩‍🔧\"")]
    [Arguments("'😀 Öl ä 👩‍🔧'")]
    [Arguments("😀 Öl ä 👩‍🔧")]
    [Arguments("[\"😀\", 'Öl ä']")]
    [Arguments("\"😀 Öl\" # 😀 ä")]
    [Arguments("|\n    😀 Öl\n    ä")]
    public async Task RawEmojiAndUmlauts_DoNotShiftWhatFollows(string valueWithWideCharacters)
    {
        var dataLines = $"  first: {valueWithWideCharacters}\n  \"zweiter 😀\": b # c\n";

        var root = (YamlMappingNode)RenderedManifestDocuments.Read(WithData(dataLines)).Roots.Single();
        var data = (YamlMappingNode)root.Children[new YamlScalarNode("data")];
        await Assert.That(((YamlScalarNode)data.Children[1].Value).Value).IsEqualTo("b");

        var expectedLine = ConfigMap.Count(character => character == '\n') + 1 + dataLines.Count(character => character == '\n') + 1;
        await Assert.That(ProblemOf(WithData(dataLines + "  third: &x c\n"))!)
            .Contains($"line {expectedLine}: an anchor or alias");
    }

    [Test]
    public async Task ADocumentWithTooManyNodes_IsRefused()
    {
        var manyItems = "data:\n" + string.Concat(Enumerable.Repeat("- a\n", 200_001));

        await Assert.That(ProblemOf(ConfigMap + manyItems)!).Contains(TooManyLevelsOrNodes);
    }

    [Test]
    public async Task ARefusedForm_IsRefusedByEveryReader()
    {
        var release = new HelmRenderedRelease("1.0.0", WithData("  key: {?kind: a}\n"), []);
        var allowListViolations = await WorkloadAllowList.ManifestViolationsAsync(release, "octo",
            "https://charts.example.test", "app", new WorkloadAllowListOptions(),
            (_, _, _) => Task.FromResult<bool?>(true), CancellationToken.None);

        await Assert.That(WorkloadSecretReferences.Violations(release, "t1-own", "t1-own-octo-secrets", "octo")).IsNotEmpty();
        await Assert.That(AgentHostSecretReferences.Violations(release, "t1-own", "t1-own-octo-secrets")).IsNotEmpty();
        await Assert.That(WorkloadWriteModeBound.Violations(release, "AuditOnly")).IsNotEmpty();
        await Assert.That(WorkloadMcpServerAllowListProof.Violations(release, "",
            WorkloadMcpServerAllowListProof.ChartRule.MayRender)).IsNotEmpty();
        await Assert.That(allowListViolations.Select(violation => violation.Rule))
            .Contains(WorkloadAllowList.RenderedManifestRule);
    }
}
