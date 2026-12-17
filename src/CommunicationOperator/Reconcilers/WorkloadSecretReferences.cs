using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Every workload shares its namespace with the platform's Secrets (database, broker, identity signing key, the
///     operator's cluster secrets) and with the operator Secrets of the other releases, and their names are
///     predictable. A pod of a workload may therefore reference only the Secrets its release manifest renders and its
///     own operator Secret, under exactly the name of this deploy (a rendered one is a v1 Secret of the release namespace that is a document or an item of a List kind and
///     carries no items key),
///     through env, envFrom, a secret volume or a projected volume. Every mapping of the release
///     and its hooks that holds containers or volumes is judged as a pod spec, whatever object or list item carries
///     it, and a document that is no plain tree (merge keys, tags, a key text twice) is refused. Secrets a hook renders
///     do not count, and a hook may render a Secret only under exactly its release name: helm replaces an existing
///     object of a hook's name, and a longer name may be another release's (a tenant id may start with this release
///     name) or this release's operator Secret. A manifest Secret counts only as a v1 Secret of the release namespace, and neither the manifest nor a hook may render a Secret named like another release's operator Secret (<c>*-octo-secrets</c>), also when the release name itself was cut to such a name. Image pull secrets give the pod nothing to
///     read and are not judged. An object that carries a pod must be in the release namespace, because its names are
///     looked up there, and every list item names its own apiVersion and kind: Kubernetes takes a missing one from the list.
/// </summary>
public static class WorkloadSecretReferences
{
    private static readonly string[] YamlNullTexts = ["~", "null", "Null", "NULL"];
    private static readonly string[] ContainerListKeys = ["containers", "initContainers", "ephemeralContainers"];

