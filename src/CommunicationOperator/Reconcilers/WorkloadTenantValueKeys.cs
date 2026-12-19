using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The value keys a workload that receives cluster secrets may set itself, through its <c>ValuesYaml</c> or a
///     ValueOverride, and the values they may carry. Such a pod holds installation-wide credentials, so its own values
///     may only size and place it and raise its modes, plus the pipeline service account the controller appends and the
///     LLM gateway URL (an absolute http(s) URL, rendered as one quoted environment variable); probes, volumes,
///     annotations, other secrets, cluster dependencies, service URIs and the image registry come from the chart and the
///     operator's cluster context alone. <c>image.repository</c> and <c>image.tag</c> are refused too, unless the
///     cluster lists that exact repository for the workload's tenant (<see cref="WorkloadAllowListOptions.ClusterSecretTenantImages" />);
///     then the repository must be listed and the tag a plain tag. Charts render some of these values unquoted, so a scalar key takes only a
///     plain number or word, and every other value only a single line. A violation refuses the deploy before any
///     secret, repository or helm run. Workloads without cluster secrets are not judged, nor
///     is an agent host, which gets none whatever its flag says.
/// </summary>
public static class WorkloadTenantValueKeys
{
    private const int MaximumDepth = 32;
    private const int MaximumNodes = 10_000;
    private const int MaximumValueLength = 256;
    private const string ServiceAccountClientSecretKey = "secrets.serviceAccountClientSecret";
    private const string ImageRepositoryKey = "image.repository";
    private const string ImageTagKey = "image.tag";

    /// <summary>The image keys a tenant may set only with a cluster entry for it.</summary>
    private static readonly HashSet<string> TenantImageKeys = new(StringComparer.Ordinal) { ImageRepositoryKey, ImageTagKey };

    private static readonly HashSet<string> PlainTags = new(StringComparer.Ordinal)
    {
        "tag:yaml.org,2002:str", "tag:yaml.org,2002:int", "tag:yaml.org,2002:map", "tag:yaml.org,2002:seq"
    };

