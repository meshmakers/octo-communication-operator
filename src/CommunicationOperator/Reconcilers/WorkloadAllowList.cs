using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>One rule a workload deploy breaks: the rule's name and what broke it.</summary>
public sealed record WorkloadAllowListViolation(string Rule, string Detail)
{
    /// <inheritdoc />
    public override string ToString() => $"{Rule}: {Detail}";
}

/// <summary>
/// Thrown when the operator's workload allow-list in mode Enforce refuses a deploy (AB#10274 piece C). Its message
/// names every broken rule and becomes the workload's deploy status.
/// </summary>
public sealed class WorkloadAllowListException(string message) : Exception(message);

/// <summary>
/// The operator's second gate of the workload allow-list (AB#10274 piece C): the Helm repository of a workload and
/// the objects of its rendered manifest. Pure evaluation; the reconciler decides what Audit and Enforce do with the
/// result.
/// </summary>
/// <remarks>
/// Rules (see <see cref="WorkloadAllowListOptions"/>): the repository URL is on <c>HelmRepositories</c>; every
/// image of every object (manifest and every hook except pure test hooks, items of a <c>List</c> included) lies
/// under an entry of <c>ImageRegistries</c>; no object names a namespace other than the target namespace; no object
/// (and no <c>crds/</c> file of the chart) is cluster-scoped unless the chart is on <c>ClusterScopedCharts</c>. What cannot be read - a manifest YAMLDotNet
/// cannot load, a YAML merge key, an object without apiVersion or kind, a kind whose scope discovery cannot tell, an
/// image reference that is no valid Docker reference - counts as a violation (fail closed).
/// </remarks>
public static class WorkloadAllowList
{
    /// <summary>Rule: the Helm repository URL.</summary>
    public const string HelmRepositoriesRule = "WorkloadAllowList:HelmRepositories";

    /// <summary>Rule: the images of the rendered manifest.</summary>
    public const string ImageRegistriesRule = "WorkloadAllowList:ImageRegistries";

    /// <summary>Rule: every object stays in the target namespace.</summary>
    public const string TargetNamespaceRule = "WorkloadAllowList:TargetNamespace";

    /// <summary>Rule: cluster-scoped objects only for listed charts.</summary>
    public const string ClusterScopedChartsRule = "WorkloadAllowList:ClusterScopedCharts";

    /// <summary>Rule: the rendered manifest must be readable as plain Kubernetes objects.</summary>
    public const string RenderedManifestRule = "WorkloadAllowList:RenderedManifest";

    private const int MaxDepth = 64;
    private const string StringTag = "tag:yaml.org,2002:str";
    private const int MaxNodes = 200_000;

    private static readonly string[] DockerHubAliases = ["index.docker.io", "registry-1.docker.io", "registry.hub.docker.com"];
    private static readonly string[] NullLiterals = ["", "~", "null", "Null", "NULL"];

    // distribution/reference grammar: a path component, a domain (host with optional port), a tag.
    private static readonly Regex PathComponent = new("^[a-z0-9]+(?:(?:[._]|__|[-]+)[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    private static readonly Regex Domain = new(
        "^(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?)(?:\\.(?:[a-zA-Z0-9](?:[a-zA-Z0-9-]*[a-zA-Z0-9])?))*(?::[0-9]+)?$",
        RegexOptions.CultureInvariant);
    private static readonly Regex Tag = new("^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$", RegexOptions.CultureInvariant);
    private static readonly Regex Digest = new("^[A-Za-z][A-Za-z0-9]*(?:[-_+.][A-Za-z][A-Za-z0-9]*)*:[0-9a-fA-F]{32,}$", RegexOptions.CultureInvariant);

    /// <summary>The repository rule: an empty list when <paramref name="repositoryUrl"/> is on the list.</summary>
    public static IReadOnlyList<WorkloadAllowListViolation> RepositoryViolations(string? repositoryUrl,
        WorkloadAllowListOptions options)
    {
        var allowed = (options.HelmRepositories ?? [])
            .Select(NormalizeRepositoryUrl)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var normalized = NormalizeRepositoryUrl(repositoryUrl);
        return normalized != null && allowed.Contains(normalized)
            ? []
            : [new WorkloadAllowListViolation(HelmRepositoriesRule,
                $"the Helm repository '{DisplayUrl(repositoryUrl)}' is not on this cluster's allow-list")];
    }

