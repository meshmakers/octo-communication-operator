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
///     may only size and place it and raise its modes, plus the pipeline service account the controller appends; image,
///     probes, volumes, annotations, other secrets, cluster dependencies and service URIs come from the chart and the
///     operator's cluster context alone. Charts render some of these values unquoted, so a scalar key takes only a
///     plain number or word, and every other value only a single line. A violation refuses the deploy before any
///     secret, repository or helm run. Judged is every workload <see cref="WorkloadReconciler.GetsClusterSecrets" />
///     names, also one without the flag that gets only the broker password or the OCR licence key. An adapter pool may
///     name its own ids, and maco-app its own client.
/// </summary>
public static class WorkloadTenantValueKeys
{
    private const int MaximumDepth = 32;
    private const int MaximumNodes = 10_000;
    private const int MaximumValueLength = 256;
    private const string ServiceAccountClientSecretKey = "secrets.serviceAccountClientSecret";
    private const string MacoChartName = "maco-app";
    private const string MacoClientSecretKey = "secrets.communicationClientSecret";

    private static readonly HashSet<string> PlainTags = new(StringComparer.Ordinal)
    {
        "tag:yaml.org,2002:str", "tag:yaml.org,2002:int", "tag:yaml.org,2002:map", "tag:yaml.org,2002:seq"
    };

