using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The walks over a rendered document the checks share. Only for a document
///     <see cref="WorkloadAllowList.IsPlainTree(YamlNode)" /> accepts, which bounds its depth.
/// </summary>
internal static class RenderedManifestTrees
{
    private static readonly string[] YamlNullTexts = ["~", "null", "Null", "NULL"];

    /// <summary>The node and every mapping below it.</summary>
    public static IEnumerable<YamlMappingNode> Mappings(YamlNode node)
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

    /// <summary>True when a list item leaves out its apiVersion or kind: Kubernetes takes them from the list.</summary>
    public static bool HasUntypedListItem(YamlNode node)
    {
        if (node is not YamlMappingNode objectMapping || Child(objectMapping, "items") is not YamlSequenceNode items)
        {
            return false;
        }

        return items.Children.Any(item => !IsTyped(item) || HasUntypedListItem(item));
    }

    private static bool IsTyped(YamlNode node) =>
        node is YamlMappingNode mapping && HasText(mapping, "apiVersion") && HasText(mapping, "kind");

    private static bool HasText(YamlMappingNode mapping, string key) =>
        Scalar(mapping, key) is { } text && !string.IsNullOrWhiteSpace(text) && !YamlNullTexts.Contains(text);
}
