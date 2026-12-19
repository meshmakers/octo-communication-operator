using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.WorkloadSecretReferences;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The API server copies <c>serviceAccountName</c> into the deprecated <c>serviceAccount</c>. Helm does not own the
///     copy, so a live pod template keeps its account when a new release only leaves the name out. Such a template must
///     name its account.
/// </summary>
public static class WorkloadLiveServiceAccounts
{
    private static readonly string[] JudgedKinds = ["Deployment", "StatefulSet", "ReplicaSet"];

    /// <summary>Each live account outside the release that the rendered template would keep; empty when none.</summary>
    /// <param name="rendered">The rendered release.</param>
    /// <param name="releaseNamespace">The namespace of the release.</param>
    /// <param name="readLiveAccountAsync">Reads the account of a live pod template by namespace, kind and name.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task<IReadOnlyList<string>> ViolationsAsync(HelmRenderedRelease? rendered,
        string releaseNamespace, Func<string, string, string, CancellationToken, Task<string?>> readLiveAccountAsync,
        CancellationToken cancellationToken)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            return violations;
        }

        var manifestRoots = Documents(rendered.Manifest, "the rendered manifest", violations);
        var renderedAccounts = WorkloadServiceAccounts.RenderedAccounts(manifestRoots, releaseNamespace);
        // An object outside the release namespace is refused by WorkloadServiceAccounts; its live copy is not read
        // here, because the read looks in the release namespace only.
        foreach (var (kind, name) in manifestRoots.SelectMany(RenderedManifestDocuments.CreatedObjects)
                     .Where(workload => WorkloadServiceAccounts.IsOwnedInNamespace(workload, releaseNamespace))
                     .Where(NamesNoAccount)
                     .Select(KindAndName).Where(workload => workload.Name.Length > 0))
        {
            var liveAccount = await readLiveAccountAsync(releaseNamespace, kind, name, cancellationToken);
            if (!WorkloadServiceAccounts.IsAllowedAccountName(liveAccount, renderedAccounts))
            {
                violations.Add($"the live {kind}/{name} runs under a ServiceAccount outside the release, which " +
                               "its pod template does not replace; render an explicit " +
                               "serviceAccountName: default or an account of the release");
            }
        }

        return violations;
    }

    private static bool NamesNoAccount(YamlMappingNode workload)
    {
        if (!JudgedKinds.Contains(Scalar(workload, "kind")))
        {
            return false;
        }

        var podSpec = MappingAt(MappingAt(MappingAt(workload, "spec"), "template"), "spec");
        var accountName = podSpec is null ? null : Child(podSpec, "serviceAccountName") as YamlScalarNode;
        return accountName is null || string.IsNullOrEmpty(accountName.Value) ||
               WorkloadAllowList.IsNullScalar(accountName);
    }

    private static (string Kind, string Name) KindAndName(YamlMappingNode workload)
    {
        var metadata = MappingAt(workload, "metadata");
        return (Scalar(workload, "kind")!, metadata is null ? string.Empty : Scalar(metadata, "name") ?? string.Empty);
    }

    private static YamlMappingNode? MappingAt(YamlMappingNode? parent, string key) =>
        parent is null ? null : Child(parent, key) as YamlMappingNode;
}
