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
///     then the repository must be listed and the tag a plain tag. A listed repository with a registry host counts only
///     while it is valid with the cluster's image registries and an empty operator image registry (AB#11745). Charts render some of these values unquoted, so a scalar key takes only a
///     plain number or word, and every other value only a single line. A violation refuses the deploy before any
///     secret, repository or helm run. Judged is every workload <see cref="WorkloadReconciler.GetsClusterSecrets" />
///     names, also one without the flag that gets only the broker password or the OCR licence key. An adapter pool may
///     name its own ids, maco-app its own client, and till-adapter its site settings and secrets.
/// </summary>
public static class WorkloadTenantValueKeys
{
    private const int MaximumDepth = 32;
    private const int MaximumNodes = 10_000;
    private const int MaximumValueLength = 256;
    private const string ServiceAccountClientSecretKey = "secrets.serviceAccountClientSecret";
    private const string MacoChartName = "maco-app";
    private const string MacoClientSecretKey = "secrets.communicationClientSecret";
    private const string TillAdapterChartName = "till-adapter";
    private const string ImageRepositoryKey = "image.repository";

    /// <summary>
    ///     Allowed only in <c>ValuesYaml</c> and only as the plain YAML boolean <c>false</c>: it can only keep the
    ///     certificate validation on. A ValueOverride is written as a quoted string, and the chart's
    ///     <c>if .Values.ignoreCertificateValidation</c> reads the string <c>"false"</c> as true, so that form stays refused.
    /// </summary>
    private const string IgnoreCertificateValidationKey = "ignoreCertificateValidation";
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

    /// <summary>A .NET time span: optional days, hours, minutes, seconds and an optional fraction.</summary>
    private static readonly Regex TimeSpanText = new(@"^(?:[0-9]{1,3}\.)?[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?\z",
        RegexOptions.CultureInvariant);

    /// <summary>What the value of a scalar key must be, and the words a refusal uses for it.</summary>
    private sealed record ScalarRule(Func<string, bool> Accepts, string Description, bool AcceptsEmpty = true,
        bool MaySecretOverrideSetIt = false, bool MustSecretOverrideSetIt = false);

    private static readonly ScalarRule NumberRule = new(PlainNumber.IsMatch, "a plain number");
    private static readonly ScalarRule WordRule = new(PlainWord.IsMatch, "a plain word");
    private static readonly ScalarRule ClientIdentifierRule = new(ClientIdentifier.IsMatch, "a client id");
    private static readonly ScalarRule IdentifierRule = new(ClientIdentifier.IsMatch, "a plain identifier");
    private static readonly ScalarRule HttpUrlRule =
        new(HttpUrl.IsMatch, "an absolute http(s) URL without user info, query or fragment");