    /// <summary>Each reference to a Secret outside the release, by Secret name; empty when none.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string releaseName,
        string ownOperatorSecretName, string releaseNamespace)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            violations.Add("no rendered release to check the Secret references of");
            return violations;
        }

        var manifestRoots = Documents(rendered.Manifest, "the rendered manifest", violations);
        var hookRoots = HookDocuments(rendered, violations);

        var allowedSecretNames = new HashSet<string>(StringComparer.Ordinal) { ownOperatorSecretName };
        foreach (var manifestRoot in manifestRoots)
        {
            allowedSecretNames.UnionWith(CreatedObjectNames(manifestRoot, "Secret", releaseNamespace));
        }

        var operatorSecretSuffix = WorkloadReconciler.SecretName(string.Empty);
        foreach (var foreignOperatorSecretName in manifestRoots.SelectMany(RenderedSecretNames)
                     .Where(name => name.EndsWith(operatorSecretSuffix, StringComparison.Ordinal))
                     .Where(name => name != ownOperatorSecretName)
                     .Distinct(StringComparer.Ordinal))
        {
            violations.Add($"the release renders Secret '{foreignOperatorSecretName}', named like another release's operator Secret");
        }

        foreach (var hookRoot in hookRoots)
        {
            foreach (var hookSecretName in RenderedSecretNames(hookRoot))
            {
                var isNamedLikeForeignOperatorSecret =
                    hookSecretName.EndsWith(operatorSecretSuffix, StringComparison.Ordinal) &&
                    hookSecretName != ownOperatorSecretName;
                if (isNamedLikeForeignOperatorSecret)
                {
                    violations.Add($"a hook renders Secret '{hookSecretName}', named like another release's operator Secret");
                }
                else if (hookSecretName != releaseName)
                {
                    violations.Add($"a hook renders Secret '{hookSecretName}', whose name is not its release's own");
                }
            }
        }

        foreach (var root in manifestRoots.Concat(hookRoots))
        {
            if (Mappings(root).Any(mapping => IsPodCarrierOutside(mapping, releaseNamespace)))
            {
                violations.Add("an object that carries a pod is outside the release namespace");
            }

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

    internal static List<YamlNode> HookDocuments(HelmRenderedRelease rendered, List<string> violations) =>
        rendered.Hooks.Where(hook => !hook.IsTestOnly)
            .SelectMany(hook => Documents(hook.Manifest, $"hook {hook.Path}", violations))
            .ToList();

    internal static List<YamlNode> Documents(string manifest, string label, List<string> violations)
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
            if (!WorkloadAllowList.IsPlainTree(document.RootNode))
            {
                violations.Add($"{label} holds a document that is no plain tree (merge key, tag, repeated key or too large)");
                continue;
            }

            if (HasUntypedListItem(document.RootNode))
            {
                violations.Add($"{label} holds a list item without its own apiVersion and kind");
                continue;
            }

            roots.Add(document.RootNode);
        }

        return roots;
    }

    private static bool HasUntypedListItem(YamlNode node)
    {
        if (node is not YamlMappingNode objectMapping || Child(objectMapping, "items") is not YamlSequenceNode items)
        {
            return false;
        }

        return items.Children.Any(item => !IsTyped(item) || HasUntypedListItem(item));
    }

    internal static bool IsTyped(YamlNode node) =>
        node is YamlMappingNode mapping && HasText(mapping, "apiVersion") && HasText(mapping, "kind");

    private static bool HasText(YamlMappingNode mapping, string key) =>
        Scalar(mapping, key) is { } text && !string.IsNullOrWhiteSpace(text) && !YamlNullTexts.Contains(text);

    private static bool IsPodCarrierOutside(YamlMappingNode mapping, string releaseNamespace)
    {
        if (Child(mapping, "metadata") is not YamlMappingNode metadata || Child(metadata, "namespace") is not { } namespaceNode)
        {
            return false;
        }

        var namespaceText = (namespaceNode as YamlScalarNode)?.Value;
        return namespaceText != string.Empty && namespaceText != releaseNamespace && PodSpecs(mapping).Any();
    }

    /// <summary>Names of the v1 objects of a kind this document really creates in the release namespace.</summary>
    internal static IEnumerable<string> CreatedObjectNames(YamlNode node, string kind, string releaseNamespace)
    {
        foreach (var mapping in KubernetesObjects(node).Where(mapping => IsNamed(mapping, kind)).Where(HasNoItemsKey))
        {
            var metadata = (YamlMappingNode)Child(mapping, "metadata")!;
            if (Scalar(mapping, "apiVersion") == "v1" && IsInNamespace(metadata, releaseNamespace))
            {
                yield return Scalar(metadata, "name")!;
            }
        }
    }

    internal static bool IsInNamespace(YamlMappingNode metadata, string releaseNamespace)
    {
        var namespaceNode = Child(metadata, "namespace");
        var namespaceText = (namespaceNode as YamlScalarNode)?.Value;
        return namespaceNode is null || namespaceText == string.Empty || namespaceText == releaseNamespace;
    }

    private static bool HasNoItemsKey(YamlMappingNode mapping) => Child(mapping, "items") is null;

    private static IEnumerable<string> RenderedSecretNames(YamlNode node) =>
        SecretObjects(node).Select(mapping => Scalar((YamlMappingNode)Child(mapping, "metadata")!, "name")!);

    private static IEnumerable<YamlMappingNode> SecretObjects(YamlNode node) =>
        Mappings(node).Where(mapping => IsNamed(mapping, "Secret"));

    private static bool IsNamed(YamlMappingNode mapping, string kind) =>
        Scalar(mapping, "kind") == kind &&
        Child(mapping, "metadata") is YamlMappingNode metadata &&
        Scalar(metadata, "name") is { Length: > 0 };

    internal static IEnumerable<YamlMappingNode> KubernetesObjects(YamlNode documentRoot)
    {
        if (documentRoot is not YamlMappingNode objectMapping)
        {
            yield break;
        }

        yield return objectMapping;
        var isListKind = Scalar(objectMapping, "kind")?.EndsWith("List", StringComparison.Ordinal) == true;
        if (!isListKind)
        {
            yield break;
        }

        foreach (var listItem in MappingItems(objectMapping, "items"))
        {
            yield return listItem;
        }
    }

    internal static IEnumerable<YamlMappingNode> PodSpecs(YamlNode root) =>
        Mappings(root).Where(IsPodSpec);

    internal static bool IsPodSpec(YamlMappingNode mapping) =>
        ContainerListKeys.Any(key => Child(mapping, key) != null) || Child(mapping, "volumes") != null;

    internal static IEnumerable<YamlMappingNode> Mappings(YamlNode node)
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

    internal static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(entry => entry.Key is YamlScalarNode { Value: var keyText } && keyText == key)
            .Value;

    internal static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}

/// <summary>A pod of the workload references a Secret its release does not render.</summary>
public sealed class WorkloadSecretReferenceException(string message) : Exception(message);
