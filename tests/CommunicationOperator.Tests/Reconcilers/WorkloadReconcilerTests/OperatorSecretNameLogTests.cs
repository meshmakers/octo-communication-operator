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
///     A chart can give any object the random name of an operator Secret, its own or another release's. Whatever the
///     operator then logs above Debug or throws must not carry the random part.
/// </summary>
internal partial class OperatorSecretNameLogTests : WorkloadReconcilerTestsBase
{
    private const string RedactedName = "-***-octo-secrets";

    private static readonly string OtherReleaseName = OperatorSecretName.NewRandom("other-65d5c447b420da3fb12381b2");

    private readonly CapturingLogger<WorkloadReconciler> _logger = new();
    private readonly WorkloadReconciler _reconciler;
    private string _renderedName = string.Empty;

    public OperatorSecretNameLogTests()
    {
        Options.BrokerPassword = "rabbit-pwd";
        _reconciler = new WorkloadReconciler(Helm, Gateway, Diagnostics, ServiceProvider,
            Microsoft.Extensions.Options.Options.Create(Options),
            new StaticOptionsMonitor<WorkloadAllowListOptions>(AllowList), _logger);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AllowListAudit_LogsTheViolationWithoutTheRandomPart(bool ownName)
    {
        AllowList.Mode = WorkloadAllowListMode.Audit;
        Render(ownName, deploymentName: _ => "adapter", configMapName: name => name);

        await Deploy();

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Warning));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AllowListEnforce_LogsAndReportsTheViolationWithoutTheRandomPart(bool ownName)
    {
        AllowList.Mode = WorkloadAllowListMode.Enforce;
        AllowList.HelmRepositories = ["https://meshmakers.github.io/charts"];
        Render(ownName, deploymentName: _ => "adapter", configMapName: name => name);

        var failure = await Assert.That(async () => await Deploy()).Throws<WorkloadAllowListException>();

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Error));
        await AssertOnlyRedactedIn(failure!.ToString());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task McpServerAllowListRefusal_LogsAndReportsWithoutTheRandomPart(bool ownName)
    {
        Render(ownName, deploymentName: name => name, mcpServerAllowList: "https://foreign.example");

        var failure = await Assert.That(async () => await Deploy()).Throws<WorkloadWriteModeBoundException>();

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Error));
        await AssertOnlyRedactedIn(failure!.ToString());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TypeRolesModeRefusal_LogsAndReportsWithoutTheRandomPart(bool ownName)
    {
        Render(ownName, deploymentName: name => name, typeRolesMode: "Off");

        var failure = await Assert.That(async () => await Deploy()).Throws<WorkloadWriteModeBoundException>();

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Error));
        await AssertOnlyRedactedIn(failure!.ToString());
    }

    [Test]
    public async Task RandomNameTakenByAForeignSecret_LogsAndReportsWithoutTheRandomPart()
    {
        Render(ownName: true, deploymentName: _ => "adapter");
        Gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(OperatorSecret(managedBy: "someone-else"));

        var failure = await Assert.That(async () => await Deploy()).Throws<WorkloadSecretReferenceException>();

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Error));
        await AssertOnlyRedactedIn(failure!.ToString());
    }

    [Test]
    public async Task OwnerReferenceThatCannotBeWritten_LogsWithoutTheRandomPart()
    {
        Render(ownName: true, deploymentName: name => name);
        Gateway.TryGetDeploymentSiteOwnerReferenceAsync(Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<CancellationToken>()).Returns(new V1OwnerReference { Name = "site", Uid = "uid" });
        Gateway.SetDeploymentOwnerReferenceByInstanceAsync(Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<V1OwnerReference>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(_ => new HttpOperationException($"deployments.apps \"{_renderedName}\" is forbidden"));

        await Deploy(WorkloadTypeDto.AdapterPool);

        await AssertOnlyRedactedIn(LoggedAt(LogLevel.Warning));
        var ownerReferenceWarning = _logger.PropertyEntries.Single(entry =>
            entry.Level == LogLevel.Warning && entry.Properties.ContainsKey("ExceptionType")).Properties;
        await Assert.That(ownerReferenceWarning["ExceptionType"]).IsEqualTo(typeof(HttpOperationException).FullName);
        await Assert.That(LoggedAt(LogLevel.Warning)).Contains("\n   at ");
    }

    private Task Deploy(WorkloadTypeDto workloadType = WorkloadTypeDto.Adapter) =>
        _reconciler.DeployAsync(new WorkloadDeployedDto
        {
            TenantId = TenantId,
            DeploymentSiteRtId = DeploymentSiteRtId,
            WorkloadRtId = WorkloadRtId,
            WorkloadName = WorkloadName,
            WorkloadType = workloadType,
            RepositoryUrl = "https://meshmakers.github.io/charts",
            ChartName = "octo-mesh-adapter",
            ChartVersion = "1.2.3",
            ValuesYaml = string.Empty,
            Values = [],
        }, CancellationToken.None);

    private void Render(bool ownName, Func<string, string> deploymentName, Func<string, string>? configMapName = null,
        string mcpServerAllowList = "", string typeRolesMode = "AuditOnly") =>
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var values = string.Join("\n", call.ArgAt<IReadOnlyList<string>>(4).Select(File.ReadAllText));
                _renderedName = ownName ? RandomName().Match(values).Value : OtherReleaseName;
                var configMap = configMapName is null
                    ? string.Empty
                    : $"---\napiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: {configMapName(_renderedName)}\n";
                return new HelmRenderedRelease("1.2.3",
                    $"apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: {deploymentName(_renderedName)}\n" +
                    "spec:\n  template:\n    spec:\n" +
                    "      containers:\n        - name: adapter\n          image: meshmakers/octo-mesh-adapter:1\n" +
                    "          env:\n" +
                    $"            - name: {WorkloadWriteModeBound.TypeRolesEnvironmentVariable}\n" +
                    $"              value: \"{typeRolesMode}\"\n" +
                    McpServerAllowListEnvironmentEntry(mcpServerAllowList) + configMap,
                    []);
            });

    private string LoggedAt(LogLevel level) =>
        string.Join("\n", _logger.TextsWithExceptions.Where(entry => entry.Level == level).Select(entry => entry.Text));

    private async Task AssertOnlyRedactedIn(string text)
    {
        await Assert.That(RandomPart().IsMatch(_renderedName)).IsTrue();
        await Assert.That(text).Contains(RedactedName);
        await Assert.That(RandomPart().IsMatch(text)).IsFalse();
    }

    [GeneratedRegex("[a-z0-9-]+-cs[0-9a-f]{32}-octo-secrets")]
    private static partial Regex RandomName();

    [GeneratedRegex("cs[0-9a-f]{8,}")]
    private static partial Regex RandomPart();
}