    private static readonly Regex PlainNumber = new(@"^[0-9]{1,9}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PlainWord = new(@"^[A-Za-z][A-Za-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ClientIdentifier = new(@"^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}\z", RegexOptions.CultureInvariant);

    /// <summary>What the value of a scalar key must be, and the words a refusal uses for it.</summary>
    private sealed record ScalarRule(Func<string, bool> Accepts, string Description, bool AcceptsEmpty = true,
        bool MaySecretOverrideSetIt = false, bool MustSecretOverrideSetIt = false);

    private static readonly ScalarRule NumberRule = new(PlainNumber.IsMatch, "a plain number");
    private static readonly ScalarRule WordRule = new(PlainWord.IsMatch, "a plain word");
    private static readonly ScalarRule ClientIdentifierRule = new(ClientIdentifier.IsMatch, "a client id");

    /// <summary>Keys every judged workload may set; each takes one scalar and nothing below it.</summary>
    private static readonly IReadOnlyDictionary<string, ScalarRule> CommonScalarKeys =
        new Dictionary<string, ScalarRule>(StringComparer.Ordinal)
        {
            ["replicaCount"] = NumberRule,
            ["terminationGracePeriodSeconds"] = NumberRule,
            ["logLevel"] = WordRule,
            ["logLevelRoot"] = WordRule,
            ["runtimeReadGuard.mode"] = WordRule,
            ["dataPermissions.defaultWriteMode"] = WordRule,
            ["dataPermissions.typeRolesMode"] = WordRule,
            ["serviceAccountClientId"] = ClientIdentifierRule,
            [ServiceAccountClientSecretKey] = new(IsSingleLine, "a single line", MaySecretOverrideSetIt: true)
        };

    /// <summary>Keys a workload may set with everything below them; every value below is a single line.</summary>
    public static readonly IReadOnlyList<string> AllowedMapKeys = ["resources", "autoscaling", "nodeSelector", "tolerations", "affinity"];

    /// <summary>Every key <paramref name="workload" /> may set: <see cref="AllowedMapKeys" /> and its scalar keys.</summary>
    public static IReadOnlyList<string> AllowedKeysOf(WorkloadDeployedDto workload) =>
        [.. AllowedMapKeys, .. ScalarKeysOf(workload).Keys];

    /// <summary>Every refused key or value of <paramref name="workload" />, never the value itself; empty when none.</summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload, OperatorOptions options)
    {
        if (!WorkloadReconciler.GetsClusterSecrets(workload, options))
        {
            return [];
        }

        var scalarKeys = ScalarKeysOf(workload);
        var violations = new List<string>();
        foreach (var (keyPath, valueNode) in ValuesYamlLeaves(workload.ValuesYaml, scalarKeys, violations))
        {
            JudgeLeaf(scalarKeys, violations, "ValuesYaml", keyPath, valueNode);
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

            if (valueOverride.IsSecret)
            {
                if (!scalarKeys.TryGetValue(keyPath, out var secretRule) || !secretRule.MaySecretOverrideSetIt)
                {
                    violations.Add($"ValueOverride key '{keyPath}' is secret-flagged");
                }

                continue;
            }

            JudgeLeaf(scalarKeys, violations, "ValueOverride", keyPath, new YamlScalarNode(valueOverride.Value));
        }

        return violations;
    }

    private static IReadOnlyDictionary<string, ScalarRule> ScalarKeysOf(WorkloadDeployedDto workload)
    {
        var scalarKeys = new Dictionary<string, ScalarRule>(CommonScalarKeys, StringComparer.Ordinal);
        if (workload.WorkloadType == WorkloadTypeDto.AdapterPool)
        {
            // The controller keeps an id the entity pins itself, so another tenant's id has to be refused here.
            scalarKeys["adapterPool.poolTenantId"] = OwnIdRule(workload.TenantId);
            scalarKeys["adapterPool.poolRtId"] = OwnIdRule(workload.WorkloadRtId);
        }

        if (workload.ChartName == MacoChartName)
        {
            scalarKeys["communicationClientId"] = ClientIdentifierRule;
            scalarKeys[MacoClientSecretKey] = new ScalarRule(IsSingleLine, "a secret-flagged ValueOverride",
                MaySecretOverrideSetIt: true, MustSecretOverrideSetIt: true);
        }

        return scalarKeys;
    }

    private static ScalarRule OwnIdRule(string ownId) =>
        new(value => string.Equals(value, ownId, StringComparison.Ordinal), "the pool's own id", AcceptsEmpty: false);

    private static void JudgeLeaf(IReadOnlyDictionary<string, ScalarRule> scalarKeys, List<string> violations,
        string source, string keyPath, YamlNode valueNode)
    {
        if (scalarKeys.TryGetValue(keyPath, out var scalarRule))
        {
            if (scalarRule.MustSecretOverrideSetIt || !IsAcceptedScalar(valueNode, scalarRule))
            {
                violations.Add($"{source} value of key '{keyPath}' is not {scalarRule.Description}");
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

    private static bool IsAcceptedScalar(YamlNode valueNode, ScalarRule scalarRule) => valueNode switch
    {
        YamlScalarNode { Value: null or "" } => scalarRule.AcceptsEmpty,
        YamlScalarNode scalar => scalarRule.Accepts(scalar.Value!),
        _ => false
    };

    private static bool IsSingleLineTree(YamlNode valueNode) => valueNode switch
    {
        YamlScalarNode scalar => IsSingleLine(scalar.Value ?? string.Empty),
        YamlSequenceNode sequence => sequence.Children.All(IsSingleLineTree),
        YamlMappingNode mapping => mapping.Children.All(entry => IsSingleLineTree(entry.Key) && IsSingleLineTree(entry.Value)),
        _ => false
    };

    private static bool IsSingleLine(string value) =>
        value.Length <= MaximumValueLength && !value.Any(IsLineBreakOrControl);

    private static bool IsLineBreakOrControl(char character) =>
        character is '\u0085' or '\u2028' or '\u2029' || (char.IsControl(character) && character != '\t');

    private static List<(string KeyPath, YamlNode ValueNode)> ValuesYamlLeaves(string? valuesYaml,
        IReadOnlyDictionary<string, ScalarRule> scalarKeys, List<string> violations)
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
                    CollectLeaves(rootMapping, string.Empty, scalarKeys, leaves, violations);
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

    private static void CollectLeaves(YamlMappingNode mapping, string parentPath,
        IReadOnlyDictionary<string, ScalarRule> scalarKeys, List<(string, YamlNode)> leaves, List<string> violations)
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
            var isScalarKey = scalarKeys.ContainsKey(keyPath);
            if (!isScalarKey && valueNode is YamlMappingNode childMapping && childMapping.Children.Count > 0)
            {
                CollectLeaves(childMapping, keyPath, scalarKeys, leaves, violations);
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
