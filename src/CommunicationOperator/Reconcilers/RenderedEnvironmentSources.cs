using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The ConfigMaps and Secrets a release renders, as the source of a container's <c>envFrom</c>. A source outside the
///     release is unknown here and is not reported.
/// </summary>
internal static class RenderedEnvironmentSources
{
    /// <summary>The <c>envFrom</c> sources of the container with a key that becomes a variable <paramref name="binds" /> accepts.</summary>
    public static IEnumerable<string> Carrying(YamlMappingNode container, IReadOnlySet<string> sourceKeys,
        Func<string, bool> binds)
    {
        if (Child(container, "envFrom") is not YamlSequenceNode environmentSources)
        {
            yield break;
        }

        foreach (var source in environmentSources.Children.OfType<YamlMappingNode>())
        {
            var sourceReference = SourceReference(source);
            if (sourceReference == null)
            {
                continue;
            }

            var prefix = Scalar(source, "prefix") ?? string.Empty;
            var keyPrefix = sourceReference + "/";
            var carriesTheSetting = sourceKeys.Any(sourceKey =>
                sourceKey.StartsWith(keyPrefix, StringComparison.Ordinal) &&
                binds(prefix + sourceKey[keyPrefix.Length..]));
            if (carriesTheSetting)
            {
                yield return sourceReference;
            }
        }
    }

    /// <summary>Every key of the rendered sources, as <see cref="Carrying" /> looks them up.</summary>
    public static HashSet<string> Keys(HelmRenderedRelease rendered)
    {
        var sourceKeys = new HashSet<string>(StringComparer.Ordinal);
        var createdObjects = rendered.DeployedHooks.Select(hook => hook.Manifest).Prepend(rendered.Manifest)
            .SelectMany(manifest => RenderedManifestDocuments.Read(manifest).Roots)
            .Where(WorkloadAllowList.IsPlainTree)
            .SelectMany(RenderedManifestDocuments.CreatedObjects);
        foreach (var root in createdObjects)
        {
            var kind = Scalar(root, "kind");
            if (kind is not ("ConfigMap" or "Secret"))
            {
                continue;
            }

            var sourceName = Child(root, "metadata") is YamlMappingNode metadata
                ? Scalar(metadata, "name")
                : null;
            foreach (var section in new[] { "data", "stringData" })
            {
                if (Child(root, section) is not YamlMappingNode entries)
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

    private static string? SourceReference(YamlMappingNode source)
    {
        foreach (var (referenceKey, kind) in new[] { ("configMapRef", "ConfigMap"), ("secretRef", "Secret") })
        {
            if (Child(source, referenceKey) is YamlMappingNode reference)
            {
                return $"{kind} '{Scalar(reference, "name")}'";
            }
        }

        return null;
    }
}
