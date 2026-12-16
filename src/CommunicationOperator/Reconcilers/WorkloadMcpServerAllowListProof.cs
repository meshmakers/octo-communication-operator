using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Proves on the rendered release of a mesh adapter that every container runs
///     <see cref="EnvironmentVariable" /> with exactly the cluster's <c>operator.mcpServerAllowList</c>. The operator passes
///     the list with <c>--set</c>, but a chart version that does not render the variable drops it without an error, and
///     an older image may then send its tokens to any MCP server. A container without the variable, with a different
///     value or with a <c>valueFrom</c> the operator cannot read is refused; init containers are not judged. A refused
///     release is never installed.
/// </summary>
public static class WorkloadMcpServerAllowListProof
{
    /// <summary>The variable the mesh adapter reads its MCP server allow-list from, and from nothing else.</summary>
    public const string EnvironmentVariable = "OCTO_ADAPTER__MCPSERVERALLOWLIST";

    private const string ClusterValuePath = "operator.mcpServerAllowList";

    /// <summary>The reasons the rendered release does not run exactly <paramref name="clusterValue" />; empty when it does.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string clusterValue)
    {
        var violations = new List<string>();
        if (rendered == null)
        {
            violations.Add($"helm returned no rendered release, so {EnvironmentVariable} cannot be proven to be the " +
                           $"cluster's {ClusterValuePath}");
            return violations;
        }

        var judgedContainers = 0;
        foreach (var (kind, name, podSpec) in WorkloadWriteModeBound.PodSpecs(rendered.Manifest, violations))
        {
            if (WorkloadWriteModeBound.Child(podSpec, "containers") is not YamlSequenceNode containers)
            {
                continue;
            }

            foreach (var container in containers.Children.OfType<YamlMappingNode>())
            {
                judgedContainers++;
                var containerName = WorkloadWriteModeBound.Scalar(container, "name") ?? "?";
                var verdict = Judge(container, clusterValue);
                if (verdict != null)
                {
                    violations.Add($"{kind} '{name}', container '{containerName}' {verdict}; it must be the " +
                                   $"cluster's {ClusterValuePath} (a chart version that does not render it, or a " +
                                   "value the workload set)");
                }
            }
        }

        if (judgedContainers == 0)
        {
            violations.Add($"the release renders no container that carries {EnvironmentVariable}, so the cluster's " +
                           $"{ClusterValuePath} cannot be proven");
        }

        return violations;
    }

    private static string? Judge(YamlMappingNode container, string clusterValue)
    {
        YamlMappingNode? lastEntry = null;
        if (WorkloadWriteModeBound.Child(container, "env") is YamlSequenceNode environment)
        {
            lastEntry = environment.Children.OfType<YamlMappingNode>()
                .LastOrDefault(entry => WorkloadWriteModeBound.Scalar(entry, "name") == EnvironmentVariable);
        }

        if (lastEntry == null)
        {
            return $"has no {EnvironmentVariable}";
        }

        if (WorkloadWriteModeBound.Child(lastEntry, "valueFrom") != null)
        {
            return $"takes {EnvironmentVariable} from valueFrom, which the operator cannot read";
        }

        var renderedValue = WorkloadWriteModeBound.Scalar(lastEntry, "value") ?? string.Empty;
        return string.Equals(renderedValue, clusterValue, StringComparison.Ordinal)
            ? null
            : $"runs {EnvironmentVariable} with a value other than the cluster's";
    }
}
