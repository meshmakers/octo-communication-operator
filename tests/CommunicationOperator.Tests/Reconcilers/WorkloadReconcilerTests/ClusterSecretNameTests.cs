using System.Net;
using System.Text.RegularExpressions;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Cluster secrets go only into a Secret no earlier pod or revision of the release can name: an installed release
///     the operator never judged (flag switched on, kind changed, rolled back to) must not get them.
/// </summary>
internal partial class ClusterSecretNameTests : WorkloadReconcilerTestsBase
{
    private const string MongoPassword = "mongo-user-pwd";
    private const string MongoKey = "secrets.databaseUser";

    private readonly InMemorySecretStore _secrets;
    private readonly CapturingLogger<WorkloadReconciler> _logger = new();
    private readonly WorkloadReconciler _reconciler;
    private readonly List<string> _helmValues = [];

    private static string Release => WorkloadReconciler.ReleaseName(TenantId, WorkloadRtId);
    private static string FixedName => WorkloadReconciler.SecretName(Release);

    private static Dictionary<string, string> OperatorLabels => new()
    {
        ["octo-mesh.meshmakers.io/tenant"] = TenantId,
        ["octo-mesh.meshmakers.io/workload-rt-id"] = WorkloadRtId,
        ["octo-mesh.meshmakers.io/managed-by"] = "communication-operator",
    };

