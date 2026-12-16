using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The value keys a workload that receives cluster secrets may set itself, through its <c>ValuesYaml</c> or a
///     ValueOverride. Such a pod holds installation-wide credentials, so its own values may only size and place it and
///     raise its modes, plus the pipeline service account the controller appends; image, probes, volumes, annotations,
///     other secrets, cluster dependencies and service URIs come from the chart and the operator's cluster context alone. A key outside the list refuses the deploy before any secret,
///     repository or helm run - it is never dropped silently. Workloads without cluster secrets are not judged.
/// </summary>
public static class WorkloadTenantValueKeys
{
    /// <summary>Keys a workload may set, each with everything below it.</summary>
    public static readonly IReadOnlyList<string> AllowedKeys =
    [
        "replicaCount",
        "terminationGracePeriodSeconds",
        "logLevel",
        "logLevelRoot",
        "resources",
        "autoscaling",
        "nodeSelector",
        "tolerations",
        "affinity",
        "runtimeReadGuard.mode",
        "dataPermissions.defaultWriteMode",
        "dataPermissions.typeRolesMode"
    ];

    /// <summary>
    ///     Keys allowed as exactly this path and nothing below it: the pipeline service account the controller appends
    ///     to an adapter's overrides, which the adapter entity may also pin.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedExactKeys =
    [
        "serviceAccountClientId",
        "secrets.serviceAccountClientSecret"
    ];

    /// <summary>The keys of <paramref name="workload" /> outside <see cref="AllowedKeys" />; empty when none.</summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload)
    {
        if (!workload.ReceivesClusterSecrets)
        {
            return [];
        }

        var violations = new List<string>();
        foreach (var keyPath in ValuesYamlKeyPaths(workload.ValuesYaml, violations))
        {
            AddIfDenied(violations, keyPath, "ValuesYaml");
        }

        foreach (var valueOverride in workload.Values ?? [])
        {
            if (!string.IsNullOrWhiteSpace(valueOverride.Path))
            {
                AddIfDenied(violations, valueOverride.Path.Trim(), "ValueOverride");
            }
        }

        return violations;
    }

    /// <summary>True when <paramref name="keyPath" /> is an allowed key or lies below one.</summary>
    public static bool IsAllowed(string keyPath) =>
        AllowedExactKeys.Contains(keyPath, StringComparer.Ordinal) ||
        AllowedKeys.Any(allowedKey => keyPath == allowedKey ||
                                      keyPath.StartsWith(allowedKey + ".", StringComparison.Ordinal) ||
                                      keyPath.StartsWith(allowedKey + "[", StringComparison.Ordinal));

    private static void AddIfDenied(List<string> violations, string keyPath, string source)
    {
        if (!IsAllowed(keyPath))
        {
            violations.Add($"{source} key '{keyPath}'");
        }
    }

    private static IEnumerable<string> ValuesYamlKeyPaths(string? valuesYaml, List<string> violations)
    {
        if (string.IsNullOrWhiteSpace(valuesYaml))
        {
            return [];
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(valuesYaml));
        }
        catch (YamlException)
        {
            violations.Add("ValuesYaml cannot be read as YAML");
            return [];
        }

        var keyPaths = new List<string>();
        foreach (var document in stream.Documents)
        {
            switch (document.RootNode)
            {
                case YamlMappingNode rootMapping:
                    CollectKeyPaths(rootMapping, string.Empty, keyPaths);
                    break;
                case YamlScalarNode { Value: null or "" or "~" or "null" }:
                    break;
                default:
                    violations.Add("ValuesYaml is not a mapping of keys");
                    break;
            }
        }

        return keyPaths;
    }

    private static void CollectKeyPaths(YamlMappingNode mapping, string parentPath, List<string> keyPaths)
    {
        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            var key = keyNode is YamlScalarNode scalarKey ? scalarKey.Value ?? string.Empty : keyNode.ToString();
            var keyPath = parentPath.Length == 0 ? key : $"{parentPath}.{key}";
            if (valueNode is YamlMappingNode childMapping && childMapping.Children.Count > 0)
            {
                CollectKeyPaths(childMapping, keyPath, keyPaths);
            }
            else
            {
                keyPaths.Add(keyPath);
            }
        }
    }
}

/// <summary>A workload that receives cluster secrets sets a value key outside <see cref="WorkloadTenantValueKeys" />.</summary>
public sealed class WorkloadValuesRefusedException(string message) : Exception(message);
