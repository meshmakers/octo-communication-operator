using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The one key lookup of every check of a rendered manifest: by the text of the key, as Kubernetes matches it, and not
///     by <see cref="YamlScalarNode" /> equality, which includes the tag. Only for a mapping of a document
///     <see cref="WorkloadAllowList.IsPlainTree(YamlNode)" /> accepts, where no key is tagged or repeated.
/// </summary>
internal static class RenderedManifestKeys
{
    public static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(entry => entry.Key is YamlScalarNode { Value: var keyText } && keyText == key)
            .Value;

    public static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}
