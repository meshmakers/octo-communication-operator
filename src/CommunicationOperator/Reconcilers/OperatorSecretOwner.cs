using k8s.Models;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The workload an operator Secret belongs to. The tenant counts too: two tenant ids can give one release name, and
///     a seeded workload has the same rtId in every tenant.
/// </summary>
internal sealed record OperatorSecretOwner(string TenantId, string WorkloadRtId)
{
    private const string TenantLabel = "octo-mesh.meshmakers.io/tenant";
    private const string WorkloadRtIdLabel = "octo-mesh.meshmakers.io/workload-rt-id";
    private const string ManagedByLabel = "octo-mesh.meshmakers.io/managed-by";
    private const string OperatorManagerName = "communication-operator";

    /// <summary>
    ///     Selects the candidates; <see cref="Owns" /> decides. The tenant is not in it, because a selector is
    ///     case-sensitive and the case of a tenant id can differ between two deploys.
    /// </summary>
    public string LabelSelector => $"{ManagedByLabel}={OperatorManagerName},{WorkloadRtIdLabel}={WorkloadRtId}";

    public IReadOnlyDictionary<string, string> Labels => new Dictionary<string, string>
    {
        [TenantLabel] = WorkloadReconciler.SanitizeLabelValue(TenantId),
        [WorkloadRtIdLabel] = WorkloadRtId,
        [ManagedByLabel] = OperatorManagerName,
    };

    public bool Owns(V1ObjectMeta? secretMetadata)
    {
        var secretLabels = secretMetadata?.Labels;
        return secretLabels is not null && Labels.All(expected =>
            secretLabels.TryGetValue(expected.Key, out var actualValue) &&
            string.Equals(actualValue, expected.Value,
                expected.Key == TenantLabel ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
    }
}
