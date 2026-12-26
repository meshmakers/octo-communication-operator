using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>
///     Reproduction (AB#11745, Ariadne's analysis on AB#11750): the value set of the meshmakers-app Application
///     workloads on prod-1 that still carry <c>ReceivesClusterSecrets</c> true. The key shape is the one the
///     MeshmakersAccounting seed wrote before AB#5210 (meshmakers-app 97d71997^, <c>image.privateRegistry</c> and
///     <c>imagePullSecretName</c>) plus the ValueOverrides of the Host seed (meshmakers-app origin/main,
///     <c>src/blueprints/MeshmakersAccounting.Host/seed-data/entities.yaml</c>). The values are placeholders of the same
///     form; no tenant data. Pins today's behaviour: the operator refuses that deploy, and plan A (a listed repository
///     with a registry host) does not change it. Host 2.1.4 writes the flag false, and then nothing is judged.
/// </summary>
internal class MeshmakersAppValueSetTests
{
    private const string Acr = "salzburgdev.azurecr.io";

    /// <summary>The ValueOverride keys outside the allowed list, in the order Ariadne listed them.</summary>
    private static readonly string[] RefusedKeys =
    [
        "image.privateRegistry", "imagePullSecretName", "publicUri", "rootTenantId", "clientId", "authorityUrl",
        "apiUrl", "assetServicesUrl", "botServicesUrl", "communicationServicesUrl", "meshAdapterUrl",
        "finApiAdapterUrl"
    ];

    private static WorkloadDeployedDto MeshmakersAppDto(bool receivesClusterSecrets) => new()
    {
        TenantId = "meshmakers",
        DeploymentSiteRtId = "670000000000000000000001",
        WorkloadRtId = "aa0000000000000000000200",
        WorkloadName = "meshmakers-accounting",
        WorkloadType = WorkloadTypeDto.Application,
        RepositoryUrl = "https://meshmakers.github.io/charts",
        ChartName = "meshmakers-app",
        ChartVersion = "",
        ReceivesClusterSecrets = receivesClusterSecrets,
        ValuesYaml = "",
        Values =
        [
            Override("image.privateRegistry", Acr),
            Override("imagePullSecretName", "salzburgdev-pull"),
            Override("publicUri", "https://meshmakers-accounting.example.com"),
            Override("rootTenantId", "meshmakers"),
            Override("clientId", "meshmakers-app"),
            Override("authorityUrl", "https://connect.example.com/"),
            Override("apiUrl", "https://assets.example.com/"),
            Override("assetServicesUrl", "https://assets.example.com/"),
            Override("botServicesUrl", "https://bot.example.com/"),
            Override("communicationServicesUrl", "https://communication.example.com/"),
            Override("meshAdapterUrl", "https://adapter.example.com"),
            Override("finApiAdapterUrl", "https://adapter-finapi.example.com")
        ],
    };

    private static ValueOverrideDto Override(string path, string value) => new() { Path = path, Value = value };

    private static WorkloadAllowListOptions PlanAAllowList() => new()
    {
        ImageRegistries = [Acr],
        ClusterSecretTenantImages =
        [
            new WorkloadAllowListTenantImageOptions { TenantId = "meshmakers", Repository = Acr + "/meshmakers/meshmakers" }
        ],
    };

    [Test]
    public async Task ValueSetWithClusterSecrets_IsRefusedForEveryKeyOutsideTheList()
    {
        var violations = WorkloadTenantValueKeys.Violations(MeshmakersAppDto(true), new OperatorOptions());

        await Assert.That(violations).Count().IsEqualTo(RefusedKeys.Length);
        foreach (var key in RefusedKeys)
        {
            await Assert.That(violations).Contains($"ValueOverride key '{key}'");
        }
    }

    [Test]
    public async Task ValueSetWithClusterSecrets_StaysRefusedUnderPlanA()
    {
        var violations = WorkloadTenantValueKeys.Violations(MeshmakersAppDto(true), new OperatorOptions(),
            PlanAAllowList());

        await Assert.That(violations).Count().IsEqualTo(RefusedKeys.Length);
        await Assert.That(violations).Contains("ValueOverride key 'image.privateRegistry'");
        await Assert.That(violations).Contains("ValueOverride key 'apiUrl'");
    }

    [Test]
    public async Task ValueSetWithoutClusterSecrets_IsNotJudged() =>
        await Assert.That(WorkloadTenantValueKeys.Violations(MeshmakersAppDto(false), new OperatorOptions()))
            .IsEmpty();
}
