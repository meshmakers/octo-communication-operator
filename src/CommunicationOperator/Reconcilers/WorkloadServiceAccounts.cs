using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestTrees;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.WorkloadSecretReferences;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Every workload shares its namespace with the ServiceAccounts of the operator and of the other releases. Its pods
///     may therefore run only as <c>default</c> or as an account its own release manifest renders, and a token Secret it
///     renders may name only such a rendered account. An account a hook renders is refused: helm replaces an existing
///     object of a hook's name.
/// </summary>
public static class WorkloadServiceAccounts
{
    internal const string DefaultAccount = "default";
    private const string AccountKind = "ServiceAccount";
    private const string TokenSecretType = "kubernetes.io/service-account-token";
    private const string TokenAccountAnnotation = "kubernetes.io/service-account.name";
    private static readonly string[] PodAccountKeys = ["serviceAccountName", "serviceAccount"];

    /// <summary>Each use of an account outside the release, by object and account name; empty when none.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string releaseNamespace)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            violations.Add("no rendered release to check the ServiceAccounts of");
            return violations;
        }

        var manifestRoots = Documents(rendered.Manifest, "the rendered manifest", violations);
        var hookRoots = HookDocuments(rendered, violations);
        var renderedAccounts = RenderedAccounts(manifestRoots, releaseNamespace);

        violations.AddRange(hookRoots.SelectMany(Mappings).Where(IsAccountObject)
            .Select(account => $"a hook renders ServiceAccount '{ObjectName(account)}'"));

        foreach (var root in manifestRoots.Concat(hookRoots))
        {
            violations.AddRange(PodViolations(root, renderedAccounts));
            violations.AddRange(TokenSecretViolations(root, renderedAccounts, releaseNamespace));
        }

        return violations;
    }

    internal static HashSet<string> RenderedAccounts(IEnumerable<YamlNode> manifestRoots, string releaseNamespace) =>
        manifestRoots.SelectMany(root => CreatedObjectNames(root, AccountKind, releaseNamespace))
            .ToHashSet(StringComparer.Ordinal);

    internal static bool IsAllowedAccountName(string? accountName, HashSet<string> renderedAccounts) =>
        accountName is null or "" or DefaultAccount || renderedAccounts.Contains(accountName);

    /// <summary>Judges the account keys of every mapping, because a custom resource can carry them outside a pod.</summary>
    private static IEnumerable<string> PodViolations(YamlNode root, HashSet<string> renderedAccounts)
    {
        foreach (var (mapping, owner) in OwnedMappings(root))
        {
            foreach (var accountKey in PodAccountKeys)
            {
                var accountNode = Child(mapping, accountKey);
                if (accountNode is null || IsFieldOfASchema(mapping, accountNode) ||
                    IsAllowedPodAccount(accountNode, renderedAccounts))
                {
                    continue;
                }

                yield return $"a pod of {Shown(owner)} runs as ServiceAccount " +
                             $"{Shown((accountNode as YamlScalarNode)?.Value)}, which its release manifest does not render";
            }
        }
    }

    private static bool IsFieldOfASchema(YamlMappingNode mapping, YamlNode accountNode) =>
        accountNode is not YamlScalarNode && !IsPodSpec(mapping);

    private static bool IsAllowedPodAccount(YamlNode accountNode, HashSet<string> renderedAccounts) =>
        accountNode is YamlScalarNode accountText &&
        (WorkloadAllowList.IsNullScalar(accountText) || IsAllowedAccountName(accountText.Value, renderedAccounts));

    private static IEnumerable<string> TokenSecretViolations(YamlNode root, HashSet<string> renderedAccounts,
        string releaseNamespace)
    {
        foreach (var (tokenSecret, owner) in OwnedMappings(root))
        {
            if (Scalar(tokenSecret, "type") != TokenSecretType)
            {
                continue;
            }

            var metadata = Child(tokenSecret, "metadata") as YamlMappingNode;
            var annotations = metadata is null ? null : Child(metadata, "annotations") as YamlMappingNode;
            var accountName = annotations is null ? null : Scalar(annotations, TokenAccountAnnotation);
            if (accountName is null || !renderedAccounts.Contains(accountName))
            {
                yield return $"{Shown(owner)} holds a token of ServiceAccount {Shown(accountName)}, " +
                             "which its release manifest does not render";
            }
            else if (!IsInNamespace(metadata!, releaseNamespace))
            {
                yield return $"{Shown(owner)} holds a ServiceAccount token outside the release namespace";
            }
        }
    }

    private static bool IsAccountObject(YamlMappingNode mapping) =>
        Scalar(mapping, "kind") == AccountKind && Child(mapping, "metadata") is YamlMappingNode;

    /// <summary>Every mapping with the nearest object around it, which can be the mapping itself.</summary>
    private static IEnumerable<(YamlMappingNode Mapping, YamlMappingNode? Owner)> OwnedMappings(YamlNode node,
        YamlMappingNode? outerOwner = null)
    {
        var owner = outerOwner;
        if (node is YamlMappingNode mapping)
        {
            owner = IsTyped(mapping) ? mapping : outerOwner;
            yield return (mapping, owner);
        }

        foreach (var ownedMapping in ChildNodes(node).SelectMany(child => OwnedMappings(child, owner)))
        {
            yield return ownedMapping;
        }
    }

    private static IEnumerable<YamlNode> ChildNodes(YamlNode node) => node switch
    {
        YamlMappingNode mapping => mapping.Children.Values,
        YamlSequenceNode sequence => sequence.Children,
        _ => [],
    };

    private static string Shown(YamlMappingNode? owner) =>
        owner is null ? "an object without a kind" : $"{Scalar(owner, "kind")}/{ObjectName(owner)}";

    private static string? ObjectName(YamlMappingNode mapping) =>
        Child(mapping, "metadata") is YamlMappingNode metadata ? Scalar(metadata, "name") : null;

    private static string Shown(string? accountName) => accountName is null ? "(no text)" : $"'{accountName}'";
}

/// <summary>A pod or a token Secret of the workload uses a ServiceAccount its release does not render.</summary>
public sealed class WorkloadServiceAccountException(string message) : Exception(message);
