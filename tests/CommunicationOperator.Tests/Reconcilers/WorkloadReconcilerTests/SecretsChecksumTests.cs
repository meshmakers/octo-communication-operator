using System.Security.Cryptography;
using System.Text;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     The checksum of a release's secret values the generic app chart puts on its pod (<c>checksum/secrets</c>): a
///     salted HMAC passed with <c>--set octoSecretsChecksum</c>, stable across redeploys with the same values, new when a
///     value changes, never a plain hash of a value, and no clear-text value in the values files, the <c>--set</c>
///     arguments or the operator log.
/// </summary>
internal class SecretsChecksumTests : WorkloadReconcilerTestsBase
{
    private const string ApiKey = "s3cr3t-Value-only-in-the-operator-secret";
    private const string Password = "pa55-Word-only-in-the-operator-secret";

    private readonly InMemorySecretStore _secrets;
    private readonly CapturingLogger<WorkloadReconciler> _logger = new();
    private readonly WorkloadReconciler _reconciler;
    private readonly List<string> _valuesFiles = [];
    private readonly List<IReadOnlyDictionary<string, string>> _setValues = [];
    private readonly List<string?> _descriptions = [];

    private static string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);
    private static string SecretName => WorkloadReconciler.SecretName(Release);

    public SecretsChecksumTests()
    {
        _secrets = new InMemorySecretStore(Gateway);
        _reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), _logger);
        Helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(call =>
            {
                _valuesFiles.Add(string.Join("\n", call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText)));
                _setValues.Add(new Dictionary<string, string>(call.ArgAt<IReadOnlyDictionary<string, string>>(5)));
                _descriptions.Add(call.ArgAt<string?>(6));
                return Task.CompletedTask;
            });
    }

    private static WorkloadDeployedDto App(string apiKey = ApiKey, string password = Password) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "octo-mesh-app",
        ChartVersion = "0.1.0",
        ValuesYaml = "replicaCount: 1\n",
        Values =
        [
            new ValueOverrideDto { Path = "configFile.name", Value = "settings.json" },
            new ValueOverrideDto { Path = "configFile.content", Value = "{\"name\": \"Site A\"}" },
            new ValueOverrideDto { Path = "secretEnv.API_KEY", Value = apiKey, IsSecret = true },
            new ValueOverrideDto { Path = "secretFiles.db-password", Value = password, IsSecret = true },
        ],
    };

    private string Checksum(int deploy) => _setValues[deploy][OperatorSecretChecksum.ValuePath];

    [Test]
    public async Task Deploy_PassesAChecksum_AndKeepsTheSaltInTheOperatorSecret()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);

        var salt = _secrets[SecretName].Metadata.Annotations[OperatorSecretChecksum.SaltAnnotation];
        using var _ = Assert.Multiple();
        await Assert.That(Checksum(0)).Matches("^[0-9a-f]{64}$");
        await Assert.That(Convert.FromBase64String(salt).Length).IsEqualTo(32);
        await Assert.That(Checksum(0)).IsEqualTo(OperatorSecretChecksum.Compute(salt,
            App().Values.Where(v => v.IsSecret)));
    }

    [Test]
    public async Task Checksum_IsNoPlainHashOfAValue()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);

        string Sha256(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))
            .ToLowerInvariant();
        var unsalted = OperatorSecretChecksum.Compute(Convert.ToBase64String(new byte[32]),
            App().Values.Where(v => v.IsSecret));
        using var _ = Assert.Multiple();
        await Assert.That(Checksum(0)).IsNotEqualTo(Sha256(ApiKey));
        await Assert.That(Checksum(0)).IsNotEqualTo(Sha256(Password));
        await Assert.That(Checksum(0)).IsNotEqualTo(Sha256(ApiKey + Password));
        await Assert.That(Checksum(0)).IsNotEqualTo(unsalted);
    }

    [Test]
    public async Task Redeploy_WithTheSameValues_KeepsSaltAndChecksum()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);
        var salt = _secrets[SecretName].Metadata.Annotations[OperatorSecretChecksum.SaltAnnotation];

        await _reconciler.DeployAsync(App() with { ValuesYaml = "replicaCount: 1\n# changed\n" },
            CancellationToken.None);

        using var _ = Assert.Multiple();
        await Assert.That(Checksum(1)).IsEqualTo(Checksum(0));
        await Assert.That(_secrets[SecretName].Metadata.Annotations[OperatorSecretChecksum.SaltAnnotation])
            .IsEqualTo(salt);
    }

    [Test]
    public async Task Redeploy_WithAChangedValue_ChangesTheChecksum()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);

        await _reconciler.DeployAsync(App(password: "rotated-" + Password), CancellationToken.None);

        await Assert.That(Checksum(1)).IsNotEqualTo(Checksum(0));
    }

    [Test]
    public async Task ForeignSecret_ItsSaltIsNotReused()
    {
        // A Secret of the release's name the workload does not own (no operator labels) neither lends its salt nor is
        // replaced; the deploy is refused before helm runs.
        _secrets.Put(SecretName, "x", "y");
        _secrets[SecretName].Metadata.Annotations = new Dictionary<string, string>
        {
            [OperatorSecretChecksum.SaltAnnotation] = Convert.ToBase64String(new byte[32]),
        };

        await Assert.That(async () => await _reconciler.DeployAsync(App(), CancellationToken.None)).Throws<Exception>();
        await Assert.That(_setValues).IsEmpty();
    }

    [Test]
    public async Task NoSecretValues_NoChecksum()
    {
        await _reconciler.DeployAsync(App() with { Values = App().Values.Where(v => !v.IsSecret).ToArray() },
            CancellationToken.None);

        await Assert.That(_setValues[0].ContainsKey(OperatorSecretChecksum.ValuePath)).IsFalse();
    }

    [Test]
    public async Task ClearText_IsInNoValuesFileSetArgumentOrLogLine()
    {
        // Abuse cases 5 and 6: the clear text lives in the operator Secret only.
        await _reconciler.DeployAsync(App(), CancellationToken.None);

        var everything = string.Join("\n", _valuesFiles) + "\n" +
                         string.Join("\n", _setValues.SelectMany(s => s.Select(kv => kv.Key + "=" + kv.Value))) + "\n" +
                         string.Join("\n", _logger.TextsWithExceptions.Select(e => e.Text));
        using var _ = Assert.Multiple();
        await Assert.That(everything).DoesNotContain(ApiKey);
        await Assert.That(everything).DoesNotContain(Password);
        await Assert.That(_valuesFiles[0]).Contains("secretKeyRef");
        await Assert.That(Encoding.UTF8.GetString(_secrets[SecretName].Data["secretEnv.API_KEY"])).IsEqualTo(ApiKey);
    }

    [Test]
    public async Task Compute_IgnoresOrder_AndSeparatesPathFromValue()
    {
        var salt = OperatorSecretChecksum.NewSalt();
        ValueOverrideDto Entry(string path, string value) => new() { Path = path, Value = value, IsSecret = true };

        using var _ = Assert.Multiple();
        await Assert.That(OperatorSecretChecksum.Compute(salt, [Entry("a", "1"), Entry("b", "2")]))
            .IsEqualTo(OperatorSecretChecksum.Compute(salt, [Entry("b", "2"), Entry("a", "1")]));
        await Assert.That(OperatorSecretChecksum.Compute(salt, [Entry("a", "bc")]))
            .IsNotEqualTo(OperatorSecretChecksum.Compute(salt, [Entry("ab", "c")]));
    }

    // Abuse case 13: the desired-state fingerprint in the helm revision description (readable by everyone who may read
    // the release) is never a hash computed over a clear-text secret value.

    [Test]
    public async Task HelmDescription_IsTheFingerprintOverTheSaltedChecksum_NotOverAClearTextValue()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);

        var salt = _secrets[SecretName].Metadata.Annotations[OperatorSecretChecksum.SaltAnnotation];
        var expected = WorkloadReconciler.DeployStampPrefix + WorkloadReconciler.DesiredStateFingerprint(App(), Options,
            OperatorSecretChecksum.Compute(salt, App().Values.Where(v => v.IsSecret)));
        using var _ = Assert.Multiple();
        await Assert.That(_descriptions[0]).IsEqualTo(expected);
        await Assert.That(_descriptions[0]!).DoesNotContain(ApiKey);
        await Assert.That(_descriptions[0]!).DoesNotContain(Password);
        await Assert.That(_descriptions[0]).IsNotEqualTo(WorkloadReconciler.DeployStampPrefix + RawValueHash(App()));
    }

    [Test]
    public async Task Fingerprint_TakesNoClearTextSecretOrRepositoryPassword_OnlyTheChecksum()
    {
        // With the same checksum argument the clear-text values make no difference: no raw value enters the hash.
        var one = WorkloadReconciler.DesiredStateFingerprint(App() with { RepositoryPassword = "repo-one" }, Options,
            "checksum");
        var other = WorkloadReconciler.DesiredStateFingerprint(
            App(apiKey: "other-key", password: "other-password") with { RepositoryPassword = "repo-two" }, Options,
            "checksum");
        var otherChecksum = WorkloadReconciler.DesiredStateFingerprint(App(), Options, "another-checksum");

        using var _ = Assert.Multiple();
        await Assert.That(other).IsEqualTo(one);
        await Assert.That(otherChecksum).IsNotEqualTo(one);
    }

    [Test]
    public async Task Fingerprint_WithoutSecretValues_IsUnchangedByTheFix()
    {
        // A workload without secret values keeps its fingerprint, so an operator upgrade redeploys none of them.
        var plain = App() with { Values = App().Values.Where(v => !v.IsSecret).ToArray() };

        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(plain, Options, null))
            .IsEqualTo(RawValueHash(plain));
    }

    [Test]
    public async Task Fingerprint_WithARepositoryPassword_ChangesOnceAndIgnoresThePassword()
    {
        // A workload without secret values but with a password-protected chart repository: the password no longer
        // enters the hash, so its fingerprint differs from the earlier one (one redeploy after the operator upgrade)
        // and no longer depends on the password.
        var plain = App() with { Values = App().Values.Where(v => !v.IsSecret).ToArray() };
        var withPassword = plain with { RepositoryPassword = "repo-password" };
        var rotated = plain with { RepositoryPassword = "rotated-repo-password" };

        var fingerprint = WorkloadReconciler.DesiredStateFingerprint(withPassword, Options, null);

        using var _ = Assert.Multiple();
        await Assert.That(fingerprint).IsNotEqualTo(RawValueHash(withPassword));
        await Assert.That(WorkloadReconciler.DesiredStateFingerprint(rotated, Options, null)).IsEqualTo(fingerprint);
        await Assert.That(fingerprint).IsEqualTo(WorkloadReconciler.DesiredStateFingerprint(plain, Options, null));
    }

    [Test]
    public async Task HelmDescription_ChangesWithASecretValue()
    {
        await _reconciler.DeployAsync(App(), CancellationToken.None);
        await _reconciler.DeployAsync(App(password: "rotated-" + Password), CancellationToken.None);

        await Assert.That(_descriptions[1]).IsNotEqualTo(_descriptions[0]);
    }

    [Test]
    public async Task Reconciliation_OfTheDeployedSecrets_NeedsNoHelmRun()
    {
        // AB#6471 with secret values: the stamp uses the salt the operator Secret keeps, so a re-sent dispatch of the
        // same desired state matches the deployed revision; a changed secret value does not.
        await _reconciler.DeployAsync(App(), CancellationToken.None);
        Helm.GetLatestReleaseRevisionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new HelmReleaseRevision(1, "deployed", _descriptions[0]));

        await _reconciler.DeployAsync(App() with { IsReconciliation = true }, CancellationToken.None);
        var afterSame = _descriptions.Count;
        await _reconciler.DeployAsync(App(password: "rotated-" + Password) with { IsReconciliation = true },
            CancellationToken.None);

        using var _ = Assert.Multiple();
        await Assert.That(afterSame).IsEqualTo(1);
        await Assert.That(_descriptions.Count).IsEqualTo(2);
    }

    /// <summary>The fingerprint as it was before AB#10378: a truncated SHA-256 over the DTO with its clear-text values.</summary>
    private string RawValueHash(WorkloadDeployedDto workload)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(workload with { IsReconciliation = false });
        var context = WorkloadContextValuesBuilder.Build(Options, workload) ?? string.Empty;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json + "\n--context--\n" + context));
        return Convert.ToHexString(hash, 0, 16).ToLowerInvariant();
    }
}
