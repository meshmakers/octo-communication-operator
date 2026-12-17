using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers;

/// <summary>
///     AB#11118: an agent host release may reference only its own Secrets - the operator-owned
///     <c>{release}-octo-secrets</c> and the Secrets its chart renders under the release name.
/// </summary>
public class AgentHostSecretReferencesTests
{
    private const string Release = "acme-65d5c447b420da3fb12381b1";
    private const string OperatorSecret = Release + "-octo-secrets";
    private const string Foreign = "acme-65d5c447b420da3fb12381ff-octo-secrets";

    private static HelmRenderedRelease Rendered(string manifest, params HelmRenderedHook[] hooks) =>
        new(null, manifest, hooks);

    private static string Deployment(params string[] podSpecLines) =>
        string.Join("\n", new[]
        {
            "apiVersion: apps/v1",
            "kind: Deployment",
            "metadata:",
            "  name: agent-host",
            "spec:",
            "  template:",
            "    spec:",
        }.Concat(podSpecLines.Select(l => "      " + l)));

    private static string EnvSecretKeyRef(string secret) => Deployment(
        "containers:",
        "  - name: host",
        "    env:",
        "      - name: X",
        "        valueFrom:",
        "          secretKeyRef:",
        $"            name: {secret}",
        "            key: k");

    private static string EnvFromSecretRef(string secret) => Deployment(
        "containers:",
        "  - name: host",
        "    envFrom:",
        "      - secretRef:",
        $"          name: {secret}");

    private static string SecretVolume(string secret) => Deployment(
        "containers:",
        "  - name: host",
        "volumes:",
        "  - name: v",
        "    secret:",
        $"      secretName: {secret}");

    private static string ProjectedSecret(string secret) => Deployment(
        "containers:",
        "  - name: host",
        "volumes:",
        "  - name: v",
        "    projected:",
        "      sources:",
        "        - secret:",
        $"            name: {secret}");

    public static IEnumerable<Func<(string Form, Func<string, string> Build)>> Forms()
    {
        yield return () => ("secretKeyRef", EnvSecretKeyRef);
        yield return () => ("secretRef", EnvFromSecretRef);
        yield return () => ("secret volume", SecretVolume);
        yield return () => ("projected secret", ProjectedSecret);
    }