    public ClusterSecretNameTests()
    {
        _secrets = new InMemorySecretStore(Gateway);
        _reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), _logger);
        Options.BrokerPassword = "rabbit-pwd";
        Options.ClusterSecrets.MongodbUserPassword = MongoPassword;
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry(),
                []));
        OnUpgrade(() => { });
    }

    private void OnUpgrade(Action duringUpgrade) =>
        Helm.UpgradeInstallAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(), Arg.Any<string?>(),
                Arg.Any<CancellationToken>(), Arg.Any<bool>())
            .Returns(call =>
            {
                _helmValues.Add(string.Join("\n", call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText)));
                duringUpgrade();
                return Task.CompletedTask;
            });

    private static WorkloadDeployedDto Adapter(bool receivesClusterSecrets = true) => new()
    {
        TenantId = TenantId,
        DeploymentSiteRtId = DeploymentSiteRtId,
        WorkloadRtId = WorkloadRtId,
        WorkloadName = WorkloadName,
        WorkloadType = WorkloadTypeDto.Adapter,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "octo-mesh-adapter",
        ChartVersion = "1.2.3",
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = string.Empty,
        Values = [],
    };

    private Task Deploy(WorkloadDeployedDto workload) => _reconciler.DeployAsync(workload, CancellationToken.None);

    private string SingleNewName(params string[] knownNames) => _secrets.Names.Except(knownNames).Single();

    private static string RandomPartOf(string secretName) =>
        secretName[(Release.Length + 1)..^"-octo-secrets".Length];

    [Test]
    public async Task FlagSwitchedOnOverAnUnjudgedRelease_ItsSecretNeverHoldsAClusterSecret()
    {
        _secrets.Put(FixedName, "secrets.rabbitmq", "rabbit-pwd", OperatorLabels);
        var fixedSecretDuringUpgrade = Array.Empty<string>();
        var newName = string.Empty;
        OnUpgrade(() =>
        {
            fixedSecretDuringUpgrade = _secrets[FixedName].Data.Keys.ToArray();
            newName = SingleNewName(FixedName);
        });

        await Deploy(Adapter());

        await Assert.That(fixedSecretDuringUpgrade).IsEquivalentTo(new[] { "secrets.rabbitmq" });
        await Assert.That(newName).Matches("^" + Release + "-cs[0-9a-f]{32}-octo-secrets$");
        await Assert.That(_secrets[newName].Data.ContainsKey(MongoKey)).IsTrue();
        await Assert.That(_helmValues.Single()).Contains(newName);
        await Gateway.DidNotReceive().CreateSecretAsync(Arg.Any<string>(),
            Arg.Is<V1Secret>(secret => secret.Metadata.Name == FixedName), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AgentHostChangedToAnAdapter_ItsSecretNeverHoldsAClusterSecret()
    {
        var agentHost = Adapter() with
        {
            WorkloadType = WorkloadTypeDto.AgentHost,
            ChartName = "octo-mesh-agent-host",
            Values = [new ValueOverrideDto { Path = "secrets.hostClientSecret", Value = "host", IsSecret = true }],
        };
        await Deploy(agentHost);
        var namesOfTheAgentHost = _secrets.Names;
        var agentHostSecretDuringUpgrade = Array.Empty<string>();
        OnUpgrade(() => agentHostSecretDuringUpgrade = _secrets[FixedName].Data.Keys.ToArray());

        await Deploy(Adapter());

        await Assert.That(namesOfTheAgentHost).IsEquivalentTo(new[] { FixedName });
        await Assert.That(agentHostSecretDuringUpgrade).IsEquivalentTo(new[] { "secrets.hostClientSecret" });
    }

    [Test]
    public async Task EveryFlaggedDeploy_TakesANewName()
    {
        await Deploy(Adapter());
        var firstName = SingleNewName();
        await Deploy(Adapter());
        var secondName = SingleNewName();

        await Assert.That(secondName).IsNotEqualTo(firstName);
        await Assert.That(firstName.Length).IsLessThanOrEqualTo(253);
    }

    [Test]
    public async Task SuccessfulDeploy_RemovesTheFixedAndEveryEarlierSecretOnlyAfterTheUpgrade()
    {
        var earlierName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(FixedName, MongoKey, "left by an operator before this rule", OperatorLabels);
        _secrets.Put(earlierName, MongoKey, "old", OperatorLabels);
        IReadOnlyCollection<string> namesDuringUpgrade = [];
        OnUpgrade(() => namesDuringUpgrade = _secrets.Names);

        await Deploy(Adapter());

        await Assert.That(namesDuringUpgrade).Contains(FixedName);
        await Assert.That(namesDuringUpgrade).Contains(earlierName);
        await Assert.That(_secrets.Names.Count).IsEqualTo(1);
        await Assert.That(_secrets.Names).DoesNotContain(FixedName);
        await Assert.That(_secrets.Names).DoesNotContain(earlierName);
    }

    /// <summary>
    ///     test-2 after the revert (AB#10774, 2026-12-19): the release runs on the plain Secret the reverted operator
    ///     wrote (its labels include the deployment site), and the random Secret of 2026-12-18 is orphaned. The first
    ///     deploy of the restored operator removes both, and nothing of another release.
    /// </summary>
    [Test]
    public async Task FirstDeployAfterTheRevert_RemovesThePlainAndTheOrphanedRandomSecretOfThisReleaseOnly()
    {
        var revertedOperatorLabels = OperatorLabels;
        revertedOperatorLabels["octo-mesh.meshmakers.io/deployment-site-rt-id"] = DeploymentSiteRtId;
        var orphanedName = OperatorSecretName.NewRandom(Release);
        var otherRelease = WorkloadReconciler.ReleaseName("other_tenant", WorkloadRtId);
        var otherTenantLabels = OperatorLabels;
        otherTenantLabels["octo-mesh.meshmakers.io/tenant"] = "other_tenant";
        var otherReleaseRandomName = OperatorSecretName.NewRandom(otherRelease);
        var otherReleaseFixedName = WorkloadReconciler.SecretName(otherRelease);
        _secrets.Put(FixedName, MongoKey, "written by the reverted operator", revertedOperatorLabels);
        _secrets.Put(orphanedName, MongoKey, "orphaned since the revert", OperatorLabels);
        _secrets.Put(otherReleaseRandomName, MongoKey, "of another release", otherTenantLabels);
        _secrets.Put(otherReleaseFixedName, MongoKey, "of another release", otherTenantLabels);

        await Deploy(Adapter());

        var newName = SingleNewName(otherReleaseRandomName, otherReleaseFixedName);
        await Assert.That(OperatorSecretName.IsRandomOf(Release, newName)).IsTrue();
        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { newName, otherReleaseRandomName, otherReleaseFixedName });
    }

    [Test]
    public async Task DeployWithoutTheFlagAndWithoutAnyClusterSecret_RemovesAnOrphanedRandomSecretOfThisRelease()
    {
        Options.BrokerPassword = null;
        var orphanedName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(orphanedName, MongoKey, "orphaned since the revert", OperatorLabels);

        await Deploy(Adapter(receivesClusterSecrets: false) with
        {
            Values = [new ValueOverrideDto { Path = "secrets.own", Value = "own", IsSecret = true }],
        });

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { FixedName });
    }

    /// <summary>
    ///     AB#11233 with #69: an adapter without the flag still gets the broker password, so it gets a new random
    ///     Secret, and the orphaned one of the revert is removed all the same.
    /// </summary>
    [Test]
    public async Task DeployWithoutTheFlagWithTheBrokerPassword_RemovesAnOrphanedRandomSecretOfThisRelease()
    {
        var orphanedName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(orphanedName, MongoKey, "orphaned since the revert", OperatorLabels);

        await Deploy(Adapter(receivesClusterSecrets: false));

        var newName = _secrets.Names.Single();
        await Assert.That(newName).IsNotEqualTo(orphanedName);
        await Assert.That(OperatorSecretName.IsRandomOf(Release, newName)).IsTrue();
    }

    [Test]
    public async Task SuccessfulDeploy_KeepsSecretsThatAreNotOfThisReleaseOrNotTheOperators()
    {
        var foreignName = OperatorSecretName.NewRandom(Release + "x");
        var chartSecretName = Release + "-tls-octo-secrets";
        _secrets.Put(foreignName, MongoKey, "other", OperatorLabels);
        _secrets.Put(chartSecretName, "tls", "chart", OperatorLabels);

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).Contains(foreignName);
        await Assert.That(_secrets.Names).Contains(chartSecretName);
    }

    [Test]
    public async Task FixedNameTakenByASecretThatIsNotTheOperators_IsLeftAlone()
    {
        _secrets.Put(FixedName, "other", "not the operator's");

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).Contains(FixedName);
        await Assert.That(_secrets[FixedName].Data.Keys).IsEquivalentTo(new[] { "other" });
    }

    [Test]
    public async Task ChartThatNamesTheFixedSecretOfItsOwnRelease_IsRefusedWithClusterSecrets()
    {
        RenderSecretReference(_ => FixedName);

        await Assert.That(async () => await Deploy(Adapter())).Throws<WorkloadSecretReferenceException>();

        await Assert.That(_secrets.Names).IsEmpty();
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    /// <summary>
    ///     AB#11233: a chart that names a foreign ServiceAccount is refused before the clean-up, so neither the plain
    ///     Secret of the reverted operator nor an orphaned random Secret is removed, and no new Secret is written.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ChartThatNamesAForeignServiceAccount_IsRefusedAndRemovesNoSecret(bool receivesClusterSecrets)
    {
        var orphanedName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(FixedName, MongoKey, "written by the reverted operator", OperatorLabels);
        _secrets.Put(orphanedName, MongoKey, "orphaned since the revert", OperatorLabels);
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.2.3",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      serviceAccountName: communication-operator\n" +
                "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry(),
                []));

        await Assert.That(async () => await Deploy(Adapter(receivesClusterSecrets)))
            .Throws<WorkloadServiceAccountException>();

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { FixedName, orphanedName });
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task ChartThatTakesTheNameFromTheValues_Deploys()
    {
        RenderSecretReference(values => RandomName().Match(values).Value);

        await Deploy(Adapter());

        await Assert.That(_helmValues.Single()).Contains(SingleNewName());
    }

    [GeneratedRegex("[a-z0-9-]+-cs[0-9a-f]{32}-octo-secrets")]
    private static partial Regex RandomName();

    private void RenderSecretReference(Func<string, string> secretNameFromValues) =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var values = string.Join("\n", call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText));
                return new HelmRenderedRelease("1.2.3",
                    "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                    "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                    "          env:\n" +
                    $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                    McpServerAllowListEnvironmentEntry() +
                    "            - name: DB\n              valueFrom:\n                secretKeyRef:\n" +
                    $"                  name: {secretNameFromValues(values)}\n                  key: secrets.databaseUser\n",
                    []);
            });

    [Test]
    public async Task FixedSecretThatCannotBeRemoved_FailsTheDeployWithoutAName()
    {
        _secrets.Put(FixedName, MongoKey, "old", OperatorLabels);
        Gateway.DeleteSecretAsync(Arg.Any<string>(), FixedName, Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpOperationException("Forbidden"));

        var failure = await Assert.That(async () => await Deploy(Adapter())).Throws<OperatorSecretException>();

        await Assert.That(failure!.Message).Contains("deployed");
    }

    [Test]
    public async Task SecretAnOverlappingDeployWroteMeanwhile_IsKept()
    {
        var overlappingName = OperatorSecretName.NewRandom(Release);
        OnUpgrade(() => _secrets.Put(overlappingName, MongoKey, "other pod", OperatorLabels));

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).Contains(overlappingName);
        await Assert.That(_secrets.Names.Count).IsEqualTo(2);
    }

    [Test]
    public async Task SecretTheOverlappingDeployRemovedAlready_DoesNotFailThisOne()
    {
        var earlierName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(earlierName, MongoKey, "old", OperatorLabels);
        Gateway.DeleteSecretAsync(Arg.Any<string>(), earlierName, Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpOperationException("gone")
            {
                Response = new HttpResponseMessageWrapper(new HttpResponseMessage(HttpStatusCode.NotFound), string.Empty),
            });

        await Deploy(Adapter());

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task OperatorDiedBetweenTheSecretAndTheUpgrade_TheNextDeployRemovesTheLeftover()
    {
        OnUpgrade(() => throw new OperationCanceledException());
        await Assert.That(async () => await Deploy(Adapter())).Throws<OperationCanceledException>();
        var leftoverName = SingleNewName();
        OnUpgrade(() => { });

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).DoesNotContain(leftoverName);
        await Assert.That(_secrets.Names.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FailedUpgradeThatWasRolledBack_KeepsTheSecretOfTheActiveRevisionAndRemovesItsOwn()
    {
        await Deploy(Adapter());
        var activeName = SingleNewName();
        _secrets.NamesInUse.Add(activeName);
        OnUpgrade(() => throw new HelmException("upgrade", 1, string.Empty, "context deadline exceeded"));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();
        }

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { activeName });
    }

    [Test]
    public async Task FailedUpgradeOverAReleaseScaledToZero_KeepsTheSecretOfTheActiveRevision()
    {
        await Deploy(Adapter());
        var activeName = SingleNewName();
        OnUpgrade(() => throw new HelmException("upgrade", 1, string.Empty, "context deadline exceeded"));

        await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { activeName });
    }

    [Test]
    public async Task FailedUpgradeWithoutARollback_KeepsItsSecretWhileALivePodNamesItAndNoLonger()
    {
        var failedName = string.Empty;
        OnUpgrade(() =>
        {
            failedName = SingleNewName();
            _secrets.NamesInUse.Add(failedName);
            throw new HelmException("upgrade", 1, string.Empty, "rollback failed");
        });
        await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();
        var namesWhileInUse = _secrets.Names;

        _secrets.NamesInUse.Clear();
        OnUpgrade(() => throw new HelmException("upgrade", 1, string.Empty, "rollback failed"));
        await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();

        await Assert.That(namesWhileInUse).IsEquivalentTo(new[] { failedName });
        await Assert.That(_secrets.Names).IsEmpty();
    }

    [Test]
    public async Task FailedCleanUpAfterAFailedUpgrade_StillReportsTheUpgradeError()
    {
        OnUpgrade(() => throw new HelmException("upgrade", 1, string.Empty, "context deadline exceeded"));
        Gateway.GetSecretNamesInUseAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(),
            Arg.Any<CancellationToken>()).ThrowsAsync(new HttpOperationException("Forbidden"));

        var failure = await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();

        await Assert.That(failure!.Message).Contains("context deadline exceeded");
        await Assert.That(_secrets.Names.Count).IsEqualTo(1);
    }

    [Test]
    public async Task FlagSwitchedOffWithoutAnyOtherClusterSecret_WritesTheFixedNameAndRemovesTheClusterSecret()
    {
        Options.BrokerPassword = null;
        await Deploy(Adapter());
        var flaggedName = SingleNewName();

        await Deploy(Adapter(receivesClusterSecrets: false) with
        {
            Values = [new ValueOverrideDto { Path = "secrets.own", Value = "own", IsSecret = true }],
        });

        await Assert.That(_secrets.Names).IsEquivalentTo(new[] { FixedName });
        await Assert.That(_secrets[FixedName].Data.ContainsKey(MongoKey)).IsFalse();
        await Assert.That(flaggedName).IsNotEqualTo(FixedName);
    }

    [Test]
    public async Task FlagSwitchedOffWithTheBrokerPassword_WritesANewRandomNameWithoutTheDataStoreSecret()
    {
        await Deploy(Adapter());
        var flaggedName = SingleNewName();

        await Deploy(Adapter(receivesClusterSecrets: false));

        var unflaggedName = _secrets.Names.Single();
        await Assert.That(unflaggedName).IsNotEqualTo(flaggedName);
        await Assert.That(unflaggedName).IsNotEqualTo(FixedName);
        await Assert.That(_secrets[unflaggedName].Data.Keys).IsEquivalentTo(new[] { "secrets.rabbitmq" });
    }

    [Test]
    public async Task Undeploy_RemovesTheFixedAndEveryRandomSecret()
    {
        _secrets.Put(FixedName, MongoKey, "old", OperatorLabels);
        _secrets.Put(OperatorSecretName.NewRandom(Release), MongoKey, "one", OperatorLabels);
        _secrets.Put(OperatorSecretName.NewRandom(Release), MongoKey, "two", OperatorLabels);

        await _reconciler.UndeployAsync(new WorkloadUndeployedDto
        {
            TenantId = TenantId,
            DeploymentSiteRtId = DeploymentSiteRtId,
            WorkloadRtId = WorkloadRtId,
            WorkloadName = WorkloadName,
            WorkloadType = WorkloadTypeDto.Adapter,
        }, CancellationToken.None);

        await Assert.That(_secrets.Names).IsEmpty();
    }

    [Test]
    public async Task SecretsOfAnotherTenantWithTheSameReleaseName_StayAfterADeploy()
    {
        var otherTenantLabels = OperatorLabels;
        otherTenantLabels["octo-mesh.meshmakers.io/tenant"] = "other_tenant";
        var otherRandomName = OperatorSecretName.NewRandom(Release);
        _secrets.Put(FixedName, MongoKey, MongoPassword, otherTenantLabels);
        _secrets.Put(otherRandomName, MongoKey, MongoPassword, otherTenantLabels);

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).Contains(FixedName);
        await Assert.That(_secrets.Names).Contains(otherRandomName);
    }

    [Test]
    public async Task EarlierSecretWhoseTenantLabelDiffersOnlyInCase_IsRemoved()
    {
        var earlierLabels = OperatorLabels;
        earlierLabels["octo-mesh.meshmakers.io/tenant"] = TenantId.ToUpperInvariant();
        _secrets.Put(FixedName, MongoKey, MongoPassword, earlierLabels);

        await Deploy(Adapter());

        await Assert.That(_secrets.Names).DoesNotContain(FixedName);
    }

    [Test]
    public async Task TheRandomName_ReachesNoErrorAndNoLogAboveDebug()
    {
        var randomPart = string.Empty;
        OnUpgrade(() =>
        {
            var secretName = SingleNewName();
            randomPart = RandomPartOf(secretName);
            Diagnostics.CollectAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>()).Returns($"Event Pod/adapter: FailedMount — secret \"{secretName}\" not found");
            throw new HelmException("upgrade", 1, secretName, $"couldn't find key x in Secret octo/{secretName}");
        });

        var failure = await Assert.That(async () => await Deploy(Adapter())).Throws<HelmException>();

        await Assert.That(randomPart).IsNotEmpty();
        await Assert.That(failure!.ToString()).DoesNotContain(randomPart);
        await Assert.That(failure.StdErr + failure.StdOut).DoesNotContain(randomPart);
        await Assert.That(failure.Message).Contains("FailedMount");
        await AssertNoLogAboveDebugContains(randomPart);
    }

    [Test]
    public async Task SecretThatCannotBeWritten_ErrorDoesNotNameIt()
    {
        var randomPart = string.Empty;
        Gateway.CreateSecretAsync(Arg.Any<string>(), Arg.Any<V1Secret>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var secretName = call.Arg<V1Secret>().Metadata.Name;
                randomPart = RandomPartOf(secretName);
                throw new HttpOperationException($"secrets \"{secretName}\" already exists");
            });

        var failure = await Assert.That(async () => await Deploy(Adapter())).Throws<OperatorSecretException>();

        await Assert.That(randomPart).IsNotEmpty();
        await Assert.That(failure!.ToString()).DoesNotContain(randomPart);
        await AssertNoLogAboveDebugContains(randomPart);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    public async Task SuccessfulDeploy_LogsNoNameAboveDebug()
    {
        await Deploy(Adapter());

        await AssertNoLogAboveDebugContains(RandomPartOf(SingleNewName()));
    }

    private async Task AssertNoLogAboveDebugContains(string randomPart)
    {
        var loggedTexts = _logger.TextsWithExceptions.Where(entry => entry.Level > LogLevel.Debug)
            .Select(entry => entry.Text);
        await Assert.That(loggedTexts.Any(text => text.Contains(randomPart))).IsFalse();
    }
}
