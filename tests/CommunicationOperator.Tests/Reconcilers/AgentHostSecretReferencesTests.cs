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