    private static readonly Regex PlainNumber = new(@"^[0-9]{1,9}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PlainWord = new(@"^[A-Za-z][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClientIdentifier = new(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}\z", RegexOptions.CultureInvariant);

    /// <summary>
    ///     An absolute http(s) URL of host, optional port and path only: no user info (no '@'), no query, no fragment,
    ///     no blank, no quote. The adapter only sends HTTP requests there; the chart renders it as one quoted variable.
    /// </summary>
    private static readonly Regex HttpUrl = new(
        @"^https?://[A-Za-z0-9](?:[A-Za-z0-9.-]{0,252}[A-Za-z0-9])?(?::[0-9]{1,5})?(?:/[A-Za-z0-9._~%/-]*)?\z",
        RegexOptions.CultureInvariant);

    /// <summary>A plain image tag (the OCI tag grammar): no digest, no '/', ':' or '@', at most 128 characters.</summary>
    private static readonly Regex ImageTag = new(@"^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);

    /// <summary>Keys that take one scalar and nothing below them, with the form of that scalar.</summary>
    private static readonly IReadOnlyDictionary<string, Regex?> ScalarKeys = new Dictionary<string, Regex?>(StringComparer.Ordinal)
    {
        ["replicaCount"] = PlainNumber,
        ["terminationGracePeriodSeconds"] = PlainNumber,
        ["logLevel"] = PlainWord,
        ["logLevelRoot"] = PlainWord,
        ["runtimeReadGuard.mode"] = PlainWord,
        ["dataPermissions.defaultWriteMode"] = PlainWord,
        ["dataPermissions.typeRolesMode"] = PlainWord,
        ["serviceAccountClientId"] = ClientIdentifier,
        ["llmGatewayUrl"] = HttpUrl,
        [ServiceAccountClientSecretKey] = null
    };

    /// <summary>Keys a workload may set with everything below them; every value below is a single line.</summary>
    public static readonly IReadOnlyList<string> AllowedMapKeys = ["resources", "autoscaling", "nodeSelector", "tolerations", "affinity"];

    /// <summary>Every key a workload may set: <see cref="AllowedMapKeys" /> and the scalar keys.</summary>
    public static IReadOnlyList<string> AllowedKeys => [.. AllowedMapKeys, .. ScalarKeys.Keys];

    /// <summary>Every refused key or value of <paramref name="workload" />, without any tenant image entry.</summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload) => Violations(workload, []);

    /// <summary>
    ///     Every refused key or value of <paramref name="workload" />, never the value itself; empty when none.
    ///     <paramref name="tenantImages" /> are the cluster's entries; only those of the workload's own tenant (as the
    ///     controller deploys it) count.
    /// </summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload,
        IReadOnlyList<WorkloadAllowListTenantImageOptions> tenantImages)
    {
        if (!WorkloadReconciler.GetsClusterSecrets(workload))
        {
            return [];
        }

        var listedRepositories = tenantImages
            .Where(entry => !string.IsNullOrEmpty(entry.TenantId) &&
                            string.Equals(entry.TenantId, workload.TenantId, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Repository)
            .Where(repository => !string.IsNullOrEmpty(repository))
            .ToHashSet(StringComparer.Ordinal);
        var imageLeaves = new List<(string Source, string KeyPath, YamlNode? ValueNode)>();
        var violations = new List<string>();
        foreach (var (keyPath, valueNode) in ValuesYamlLeaves(workload.ValuesYaml, violations))
        {
            if (TenantImageKeys.Contains(keyPath))
            {
                imageLeaves.Add(("ValuesYaml", keyPath, valueNode));
                continue;
            }

            JudgeLeaf(violations, "ValuesYaml", keyPath, valueNode);
        }

        foreach (var valueOverride in workload.Values ?? [])
        {
            if (string.IsNullOrWhiteSpace(valueOverride.Path))
            {
                continue;
            }

            var keyPath = valueOverride.Path.Trim();
            if (!IsSingleLine(keyPath))
            {
                violations.Add($"A ValueOverride key is not a single line of at most {MaximumValueLength} characters");
                continue;
            }

            if (valueOverride.IsSecret && keyPath != ServiceAccountClientSecretKey)
            {
                violations.Add($"ValueOverride key '{keyPath}' is secret-flagged");
                continue;
            }

            var valueNode = valueOverride.IsSecret ? null : new YamlScalarNode(valueOverride.Value);
            if (TenantImageKeys.Contains(keyPath))
            {
                imageLeaves.Add(("ValueOverride", keyPath, valueNode));
                continue;
            }

            JudgeLeaf(violations, "ValueOverride", keyPath, valueNode);
        }

        JudgeImageLeaves(violations, imageLeaves, listedRepositories);
        return violations;
    }

    /// <summary>
    ///     Without an entry for the tenant every image key is refused. With one, every <c>image.repository</c> must be a
    ///     listed repository, and <c>image.tag</c> a plain tag next to such a repository: a tag alone would pick any
    ///     version of the chart's own image.
    /// </summary>
    private static void JudgeImageLeaves(List<string> violations,
        List<(string Source, string KeyPath, YamlNode? ValueNode)> imageLeaves, HashSet<string> listedRepositories)
    {
        var repositoryLeaves = imageLeaves.Where(leaf => leaf.KeyPath == ImageRepositoryKey).ToList();
        var hasOnlyListedRepositories = repositoryLeaves.Count > 0 && repositoryLeaves.All(leaf =>
            ScalarValue(leaf.ValueNode) is { } repository && listedRepositories.Contains(repository));
        foreach (var (source, keyPath, valueNode) in imageLeaves)
        {
            if (listedRepositories.Count == 0)
            {
                violations.Add($"{source} key '{keyPath}'");
            }
            else if (keyPath == ImageRepositoryKey)
            {
                if (!(ScalarValue(valueNode) is { } repository && listedRepositories.Contains(repository)))
                {
                    violations.Add($"{source} value of key '{keyPath}' is not an image repository the cluster lists for this tenant");
                }
            }
            else if (!hasOnlyListedRepositories)
            {
                violations.Add($"{source} key '{keyPath}' is set without an image.repository the cluster lists for this tenant");
            }
            else if (!(ScalarValue(valueNode) is { } tag && ImageTag.IsMatch(tag)))
            {
                violations.Add($"{source} value of key '{keyPath}' is not a plain image tag");
            }
        }
    }

    private static string? ScalarValue(YamlNode? valueNode) =>
        valueNode is YamlScalarNode { Value: { Length: > 0 } value } ? value : null;

    private static void JudgeLeaf(List<string> violations, string source, string keyPath, YamlNode? valueNode)
    {
        if (ScalarKeys.TryGetValue(keyPath, out var scalarForm))
        {
            if (!IsPlainScalar(valueNode, scalarForm))
            {
                violations.Add($"{source} value of key '{keyPath}' is not {FormDescription(scalarForm)}");
            }

            return;
        }

        var isBelowMapKey = AllowedMapKeys.Any(mapKey => keyPath == mapKey ||
                                                         keyPath.StartsWith(mapKey + ".", StringComparison.Ordinal) ||
                                                         keyPath.StartsWith(mapKey + "[", StringComparison.Ordinal));
        if (!isBelowMapKey)
        {
            violations.Add($"{source} key '{keyPath}'");
        }
        else if (!IsSingleLineTree(valueNode))
        {
            violations.Add($"{source} value of key '{keyPath}' is not a single line");
        }
    }

    private static string FormDescription(Regex? scalarForm)
    {
        if (scalarForm == PlainNumber)
        {
            return "a plain number";
        }

        if (scalarForm == PlainWord)
        {
            return "a plain word";
        }

        if (scalarForm == HttpUrl)
        {
            return "an absolute http(s) URL without user info, query or fragment";
        }

        return scalarForm == ClientIdentifier ? "a client id" : "a single line";
    }

    private static bool IsPlainScalar(YamlNode? valueNode, Regex? scalarForm) => valueNode switch
    {
        null => true,
        YamlScalarNode { Value: null or "" } => true,
        YamlScalarNode scalar => scalarForm?.IsMatch(scalar.Value!) ?? IsSingleLine(scalar.Value!),
        _ => false
    };

    private static bool IsSingleLineTree(YamlNode? valueNode) => valueNode switch
    {
        null => true,
        YamlScalarNode scalar => IsSingleLine(scalar.Value ?? string.Empty),
        YamlSequenceNode sequence => sequence.Children.All(IsSingleLineTree),
        YamlMappingNode mapping => mapping.Children.All(entry => IsSingleLineTree(entry.Key) && IsSingleLineTree(entry.Value)),
        _ => false
    };

    private static bool IsSingleLine(string value) =>
        value.Length <= MaximumValueLength && !value.Any(IsLineBreakOrControl);

    private static bool IsLineBreakOrControl(char character) =>
        character is '\u0085' or '\u2028' or '\u2029' || (char.IsControl(character) && character != '\t');

    private static List<(string KeyPath, YamlNode ValueNode)> ValuesYamlLeaves(string? valuesYaml, List<string> violations)
    {
        var leaves = new List<(string, YamlNode)>();
        if (string.IsNullOrWhiteSpace(valuesYaml))
        {
            return leaves;
        }

        var limitViolation = $"ValuesYaml is deeper than {MaximumDepth} levels or larger than {MaximumNodes} nodes";
        var stream = new YamlStream();
        try
        {
            if (!IsWithinLimitsBeforeLoading(valuesYaml))
            {
                violations.Add(limitViolation);
                return leaves;
            }

            stream.Load(new StringReader(valuesYaml));
        }
        catch (Exception)
        {
            violations.Add("ValuesYaml cannot be read as YAML");
            return leaves;
        }

        foreach (var document in stream.Documents)
        {
            var visitedNodeCount = 0;
            if (!IsWithinLimits(document.RootNode, 0, ref visitedNodeCount))
            {
                violations.Add(limitViolation);
                return leaves;
            }

            if (!HasOnlyPlainTags(document.RootNode))
            {
                violations.Add("ValuesYaml holds an explicit tag other than !!str, !!int, !!map or !!seq");
            }

            switch (document.RootNode)
            {
                case YamlMappingNode rootMapping:
                    CollectLeaves(rootMapping, string.Empty, leaves, violations);
                    break;
                case YamlScalarNode { Value: null or "" or "~" or "null" }:
                    break;
                default:
                    violations.Add("ValuesYaml is not a mapping of keys");
                    break;
            }
        }

        return leaves;
    }

    private static bool HasOnlyPlainTags(YamlNode node)
    {
        var hasPlainTag = node.Tag.IsEmpty || node.Tag.IsNonSpecific || PlainTags.Contains(node.Tag.Value);
        return hasPlainTag && node switch
        {
            YamlMappingNode mapping => mapping.Children.All(entry =>
                HasOnlyPlainTags(entry.Key) && HasOnlyPlainTags(entry.Value)),
            YamlSequenceNode sequence => sequence.Children.All(HasOnlyPlainTags),
            _ => true
        };
    }

    /// <summary>
    ///     Reads the parser events one by one: loading the tree recurses per level, and a stack overflow there would end
    ///     the operator process instead of refusing the deploy. Aliases count once here and are followed afterwards.
    /// </summary>
    private static bool IsWithinLimitsBeforeLoading(string valuesYaml)
    {
        var parser = new Parser(new StringReader(valuesYaml));
        var openCollectionCount = 0;
        var nodeCount = 0;
        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case MappingStart or SequenceStart:
                    openCollectionCount++;
                    nodeCount++;
                    break;
                case MappingEnd or SequenceEnd:
                    openCollectionCount--;
                    break;
                case Scalar or AnchorAlias:
                    nodeCount++;
                    break;
            }

            if (openCollectionCount > MaximumDepth + 1 || nodeCount > MaximumNodes)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsWithinLimits(YamlNode node, int depth, ref int visitedNodeCount)
    {
        if (++visitedNodeCount > MaximumNodes || depth > MaximumDepth)
        {
            return false;
        }

        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (keyNode, valueNode) in mapping.Children)
                {
                    if (!IsWithinLimits(keyNode, depth + 1, ref visitedNodeCount) ||
                        !IsWithinLimits(valueNode, depth + 1, ref visitedNodeCount))
                    {
                        return false;
                    }
                }

                return true;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    if (!IsWithinLimits(child, depth + 1, ref visitedNodeCount))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return true;
        }
    }

    private static void CollectLeaves(YamlMappingNode mapping, string parentPath, List<(string, YamlNode)> leaves,
        List<string> violations)
    {
        foreach (var (keyNode, valueNode) in mapping.Children)
        {
            var key = keyNode is YamlScalarNode scalarKey ? scalarKey.Value ?? string.Empty : keyNode.ToString();
            if (!IsSingleLine(key))
            {
                var place = parentPath.Length == 0 ? "at the top level" : $"below '{parentPath}'";
                violations.Add($"ValuesYaml has a key {place} that is not a single line of at most {MaximumValueLength} characters");
                continue;
            }

            var keyPath = parentPath.Length == 0 ? key : $"{parentPath}.{key}";
            var isScalarKey = ScalarKeys.ContainsKey(keyPath) || TenantImageKeys.Contains(keyPath);
            if (!isScalarKey && valueNode is YamlMappingNode childMapping && childMapping.Children.Count > 0)
            {
                CollectLeaves(childMapping, keyPath, leaves, violations);
            }
            else
            {
                leaves.Add((keyPath, valueNode));
            }
        }
    }
}

/// <summary>A workload that receives cluster secrets sets a value key or value outside <see cref="WorkloadTenantValueKeys" />.</summary>
public sealed class WorkloadValuesRefusedException(string message) : Exception(message);