    /// <summary>
    /// The manifest rules for what helm rendered. <paramref name="isNamespaced"/> answers the scope of an
    /// (apiVersion, kind) pair from API discovery: <c>true</c> namespaced, <c>false</c> cluster-scoped, <c>null</c>
    /// unknown; an exception counts as unknown.
    /// </summary>
    public static async Task<IReadOnlyList<WorkloadAllowListViolation>> ManifestViolationsAsync(
        HelmRenderedRelease? rendered, string targetNamespace, string? repositoryUrl, string? chartName,
        WorkloadAllowListOptions options, Func<string, string, CancellationToken, Task<bool?>> isNamespaced,
        CancellationToken cancellationToken)
    {
        var violations = new List<WorkloadAllowListViolation>();
        if (rendered == null)
        {
            violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                "helm returned no rendered release, so the manifest cannot be checked"));
            return violations;
        }

        var registries = (options.ImageRegistries ?? [])
            .Select(NormalizeRegistryEntry)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var chart = chartName?.Trim() ?? string.Empty;
        var clusterScopedAllowed = IsClusterScopedAllowed(repositoryUrl, chartName, options);

        // The chart's own crds/ files are installed by helm outside manifest and hooks; a CRD is cluster-scoped.
        if (!clusterScopedAllowed)
        {
            foreach (var crd in rendered.CrdFileNames)
            {
                violations.Add(new WorkloadAllowListViolation(ClusterScopedChartsRule,
                    $"chart '{chart}' ships the CRD file '{crd}', and may not create cluster-scoped objects"));
            }
        }

        var objects = new List<(YamlMappingNode Node, string Source)>();
        ReadObjects(rendered.Manifest, "manifest", objects, violations);
        foreach (var hook in rendered.Hooks)
        {
            if (hook.IsTestOnly)
            {
                // Runs only on `helm test`, which the operator never calls.
                continue;
            }

            ReadObjects(hook.Manifest, $"hook {hook.Path}", objects, violations);
        }

        var scopes = new Dictionary<(string, string), bool?>();
        foreach (var (node, source) in objects)
        {
            await CheckObjectAsync(node, source, 0, targetNamespace, registries, clusterScopedAllowed, chart,
                isNamespaced, scopes, violations, cancellationToken);
        }

        return violations;
    }

    /// <summary>The dry run names only the chart's own <c>crds/</c> files, so those of its sub-charts are judged apart.</summary>
    public static WorkloadAllowListViolation SubChartCrdsViolation(string? chartName) =>
        new(ClusterScopedChartsRule,
            $"a sub-chart of chart '{chartName?.Trim()}' ships crds/ files, and may not create cluster-scoped objects");

    /// <summary>True when (repository, chart) is on <c>ClusterScopedCharts</c>, compared after normalisation.</summary>
    public static bool IsClusterScopedAllowed(string? repositoryUrl, string? chartName, WorkloadAllowListOptions options)
    {
        var repository = NormalizeRepositoryUrl(repositoryUrl);
        var chart = chartName?.Trim() ?? string.Empty;
        return repository != null && chart.Length > 0 &&
               (options.ClusterScopedCharts ?? []).Any(entry => entry != null &&
                   string.Equals(NormalizeRepositoryUrl(entry.RepositoryUrl), repository, StringComparison.Ordinal) &&
                   string.Equals(entry.ChartName?.Trim(), chart, StringComparison.Ordinal));
    }

    private static void ReadObjects(string manifest, string source, List<(YamlMappingNode, string)> objects,
        List<WorkloadAllowListViolation> violations)
    {
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return;
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(manifest));
        }
        catch (Exception)
        {
            // Duplicate keys, broken syntax, an alias to nothing: what YAMLDotNet cannot read is not judged.
            violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                $"the {source} cannot be read as YAML"));
            return;
        }

        foreach (var document in stream.Documents)
        {
            switch (document.RootNode)
            {
                case YamlMappingNode mapping:
                    objects.Add((mapping, source));
                    break;
                case YamlScalarNode scalar when IsNullScalar(scalar):
                    break;
                default:
                    violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                        $"a document of the {source} is not a Kubernetes object"));
                    break;
            }
        }
    }

    private static async Task CheckObjectAsync(YamlMappingNode node, string source, int listDepth,
        string targetNamespace, IReadOnlyCollection<string> registries, bool clusterScopedAllowed, string chart,
        Func<string, string, CancellationToken, Task<bool?>> isNamespaced, Dictionary<(string, string), bool?> scopes,
        List<WorkloadAllowListViolation> violations, CancellationToken cancellationToken)
    {
        var apiVersion = ScalarText(node, "apiVersion");
        var kind = ScalarText(node, "kind");
        var name = Child(node, "metadata") is YamlMappingNode meta ? ScalarText(meta, "name") : null;
        var label = $"{kind ?? "(no kind)"}/{name ?? "(no name)"} ({source})";

        var nodeCount = 0;
        if (!IsPlainTree(node, 0, ref nodeCount))
        {
            violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                $"{label} uses a YAML merge key, an explicit tag or a non-text key, or is too large or deep to check"));
            return;
        }

        if (string.IsNullOrWhiteSpace(apiVersion) || string.IsNullOrWhiteSpace(kind))
        {
            violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                $"{label} has no apiVersion or kind"));
            return;
        }

        // apimachinery decodes ANY object with a non-null `items` key as a list, whatever its kind, and helm's
        // resource builder applies the items instead of the envelope: each item is checked as an object of its own,
        // and an `items` that is no list of objects is refused.
        var itemsNode = Child(node, "items");
        if (itemsNode != null && !(itemsNode is YamlScalarNode itemsScalar && IsNullScalar(itemsScalar)))
        {
            if (itemsNode is not YamlSequenceNode items)
            {
                violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                    $"{label} has an items key that is not a list of objects"));
                return;
            }

            if (listDepth >= 4)
            {
                violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                    $"{label} nests lists too deep to check"));
                return;
            }

            foreach (var item in items.Children)
            {
                if (item is YamlMappingNode itemNode)
                {
                    await CheckObjectAsync(itemNode, $"{source}, item of {kind}", listDepth + 1, targetNamespace,
                        registries, clusterScopedAllowed, chart, isNamespaced, scopes, violations, cancellationToken);
                }
                else
                {
                    violations.Add(new WorkloadAllowListViolation(RenderedManifestRule,
                        $"an item of {label} is not a Kubernetes object"));
                }
            }

            return;
        }

        // (b) the target namespace.
        if (Child(node, "metadata") is YamlMappingNode metadata)
        {
            var ns = Child(metadata, "namespace");
            if (ns is YamlScalarNode nsScalar)
            {
                if (!IsNullScalar(nsScalar) && !string.Equals(nsScalar.Value, targetNamespace, StringComparison.Ordinal))
                {
                    violations.Add(new WorkloadAllowListViolation(TargetNamespaceRule,
                        $"{label} names namespace '{nsScalar.Value}', not the workload's namespace '{targetNamespace}'"));
                }
            }
            else if (ns != null)
            {
                violations.Add(new WorkloadAllowListViolation(TargetNamespaceRule,
                    $"{label} has a metadata.namespace that is not a text"));
            }
        }

        // (c) the scope.
        var key = (apiVersion.Trim(), kind.Trim());
        if (!scopes.TryGetValue(key, out var namespaced))
        {
            try
            {
                namespaced = await isNamespaced(key.Item1, key.Item2, cancellationToken);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                namespaced = null;
            }

            scopes[key] = namespaced;
        }

        if (namespaced != true && !clusterScopedAllowed)
        {
            violations.Add(new WorkloadAllowListViolation(ClusterScopedChartsRule, namespaced == false
                ? $"{label} is cluster-scoped ({apiVersion}), and chart '{chart}' may not create cluster-scoped objects"
                : $"the scope of {label} ({apiVersion}) cannot be determined, so it counts as cluster-scoped, and chart '{chart}' may not create cluster-scoped objects"));
        }

        // (a) the images. ConfigMaps and Secrets carry no pod specs; their data keys are free text.
        if (apiVersion.Trim() == "v1" && kind.Trim() is "ConfigMap" or "Secret")
        {
            return;
        }

        foreach (var (path, reference) in Images(node, string.Empty))
        {
            var normalized = NormalizeImageReference(reference);
            if (normalized == null)
            {
                violations.Add(new WorkloadAllowListViolation(ImageRegistriesRule,
                    $"{label} has image '{reference}' at {path}, which is no valid image reference"));
            }
            else if (!IsUnderAllowedRegistry(normalized, registries))
            {
                violations.Add(new WorkloadAllowListViolation(ImageRegistriesRule,
                    $"{label} pulls image '{reference}' at {path}, which is not under an allowed registry"));
            }
        }
    }

    /// <summary>Every image of an object: the value of a key named <c>image</c> anywhere, with its path.</summary>
    private static IEnumerable<(string Path, string Reference)> Images(YamlNode node, string path)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (keyNode, value) in mapping.Children)
                {
                    var key = ((YamlScalarNode)keyNode).Value ?? string.Empty;
                    var childPath = path.Length == 0 ? key : $"{path}.{key}";
                    if (string.Equals(key, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var image in ImageValues(value, childPath))
                        {
                            yield return image;
                        }

                        continue;
                    }

                    foreach (var image in Images(value, childPath))
                    {
                        yield return image;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                var i = 0;
                foreach (var item in sequence.Children)
                {
                    foreach (var image in Images(item, $"{path}[{i}]"))
                    {
                        yield return image;
                    }

                    i++;
                }

                break;
        }
    }

    private static IEnumerable<(string, string)> ImageValues(YamlNode value, string path)
    {
        switch (value)
        {
            case YamlScalarNode scalar:
                if (!IsNullScalar(scalar))
                {
                    yield return (path, scalar.Value ?? string.Empty);
                }

                break;
            case YamlMappingNode mapping:
                // An image volume (volumes[].image.reference) pulls an OCI image too; a CR's {registry, repository}
                // form is composed the way such charts compose it.
                if (Child(mapping, "reference") is YamlScalarNode reference && !IsNullScalar(reference))
                {
                    yield return ($"{path}.reference", reference.Value ?? string.Empty);
                }

                if (Child(mapping, "repository") is YamlScalarNode repository && !IsNullScalar(repository))
                {
                    var registry = Child(mapping, "registry") is YamlScalarNode r && !IsNullScalar(r)
                        ? r.Value!.Trim().TrimEnd('/') + "/"
                        : string.Empty;
                    yield return ($"{path}.repository", registry + repository.Value);
                }

                foreach (var nested in Images(mapping, path))
                {
                    yield return nested;
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var nested in Images(sequence, path))
                {
                    yield return nested;
                }

                break;
        }
    }

    /// <summary>
    /// True when <paramref name="node"/> is a tree the Kubernetes YAML decoder reads exactly as YAMLDotNet does (see the
    /// private overload). Also used by <see cref="AgentHostSecretReferences"/> (AB#11118) and
    /// <see cref="WorkloadSecretReferences"/>.
    /// </summary>
    internal static bool IsPlainTree(YamlNode node)
    {
        var count = 0;
        return IsPlainTree(node, 0, ref count);
    }

    /// <summary>
    /// True when the tree has only untagged text keys, each once per mapping, no merge key, no explicit value tag
    /// other than <c>!!str</c>, and stays within the size limits. YAMLDotNet resolves aliases to the anchored node, so
    /// an alias is walked like a copy; a merge key (<c>&lt;&lt;</c>) is applied by the Kubernetes YAML decoder but not
    /// by YAMLDotNet, so it could hide a key from this check.
    /// </summary>
    private static bool IsPlainTree(YamlNode node, int depth, ref int count)
    {
        if (++count > MaxNodes || depth > MaxDepth ||
            (!node.Tag.IsEmpty && !node.Tag.IsNonSpecific && node.Tag.Value != StringTag))
        {
            // An explicit tag (!!merge, !!null on a text, a custom tag) may be read differently by the Kubernetes
            // decoder than here; plain rendered manifests carry none.
            return false;
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in mapping.Children)
                {
                    // A key must be plain text: no merge key, no tag (`! kind`, `!!str kind` are other keys than `kind`
                    // for YAMLDotNet, the same key for the Kubernetes decoder, where the last one wins), and no key
                    // text twice in one mapping (a quoted and a plain `kind`).
                    if (key is not YamlScalarNode keyScalar || keyScalar.Value == "<<" ||
                        (!keyScalar.Tag.IsEmpty &&
                         !(keyScalar.Style is not YamlDotNet.Core.ScalarStyle.Plain && keyScalar.Tag.IsNonSpecific)) ||
                        !keys.Add(keyScalar.Value ?? string.Empty) ||
                        !IsPlainTree(key, depth + 1, ref count))
                    {
                        return false;
                    }

                    if (!IsPlainTree(value, depth + 1, ref count))
                    {
                        return false;
                    }
                }

                return true;
            case YamlSequenceNode sequence:
                foreach (var item in sequence.Children)
                {
                    if (!IsPlainTree(item, depth + 1, ref count))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return true;
        }
    }

    // By key text, not by YamlScalarNode equality (which includes the tag); IsPlainTree has refused tagged and
    // repeated keys before any lookup.
    private static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(c => c.Key is YamlScalarNode k && string.Equals(k.Value, key, StringComparison.Ordinal)).Value;

    private static string? ScalarText(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar && !IsNullScalar(scalar) ? scalar.Value : null;

    internal static bool IsNullScalar(YamlScalarNode scalar) =>
        scalar.Value == null ||
        (scalar.Style == YamlDotNet.Core.ScalarStyle.Plain && NullLiterals.Contains(scalar.Value, StringComparer.Ordinal)) ||
        (scalar.Style is not YamlDotNet.Core.ScalarStyle.Plain && scalar.Value.Length == 0);

    /// <summary>
    /// A Helm repository URL as <c>scheme://host[:port]/path</c>: scheme and host lower case, default port and
    /// trailing slashes dropped. <c>null</c> when it is no absolute URL or carries user info, a query or a fragment.
    /// Same normalisation as the controller's gate.
    /// </summary>
    public static string? NormalizeRepositoryUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrEmpty(uri.Host) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment))
        {
            return null;
        }

        var port = uri.IsDefaultPort || uri.Port < 0 ? string.Empty : $":{uri.Port}";
        return $"{uri.Scheme.ToLowerInvariant()}://{uri.IdnHost.ToLowerInvariant()}{port}{uri.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>
    /// An image reference as <c>registry/path</c> without tag or digest, by the rules container runtimes use
    /// (distribution/reference): a first segment with a dot, a colon, <c>localhost</c> or an upper-case letter is the
    /// registry, otherwise <c>docker.io</c>; a single Docker Hub segment gets <c>library/</c>. <c>null</c> when it is
    /// no valid reference (white space, empty or upper-case path segments, a scheme, a broken tag or digest).
    /// </summary>
    public static string? NormalizeImageReference(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        var value = reference.Trim();
        if (value.Any(char.IsWhiteSpace) || value.Contains("://", StringComparison.Ordinal))
        {
            return null;
        }

        var at = value.IndexOf('@');
        if (at >= 0)
        {
            if (!Digest.IsMatch(value[(at + 1)..]))
            {
                return null;
            }

            value = value[..at];
        }

        var lastSlash = value.LastIndexOf('/');
        var colon = value.LastIndexOf(':');
        if (colon > lastSlash)
        {
            if (!Tag.IsMatch(value[(colon + 1)..]))
            {
                return null;
            }

            value = value[..colon];
        }

        var segments = value.Split('/');
        if (segments.Any(s => s.Length == 0))
        {
            return null;
        }

        string domain;
        string[] path;
        var first = segments[0];
        if (segments.Length > 1 && (first.Contains('.') || first.Contains(':') || first == "localhost" ||
                                    first.Any(char.IsUpper)))
        {
            if (!Domain.IsMatch(first))
            {
                return null;
            }

            domain = CanonicalRegistry(first);
            path = segments[1..];
        }
        else
        {
            domain = "docker.io";
            path = segments;
        }

        if (path.Any(p => !PathComponent.IsMatch(p)))
        {
            return null;
        }

        if (domain == "docker.io" && path.Length == 1)
        {
            path = ["library", path[0]];
        }

        return $"{domain}/{string.Join('/', path)}";
    }

    /// <summary>
    /// A registry entry (a host, optionally with a namespace path), lower case, without trailing slashes, Docker Hub
    /// aliases mapped to <c>docker.io</c>. <c>null</c> when it does not start with a registry host. Same as the
    /// controller's gate.
    /// </summary>
    public static string? NormalizeRegistryEntry(string? registry)
    {
        if (string.IsNullOrWhiteSpace(registry))
        {
            return null;
        }

        var value = registry.Trim().TrimEnd('/').ToLowerInvariant();
        var segments = value.Split('/');
        if (segments.Any(s => s.Length == 0 || s.Any(char.IsWhiteSpace)) || value.Contains("://", StringComparison.Ordinal) ||
            !(segments[0].Contains('.') || segments[0].Contains(':') || segments[0] == "localhost"))
        {
            return null;
        }

        segments[0] = CanonicalRegistry(segments[0]);
        return string.Join('/', segments);
    }

    /// <summary>True when <paramref name="normalized"/> equals an entry or lies below one on a segment boundary.</summary>
    public static bool IsUnderAllowedRegistry(string normalized, IReadOnlyCollection<string> entries) =>
        entries.Any(entry => string.Equals(normalized, entry, StringComparison.Ordinal) ||
                             normalized.StartsWith(entry + "/", StringComparison.Ordinal));

    private static string CanonicalRegistry(string host)
    {
        var lower = host.ToLowerInvariant();
        return DockerHubAliases.Contains(lower) ? "docker.io" : lower;
    }

    private static string DisplayUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return string.Empty;
        }

        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
            ? $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath}" +
              (string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment)
                  ? string.Empty
                  : " (with user info, query or fragment)")
            : "(not an absolute URL)";
    }
}