    [Test]
    [MethodDataSource(nameof(Forms))]
    public async Task ForeignSecret_IsAViolation((string Form, Func<string, string> Build) form)
    {
        var violations = AgentHostSecretReferences.Violations(Rendered(form.Build(Foreign)), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains(Foreign);
        await Assert.That(violations[0]).Contains("Deployment 'agent-host'");
    }

    [Test]
    [MethodDataSource(nameof(Forms))]
    public async Task OperatorSecret_IsAllowed((string Form, Func<string, string> Build) form)
    {
        var violations =
            AgentHostSecretReferences.Violations(Rendered(form.Build(OperatorSecret)), Release, OperatorSecret);

        await Assert.That(violations).IsEmpty();
    }

    /// <summary>One reference of each form with the given key lines; the indent is the reference mapping's.</summary>
    private static string Reference(string form, params string[] keyLines)
    {
        string[] Keys(string indent) => keyLines.Select(l => indent + l).ToArray();
        return form switch
        {
            "secretKeyRef" => Deployment(new[]
            {
                "containers:", "  - name: host", "    env:", "      - name: X", "        valueFrom:",
                "          secretKeyRef:", "            key: k",
            }.Concat(Keys("            ")).ToArray()),
            "secretRef" => Deployment(new[] { "containers:", "  - name: host", "    envFrom:", "      - secretRef:" }
                .Concat(Keys("          ")).ToArray()),
            "secret volume" => Deployment(new[] { "containers:", "  - name: host", "volumes:", "  - name: v", "    secret:" }
                .Concat(Keys("      ")).ToArray()),
            _ => Deployment(new[]
            {
                "containers:", "  - name: host", "volumes:", "  - name: v", "    projected:", "      sources:",
                "        - secret:",
            }.Concat(Keys("            ")).ToArray()),
        };
    }

    /// <summary>One reference of each form that carries both keys.</summary>
    private static string WithBothKeys(string form, string name, string secretName) =>
        Reference(form, $"name: {name}", $"secretName: {secretName}");

    private static readonly string[] FormNames = ["secretKeyRef", "secretRef", "secret volume", "projected secret"];

    public static IEnumerable<Func<string>> FormsOnly() => FormNames.Select(f => (Func<string>)(() => f));

    /// <summary>The key the kubelet reads for a form, and the other key of the pair.</summary>
    private static (string Read, string Other) KeysOf(string form) =>
        form == "secret volume" ? ("secretName", "name") : ("name", "secretName");

    public static IEnumerable<Func<(string Form, bool ForeignInName)>> FormsWithBothKeys()
    {
        foreach (var form in FormNames)
        {
            yield return () => (form, true);
            yield return () => (form, false);
        }
    }

    [Test]
    [MethodDataSource(nameof(FormsWithBothKeys))]
    public async Task AbuseCase_ForeignSecretBesideAnAllowedOneInTheSameReference_IsAViolation(
        (string Form, bool ForeignInName) c)
    {
        // Kassandra 16b96d19 (major): {secret: {secretName: <own>, name: <foreign>}} passed because only secretName was
        // read, while the kubelet mounts name for a projected source. Every key present must be allowed, in each form.
        var manifest = c.ForeignInName
            ? WithBothKeys(c.Form, Foreign, OperatorSecret)
            : WithBothKeys(c.Form, OperatorSecret, Foreign);

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains(Foreign);
        await Assert.That(violations[0]).Contains(c.ForeignInName ? ".name" : ".secretName");
    }

    [Test]
    [MethodDataSource(nameof(FormsOnly))]
    public async Task BothKeysNamingAllowedSecrets_AreAllowed(string form)
    {
        var manifest = WithBothKeys(form, OperatorSecret, OperatorSecret);

        await Assert.That(AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret)).IsEmpty();
    }

    // Kassandra fac73017 (major, security): YAMLDotNet does not apply a YAML merge key, the Kubernetes decoder
    // (sigs.k8s.io/yaml) does. {<other key>: <own>, <<: {<read key>: <foreign>}} passed the check while the kubelet
    // read the foreign name. Every merge key form, in each reference form, is refused before any name is read.
    public static IEnumerable<Func<(string Form, string Variant)>> FormsWithMergeKeys()
    {
        foreach (var form in FormNames)
        {
            foreach (var variant in new[] { "inline", "alias", "merge tag" })
            {
                yield return () => (form, variant);
            }
        }
    }

    [Test]
    [MethodDataSource(nameof(FormsWithMergeKeys))]
    public async Task AbuseCase_MergeKeyCarryingAForeignName_IsAViolation((string Form, string Variant) c)
    {
        var (read, other) = KeysOf(c.Form);
        var manifest = c.Variant switch
        {
            "inline" => Reference(c.Form, $"{other}: {OperatorSecret}", $"<<: {{{read}: {Foreign}}}"),
            "alias" => Reference(c.Form, $"{other}: {OperatorSecret}", $"x: &f {{{read}: {Foreign}}}", "<<: *f"),
            _ => Reference(c.Form, $"{other}: {OperatorSecret}", $"!!merge m: {{{read}: {Foreign}}}"),
        };

        var refusedForm = c.Variant switch
        {
            "inline" => "merge key",
            "alias" => "an anchor or alias",
            _ => "a tag"
        };

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains(refusedForm);
    }

