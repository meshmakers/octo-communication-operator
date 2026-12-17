using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Proves on the rendered release of every workload that no container runs an MCP server allow-list other than the
///     cluster's <c>operator.mcpServerAllowList</c>. Every env entry whose name .NET configuration binds to the same key
///     (any case, <c>__</c> or <c>:</c>) must carry exactly the cluster value as a literal. A mesh adapter must render
///     <see cref="EnvironmentVariable" /> in every container, because a chart version that does not render it drops the
///     operator's <c>--set</c> without an error. Charts that host the MCP nodes may not read <c>envFrom</c>; any other
///     chart may, unless a ConfigMap or Secret of the same release carries the key. Containers of hooks are judged the
///     same way, but prove nothing for a manifest without containers. Init containers are not judged. A refused release is
///     never installed.
/// </summary>
public static class WorkloadMcpServerAllowListProof
{
    /// <summary>The variable the mesh adapter reads its MCP server allow-list from, and from nothing else.</summary>
    public const string EnvironmentVariable = "OCTO_ADAPTER__MCPSERVERALLOWLIST";

    private const string ConfigurationKey = "OCTO_ADAPTER:MCPSERVERALLOWLIST";
    private const string ClusterValuePath = "operator.mcpServerAllowList";

    /// <summary>What a chart must render for the proof.</summary>
    public enum ChartRule
    {
        /// <summary>Every container renders the variable with the cluster value and reads no <c>envFrom</c>.</summary>
        MustRender,

        /// <summary>A container may leave the variable out but reads no <c>envFrom</c> (a chart hosting the nodes).</summary>
        MayRenderWithoutEnvFrom,

        /// <summary>A container may leave the variable out; <c>envFrom</c> is judged by the sources of the release.</summary>
        MayRender
    }

    /// <summary>The reasons the rendered release may run another list than <paramref name="clusterValue" />.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string clusterValue,
        ChartRule rule = ChartRule.MustRender)
    {
        var violations = new List<string>();
        if (rendered == null)
        {
            violations.Add($"helm returned no rendered release, so {EnvironmentVariable} cannot be proven to be the " +
                           $"cluster's {ClusterValuePath}");
            return violations;
        }

        var renderedSourceKeys = rule == ChartRule.MayRender
            ? RenderedSourceKeys(rendered)
            : new HashSet<string>();
        var manifestContainerCount = 0;
        foreach (var (kind, name, podSpec, isHook) in WorkloadWriteModeBound.PodSpecs(rendered, violations))
        {
            if (WorkloadWriteModeBound.Child(podSpec, "containers") is not YamlSequenceNode containers)
            {
                continue;
            }

            foreach (var container in containers.Children.OfType<YamlMappingNode>())
            {
                manifestContainerCount += isHook ? 0 : 1;
                var containerName = WorkloadWriteModeBound.Scalar(container, "name") ?? "?";
                foreach (var verdict in Judge(container, clusterValue, rule, renderedSourceKeys))
                {
                    violations.Add($"{kind} '{name}', container '{containerName}' {verdict}; it must be the " +
                                   $"cluster's {ClusterValuePath} (a chart version that does not render it, or a " +
                                   "value the workload set)");
                }
            }
        }

        if (manifestContainerCount == 0 && rule == ChartRule.MustRender)
        {
            violations.Add($"the release renders no container that carries {EnvironmentVariable}, so the cluster's " +
                           $"{ClusterValuePath} cannot be proven");
        }

        return violations;
    }

    /// <summary>True when .NET configuration binds <paramref name="variableName" /> to the allow-list key.</summary>
    public static bool BindsToTheAllowList(string? variableName) =>
        variableName != null &&
        string.Equals(variableName.Replace("__", ":", StringComparison.Ordinal), ConfigurationKey,
            StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<string> Judge(YamlMappingNode container, string clusterValue, ChartRule rule,
        IReadOnlySet<string> renderedSourceKeys)
    {
        var entries = WorkloadWriteModeBound.Child(container, "env") is YamlSequenceNode environment
            ? environment.Children.OfType<YamlMappingNode>().ToList()
            : [];
        var hasExactEntry = false;
        foreach (var entry in entries)
        {
            var variableName = WorkloadWriteModeBound.Scalar(entry, "name");
            if (!BindsToTheAllowList(variableName))
            {
                continue;
            }

            hasExactEntry |= variableName == EnvironmentVariable;
            if (WorkloadWriteModeBound.Child(entry, "valueFrom") != null)
            {
                yield return $"takes {variableName} from valueFrom, which the operator cannot read";
            }
            else if (!string.Equals(WorkloadWriteModeBound.Scalar(entry, "value") ?? string.Empty, clusterValue,
                         StringComparison.Ordinal))
            {
                yield return $"runs {variableName} with a value other than the cluster's";
            }
        }

        if (rule == ChartRule.MustRender && !hasExactEntry)
        {
            yield return $"has no {EnvironmentVariable}";
        }

        if (WorkloadWriteModeBound.Child(container, "envFrom") is not YamlSequenceNode environmentSources)
        {
            yield break;
        }

        if (rule != ChartRule.MayRender)
        {
            yield return "reads envFrom, which could carry the list on a chart that hosts the MCP nodes";
            yield break;
        }

        foreach (var source in environmentSources.Children.OfType<YamlMappingNode>())
        {
            var prefix = WorkloadWriteModeBound.Scalar(source, "prefix") ?? string.Empty;
            var sourceReference = SourceReference(source);
            if (sourceReference == null)
            {
                continue;
            }

            var keyPrefix = sourceReference + "/";
            var carriesTheList = renderedSourceKeys.Any(sourceKey =>
                sourceKey.StartsWith(keyPrefix, StringComparison.Ordinal) &&
                BindsToTheAllowList(prefix + sourceKey[keyPrefix.Length..]));
            if (carriesTheList)
            {
                yield return $"reads envFrom {sourceReference}, which carries the list";
            }
        }
    }

    private static string? SourceReference(YamlMappingNode source)
    {
        foreach (var (referenceKey, kind) in new[] { ("configMapRef", "ConfigMap"), ("secretRef", "Secret") })
        {
            if (WorkloadWriteModeBound.Child(source, referenceKey) is YamlMappingNode reference)
            {
                return $"{kind} '{WorkloadWriteModeBound.Scalar(reference, "name")}'";
            }
        }

        return null;
    }

    private static HashSet<string> RenderedSourceKeys(HelmRenderedRelease rendered)
    {
        var sourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var createdObjects = rendered.DeployedHooks.Select(hook => hook.Manifest).Prepend(rendered.Manifest)
            .SelectMany(manifest => RenderedManifestDocuments.Read(manifest).Roots)
            .Where(WorkloadAllowList.IsPlainTree)
            .SelectMany(RenderedManifestDocuments.CreatedObjects);
        foreach (var root in createdObjects)
        {
            var kind = WorkloadWriteModeBound.Scalar(root, "kind");
            if (kind is not ("ConfigMap" or "Secret"))
            {
                continue;
            }

            var sourceName = WorkloadWriteModeBound.Child(root, "metadata") is YamlMappingNode metadata
                ? WorkloadWriteModeBound.Scalar(metadata, "name")
                : null;
            foreach (var section in new[] { "data", "stringData" })
            {
                if (WorkloadWriteModeBound.Child(root, section) is not YamlMappingNode entries)
                {
                    continue;
                }

                foreach (var key in entries.Children.Keys.OfType<YamlScalarNode>())
                {
                    sourceKeys.Add($"{kind} '{sourceName}'/{key.Value}");
                }
            }
        }

        return sourceKeys;
    }
}