    private static readonly ScalarRule SecretOverrideOnlyRule = new(IsSingleLine, "a secret-flagged ValueOverride",
        MaySecretOverrideSetIt: true, MustSecretOverrideSetIt: true);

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
            ["llmGatewayUrl"] = HttpUrlRule,
            [ServiceAccountClientSecretKey] = new(IsSingleLine, "a single line", MaySecretOverrideSetIt: true)
        };

    /// <summary>
    ///     Keys only the till adapter may set (AB#11867): the settings of its site and the files of its secrets
    ///     directory. Named one by one, never <c>settings.Till</c> as a whole: <c>Till:Signing:*:CashBoxIdFile</c>,
    ///     <c>:AccessTokenFile</c> and <c>:PosSystemIdFile</c> read any file, the process environment with the broker
    ///     password included, and send its content to the signing address, which is a value of the tenant as well.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, ScalarRule> TillAdapterScalarKeys =
        new Dictionary<string, ScalarRule>(StringComparer.Ordinal)
        {
            ["settings.Till.Signing.till-signing.Address"] = HttpUrlRule,
            ["settings.Till.Signing.till-signing.CashBoxId"] = IdentifierRule,
            ["settings.Till.Upload.receipts-centre.Address"] = HttpUrlRule,
            ["settings.Till.Upload.receipts-centre.TokenAddress"] = HttpUrlRule,
            ["settings.Till.Upload.receipts-centre.ClientId"] = ClientIdentifierRule,
            ["settings.Till.Upload.receipts-centre.TenantId"] = IdentifierRule,
            ["settings.Till.Upload.receipts-centre.SiteId"] = IdentifierRule,
            ["settings.Till.Orders.ReferencePrefix"] = IdentifierRule,
            ["settings.Till.CardTerminal.Mode"] = WordRule,
            ["settings.Till.CardTerminal.Delay"] = new(TimeSpanText.IsMatch, "a time span such as 00:00:02.5"),
            ["tillSecrets.Adapter__HttpTrigger__SiteToken"] = SecretOverrideOnlyRule,
            ["tillSecrets.Till__Signing__till-signing__AccessToken"] = SecretOverrideOnlyRule,
            ["tillSecrets.Till__Upload__receipts-centre__ClientSecret"] = SecretOverrideOnlyRule,
            ["tillSecrets.offline-configuration-key"] = SecretOverrideOnlyRule
        };

    /// <summary>Keys a workload may set with everything below them; every value below is a single line.</summary>
    public static readonly IReadOnlyList<string> AllowedMapKeys = ["resources", "autoscaling", "nodeSelector", "tolerations", "affinity"];

    /// <summary>Every key <paramref name="workload" /> may set: <see cref="AllowedMapKeys" /> and its scalar keys.</summary>
    public static IReadOnlyList<string> AllowedKeysOf(WorkloadDeployedDto workload) =>
        [.. AllowedMapKeys, .. ScalarKeysOf(workload).Keys];

    /// <summary>Every refused key or value of <paramref name="workload" />, without any tenant image entry.</summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload, OperatorOptions options) =>
        Violations(workload, options, []);

    /// <summary>
    ///     Every refused key or value of <paramref name="workload" />, never the value itself; empty when none.
    ///     <paramref name="tenantImages" /> are the cluster's entries; only those of the workload's own tenant (as the
    ///     controller deploys it) count.
    /// </summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload, OperatorOptions options,
        IReadOnlyList<WorkloadAllowListTenantImageOptions> tenantImages) =>
        Violations(workload, options, tenantImages, []);

    /// <summary>
    ///     Every refused key or value of <paramref name="workload" /> under the cluster's allow-list: its tenant image
    ///     entries count only as far as they are valid with its <c>ImageRegistries</c> and the operator's
    ///     <c>ImageRegistry</c> (<see cref="WorkloadAllowListRegistration.IsValidTenantImage(WorkloadAllowListTenantImageOptions, IReadOnlyCollection{string}, string?)" />),
    ///     so an entry with a registry host the start would refuse never opens a tenant value either (AB#11745).
    /// </summary>
    public static IReadOnlyList<string> Violations(WorkloadDeployedDto workload, OperatorOptions options,
        WorkloadAllowListOptions allowList) =>
        Violations(workload, options, allowList.ClusterSecretTenantImages, allowList.ImageRegistries);

    private static IReadOnlyList<string> Violations(WorkloadDeployedDto workload, OperatorOptions options,
        IReadOnlyList<WorkloadAllowListTenantImageOptions> tenantImages, IReadOnlyCollection<string> imageRegistries)
    {
        if (!WorkloadReconciler.GetsClusterSecrets(workload, options))
        {
            return [];
        }

        var listedRepositories = ListedEntries(workload, options, tenantImages, imageRegistries)
            .Select(entry => entry.Repository!)
            .ToHashSet(StringComparer.Ordinal);
        var imageLeaves = new List<(string Source, string KeyPath, YamlNode ValueNode)>();
        var scalarKeys = ScalarKeysOf(workload);
        var violations = new List<string>();
        foreach (var (keyPath, valueNode) in ValuesYamlLeaves(workload.ValuesYaml, scalarKeys, violations))
        {
            if (keyPath == IgnoreCertificateValidationKey)
            {
                if (!IsPlainFalse(valueNode))
                {
                    violations.Add($"ValuesYaml value of key '{keyPath}' is not the plain boolean false");
                }

                continue;
            }

            if (TenantImageKeys.Contains(keyPath))
            {
                imageLeaves.Add(("ValuesYaml", keyPath, valueNode));
                continue;
            }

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

            if (keyPath == IgnoreCertificateValidationKey)
            {
                violations.Add($"ValueOverride key '{keyPath}' (a ValueOverride is rendered as a string, which the " +
                               "chart reads as true; set it to false in ValuesYaml)");
                continue;
            }

            var valueNode = new YamlScalarNode(valueOverride.Value);
            if (TenantImageKeys.Contains(keyPath))
            {
                imageLeaves.Add(("ValueOverride", keyPath, valueNode));
                continue;
            }

            JudgeLeaf(scalarKeys, violations, "ValueOverride", keyPath, valueNode);
        }

        JudgeImageLeaves(violations, imageLeaves, listedRepositories);
        return violations;
    }

    /// <summary>Helm value path of the registry a chart puts in front of <c>image.repository</c>.</summary>
    public const string ImagePrivateRegistryKey = "image.privateRegistry";

    /// <summary>
    ///     True when <paramref name="workload" /> gets cluster secrets and names, as <c>image.repository</c> in its
    ///     <c>ValuesYaml</c> or a ValueOverride, a listed repository that carries its own registry host (AB#11745). The
    ///     reconciler then passes <see cref="ImagePrivateRegistryKey" /> empty with <c>--set</c>, which beats every values
    ///     layer and the chart's own default, so no registry can be put in front of the listed host: the pod runs
    ///     exactly <c>&lt;listed repository&gt;:&lt;tag&gt;</c>. Judged after <see cref="Violations(WorkloadDeployedDto, OperatorOptions, WorkloadAllowListOptions)" />,
    ///     which already refused every other repository value.
    /// </summary>
    public static bool NamesListedHostRepository(WorkloadDeployedDto workload, OperatorOptions options,
        WorkloadAllowListOptions allowList)
    {
        if (!WorkloadReconciler.GetsClusterSecrets(workload, options))
        {
            return false;
        }

        var hostRepositories = ListedEntries(workload, options, allowList.ClusterSecretTenantImages,
                allowList.ImageRegistries)
            .Where(entry => !WorkloadAllowListRegistration.IsValidTenantImage(entry))
            .Select(entry => entry.Repository!)
            .ToHashSet(StringComparer.Ordinal);
        if (hostRepositories.Count == 0)
        {
            return false;
        }

        var yamlRepositories = ValuesYamlLeaves(workload.ValuesYaml, ScalarKeysOf(workload), [])
            .Where(leaf => leaf.KeyPath == ImageRepositoryKey)
            .Select(leaf => ScalarValue(leaf.ValueNode));
        var overrideRepositories = (workload.Values ?? [])
            .Where(valueOverride => !valueOverride.IsSecret && valueOverride.Path?.Trim() == ImageRepositoryKey)
            .Select(valueOverride => valueOverride.Value);
        return yamlRepositories.Concat(overrideRepositories)
            .Any(repository => repository is not null && hostRepositories.Contains(repository));
    }

    /// <summary>
    ///     The cluster's tenant image entries for the workload's own tenant that are valid with its
    ///     <paramref name="imageRegistries" /> and the operator's image registry, each with a repository.
    /// </summary>
    private static IEnumerable<WorkloadAllowListTenantImageOptions> ListedEntries(WorkloadDeployedDto workload,
        OperatorOptions options, IReadOnlyList<WorkloadAllowListTenantImageOptions> tenantImages,
        IReadOnlyCollection<string> imageRegistries) =>
        tenantImages.Where(entry => !string.IsNullOrEmpty(entry.TenantId) &&
                                    string.Equals(entry.TenantId, workload.TenantId,
                                        StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrEmpty(entry.Repository) &&
                                    WorkloadAllowListRegistration.IsValidTenantImage(entry, imageRegistries,
                                        options.ImageRegistry));

    /// <summary>
    ///     Without an entry for the tenant every image key is refused. With one, every <c>image.repository</c> must be a
    ///     listed repository, and <c>image.tag</c> a plain tag next to such a repository: a tag alone would pick any
    ///     version of the chart's own image.
    /// </summary>
    private static void JudgeImageLeaves(List<string> violations,
        List<(string Source, string KeyPath, YamlNode ValueNode)> imageLeaves, HashSet<string> listedRepositories)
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

    /// <summary>The unquoted scalar <c>false</c> without a tag, which helm reads as the boolean false.</summary>
    private static bool IsPlainFalse(YamlNode valueNode) =>
        valueNode is YamlScalarNode { Style: ScalarStyle.Plain, Value: "false" } scalar &&
        scalar.Tag.IsEmpty;

    private static string? ScalarValue(YamlNode valueNode) =>
        valueNode is YamlScalarNode { Value: { Length: > 0 } value } ? value : null;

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
            scalarKeys[MacoClientSecretKey] = SecretOverrideOnlyRule;
        }

        if (workload.ChartName == TillAdapterChartName)
        {
            foreach (var (keyPath, scalarRule) in TillAdapterScalarKeys)
            {
                scalarKeys[keyPath] = scalarRule;
            }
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
            var isScalarKey = scalarKeys.ContainsKey(keyPath) || TenantImageKeys.Contains(keyPath) ||
                              keyPath == IgnoreCertificateValidationKey;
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