    [Test]
    [MethodDataSource(nameof(FormsOnly))]
    public async Task AbuseCase_QuotedKeyRepeatingTheReadKey_IsAViolation(string form)
    {
        // A quoted and a plain key are one key for the Kubernetes decoder (the last wins). YAMLDotNet's loader rejects
        // the duplicate today ("cannot be read as YAML"); should it ever load both, IsPlainTree refuses the repeated
        // key. Either way the reference is refused, never read as the allowed name.
        var (read, _) = KeysOf(form);
        var manifest = Reference(form, $"{read}: {OperatorSecret}", $"\"{read}\": {Foreign}");

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0].Contains("cannot be read as YAML") || violations[0].Contains("repeated key"))
            .IsTrue();
    }

    [Test]
    [MethodDataSource(nameof(FormsOnly))]
    public async Task AbuseCase_QuotedReadKeyBesideAnAllowedOtherKey_IsAViolation(string form)
    {
        // A lookup by YamlScalarNode equality missed a quoted key and read only the allowed other key.
        var (read, other) = KeysOf(form);
        var manifest = Reference(form, $"{other}: {OperatorSecret}", $"\"{read}\": {Foreign}");

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains(Foreign);
    }

    [Test]
    public async Task ANameThatIsNoPlainValue_IsAViolation()
    {
        var manifest = Deployment("containers:", "  - name: host", "volumes:", "  - name: v", "    secret:",
            $"      secretName: {OperatorSecret}", "      name: [\"a\", \"b\"]");

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("names no Secret");
    }

    [Test]
    public async Task SecretTheChartRendersUnderTheReleaseName_IsAllowed()
    {
        var own = Release + "-tls";
        var manifest = $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {own}\n---\n{SecretVolume(own)}";

        await Assert.That(AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret)).IsEmpty();
    }

    [Test]
    public async Task ReleaseScopedNameTheChartDoesNotRender_IsAViolation()
    {
        // A name under the release prefix is allowed only for a Secret of this release, not for an arbitrary one.
        var violations =
            AgentHostSecretReferences.Violations(Rendered(SecretVolume(Release + "-tls")), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
    }

    [Test]
    public async Task SecretTheChartRendersUnderAnotherName_IsAViolation()
    {
        var manifest = $"apiVersion: v1\nkind: Secret\nmetadata:\n  name: {Foreign}\n---\n{SecretVolume(Foreign)}";

        await Assert.That(AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task ReferenceInAHook_IsAViolation()
    {
        var violations = AgentHostSecretReferences.Violations(
            Rendered(EnvSecretKeyRef(OperatorSecret),
                new HelmRenderedHook("templates/job.yaml", EnvSecretKeyRef(Foreign), ["pre-install"])),
            Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("hook templates/job.yaml");
    }

    [Test]
    public async Task ReferenceInAnInitContainerOfACronJob_IsAViolation()
    {
        var manifest = string.Join("\n",
            "apiVersion: batch/v1",
            "kind: CronJob",
            "metadata:",
            "  name: c",
            "spec:",
            "  jobTemplate:",
            "    spec:",
            "      template:",
            "        spec:",
            "          initContainers:",
            "            - name: i",
            "              envFrom:",
            "                - secretRef:",
            $"                    name: {Foreign}");

        await Assert.That(AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task ReferenceWithoutAName_IsAViolation()
    {
        var manifest = Deployment("containers:", "  - name: host", "    envFrom:", "      - secretRef: {}");

        var violations = AgentHostSecretReferences.Violations(Rendered(manifest), Release, OperatorSecret);

        await Assert.That(violations.Count).IsEqualTo(1);
        await Assert.That(violations[0]).Contains("names no Secret");
    }

    [Test]
    public async Task NoRenderedRelease_IsAViolation()
    {
        await Assert.That(AgentHostSecretReferences.Violations(null, Release, OperatorSecret).Count).IsEqualTo(1);
    }

    [Test]
    public async Task UnreadableManifest_IsAViolation()
    {
        await Assert.That(AgentHostSecretReferences.Violations(Rendered("a: [unclosed"), Release, OperatorSecret).Count)
            .IsEqualTo(1);
    }

    [Test]
    public async Task ManifestWithoutSecretReferences_HasNoViolation()
    {
        await Assert.That(AgentHostSecretReferences.Violations(
            Rendered(Deployment("containers:", "  - name: host", "    image: x")), Release, OperatorSecret)).IsEmpty();
    }
}
