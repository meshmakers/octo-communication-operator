using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     AB#11233 (test-2 inventory, lkv DILOS adapter): a judged workload may set <c>ignoreCertificateValidation</c> only
///     in its ValuesYaml and only as the plain YAML boolean <c>false</c>, which can only keep the certificate validation
///     on. Every other form is refused before any Secret or install, in both allow-list modes, with and without
///     <c>ReceivesClusterSecrets</c>; a ValueOverride is refused because it is written as a quoted string, which the
///     chart's <c>if</c> reads as true.
/// </summary>
internal class IgnoreCertificateValidationValueKeyTests : WorkloadReconcilerTestsBase
{
    public static IEnumerable<Func<(WorkloadAllowListMode, bool)>> ModesAndFlags() =>
        from mode in new[] { WorkloadAllowListMode.Audit, WorkloadAllowListMode.Enforce }
        from receivesClusterSecrets in new[] { true, false }
        select (Func<(WorkloadAllowListMode, bool)>)(() => (mode, receivesClusterSecrets));

    public static IEnumerable<Func<(WorkloadAllowListMode, bool, string)>> RefusedValuesYaml() =>
        from modeAndFlag in ModesAndFlags()
        from valuesYaml in new[]
        {
            "ignoreCertificateValidation: true\n",
            "ignoreCertificateValidation: \"false\"\n",
            "ignoreCertificateValidation: 'false'\n",
            "ignoreCertificateValidation: !!str false\n",
            "ignoreCertificateValidation: False\n",
            "ignoreCertificateValidation: no\n",
            "ignoreCertificateValidation: off\n",
            "ignoreCertificateValidation: 0\n",
            "ignoreCertificateValidation: \"\"\n",
            "ignoreCertificateValidation: [false]\n",
            "ignoreCertificateValidation:\n  value: false\n",
        }
        select (Func<(WorkloadAllowListMode, bool, string)>)(() =>
            (modeAndFlag().Item1, modeAndFlag().Item2, valuesYaml));

    [Test]
    [MethodDataSource(nameof(ModesAndFlags))]
    public async Task PlainFalseInValuesYaml_Deploys(WorkloadAllowListMode mode, bool receivesClusterSecrets)
    {
        await Deploy(mode, receivesClusterSecrets, "ignoreCertificateValidation: false\nreplicaCount: 1\n", []);

        await Helm.ReceivedWithAnyArgs(1).UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }

    [Test]
    [MethodDataSource(nameof(RefusedValuesYaml))]
    public async Task AnyOtherValueInValuesYaml_IsRefused(WorkloadAllowListMode mode, bool receivesClusterSecrets,
        string valuesYaml)
    {
        var refusal = await Assert.That(async () => await Deploy(mode, receivesClusterSecrets, valuesYaml, []))
            .Throws<WorkloadValuesRefusedException>();

        await Assert.That(refusal!.Message).Contains("ignoreCertificateValidation");
        await NothingWasWritten();
    }

    [Test]
    [MethodDataSource(nameof(ModesAndFlags))]
    public async Task AValueOverride_IsRefusedWhateverItsValue(WorkloadAllowListMode mode, bool receivesClusterSecrets)
    {
        foreach (var value in new[] { "false", "true" })
        {
            var refusal = await Assert.That(async () => await Deploy(mode, receivesClusterSecrets, string.Empty,
                    [new ValueOverrideDto { Path = "ignoreCertificateValidation", Value = value }]))
                .Throws<WorkloadValuesRefusedException>();

            await Assert.That(refusal!.Message).Contains("ValueOverride key 'ignoreCertificateValidation'");
        }

        await NothingWasWritten();
    }

    private Task Deploy(WorkloadAllowListMode mode, bool receivesClusterSecrets, string valuesYaml,
        IReadOnlyList<ValueOverrideDto> overrides)
    {
        Options.BrokerPassword = "rabbit-pwd";
        AllowList.Mode = mode;
        AllowList.HelmRepositories = ["https://meshmakers.github.io/charts"];
        AllowList.ImageRegistries = ["docker.io/meshmakers"];
        Gateway.IsNamespacedKindAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(true);
        Helm.UpgradeInstallDryRunAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<string>>(), Arg.Any<IReadOnlyDictionary<string, string>>(),
                Arg.Any<CancellationToken>())
            .Returns(new HelmRenderedRelease("1.0.0",
                "apiVersion: apps/v1\nkind: Deployment\nmetadata:\n  name: adapter\nspec:\n  template:\n    spec:\n" +
                "      containers:\n        - name: adapter\n          image: docker.io/meshmakers/octo-dilos-adapter:1\n" +
                "          env:\n" +
                $"            - name: {WorkloadWriteModeBound.EnvironmentVariable}\n              value: \"AuditOnly\"\n" +
                McpServerAllowListEnvironmentEntry(),
                []));
        return Reconciler.DeployAsync(new WorkloadDeployedDto
        {
            TenantId = TenantId,
            DeploymentSiteRtId = DeploymentSiteRtId,
            WorkloadRtId = WorkloadRtId,
            WorkloadName = WorkloadName,
            WorkloadType = WorkloadTypeDto.Adapter,
            RepositoryUrl = "https://meshmakers.github.io/charts",
            ChartName = "octo-dilos-adapter",
            ChartVersion = "1.0.0",
            ReceivesClusterSecrets = receivesClusterSecrets,
            ValuesYaml = valuesYaml,
            Values = overrides,
        }, CancellationToken.None);
    }

    private async Task NothingWasWritten()
    {
        await Gateway.DidNotReceiveWithAnyArgs().CreateSecretAsync(default!, default!, default);
        await Helm.DidNotReceiveWithAnyArgs().UpgradeInstallAsync(default!, default!, default!, default!, default!,
            default!, default, default, default);
    }
}
