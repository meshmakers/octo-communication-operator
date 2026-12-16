using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Every workload shares its namespace with the platform's Secrets (database, broker, identity signing key, the
///     operator's cluster secrets) and with the operator Secrets of the other releases, and their names are
///     predictable. A pod of a workload may therefore reference only the Secrets its release manifest renders and its
///     own operator Secret, through env, envFrom, a secret volume or a projected volume. Every mapping of the release
///     and its hooks that holds containers or volumes is judged as a pod spec, whatever object or list item carries
///     it, and a document that is no plain tree (merge keys, tags, a key text twice) is refused. Secrets a hook renders
///     do not count: helm replaces an existing object of a hook's name. Image pull secrets give the pod nothing to
///     read and are not judged.
/// </summary>
public static class WorkloadSecretReferences
{
    private static readonly string[] ContainerListKeys = ["containers", "initContainers", "ephemeralContainers"];

    /// <summary>Each reference to a Secret outside the release, by Secret name; empty when none.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string ownOperatorSecretName)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            violations.Add("no rendered release to check the Secret references of");
            return violations;
        }

        var manifestRoots = Documents(rendered.Manifest, "the rendered manifest", violations);
        var hookRoots = rendered.Hooks.Where(hook => !hook.IsTestOnly)
            .SelectMany(hook => Documents(hook.Manifest, $"hook {hook.Path}", violations))
            .ToList();

        var allowedSecretNames = new HashSet<string>(StringComparer.Ordinal) { ownOperatorSecretName };
        foreach (var manifestRoot in manifestRoots)
        {
            CollectRenderedSecretNames(manifestRoot, allowedSecretNames);
        }

        foreach (var root in manifestRoots.Concat(hookRoots))
        {
            foreach (var podSpec in PodSpecs(root))
            {
                foreach (var secretName in ReferencedSecretNames(podSpec).Where(name => !allowedSecretNames.Contains(name)))
                {
                    violations.Add($"a pod references Secret '{secretName}', which its release manifest does not render");
                }
            }
        }

        return violations;
    }

    private static List<YamlNode> Documents(string manifest, string label, List<string> violations)
    {
        var roots = new List<YamlNode>();
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return roots;
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(manifest));
        }
        catch (Exception)
        {
            violations.Add($"{label} cannot be read as YAML");
            return roots;
        }

        foreach (var document in stream.Documents)
        {
            if (!WorkloadAllowList.IsPlainDocument(document.RootNode))
            {
                violations.Add($"{label} holds a document that is no plain tree (merge key, tag, repeated key or too large)");
                continue;
            }

            roots.Add(document.RootNode);
        }

        return roots;
    }

    private static void CollectRenderedSecretNames(YamlNode node, HashSet<string> secretNames)
    {
        foreach (var mapping in Mappings(node))
        {
            if (Scalar(mapping, "kind") == "Secret" &&
                Child(mapping, "metadata") is YamlMappingNode metadata &&
                Scalar(metadata, "name") is { Length: > 0 } secretName)
            {
                secretNames.Add(secretName);
            }
        }
    }

    private static IEnumerable<YamlMappingNode> PodSpecs(YamlNode root) =>
        Mappings(root).Where(mapping =>
            ContainerListKeys.Any(key => Child(mapping, key) != null) || Child(mapping, "volumes") != null);

    private static IEnumerable<YamlMappingNode> Mappings(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                yield return mapping;
                foreach (var (_, value) in mapping.Children)
                {
                    foreach (var child in Mappings(value))
                    {
                        yield return child;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var item in sequence.Children)
                {
                    foreach (var child in Mappings(item))
                    {
                        yield return child;
                    }
                }

                break;
        }
    }

    private static IEnumerable<string> ReferencedSecretNames(YamlMappingNode podSpec)
    {
        foreach (var containerListKey in ContainerListKeys)
        {
            foreach (var container in MappingItems(podSpec, containerListKey))
            {
                foreach (var environmentEntry in MappingItems(container, "env"))
                {
                    if (Child(environmentEntry, "valueFrom") is YamlMappingNode valueFrom &&
                        Child(valueFrom, "secretKeyRef") is YamlMappingNode secretKeyRef)
                    {
                        yield return Scalar(secretKeyRef, "name") ?? string.Empty;
                    }
                }

                foreach (var environmentSource in MappingItems(container, "envFrom"))
                {
                    if (Child(environmentSource, "secretRef") is YamlMappingNode secretRef)
                    {
                        yield return Scalar(secretRef, "name") ?? string.Empty;
                    }
                }
            }
        }

        foreach (var volume in MappingItems(podSpec, "volumes"))
        {
            if (Child(volume, "secret") is YamlMappingNode secretVolume)
            {
                yield return Scalar(secretVolume, "secretName") ?? string.Empty;
            }

            if (Child(volume, "projected") is YamlMappingNode projected)
            {
                foreach (var source in MappingItems(projected, "sources"))
                {
                    if (Child(source, "secret") is YamlMappingNode projectedSecret)
                    {
                        yield return Scalar(projectedSecret, "name") ?? string.Empty;
                    }
                }
            }
        }
    }

    private static IEnumerable<YamlMappingNode> MappingItems(YamlMappingNode parent, string key) =>
        Child(parent, key) is YamlSequenceNode sequence ? sequence.Children.OfType<YamlMappingNode>() : [];

    private static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(entry => entry.Key is YamlScalarNode { Value: var keyText } && keyText == key)
            .Value;

    private static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}

/// <summary>A pod of the workload references a Secret its release does not render.</summary>
public sealed class WorkloadSecretReferenceException(string message) : Exception(message);
