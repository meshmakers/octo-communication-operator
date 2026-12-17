using System.Text;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Reads rendered helm output into the documents Kubernetes decodes. Kubernetes splits the text only at lines that
///     begin with <c>---</c>, where a line ends with LF or CRLF, and decodes the first YAML document between two such
///     lines; YAMLDotNet also starts a document after <c>...</c> and after other line breaks. So the text is split the
///     same way here, each part is parsed alone, and text the two could take differently is refused as a whole.
/// </summary>
internal static class RenderedManifestDocuments
{
    private const string Separator = "---";
    private const char ByteOrderMark = '\uFEFF';
    private const char FirstNonCharacter = '\uFFFE';

    /// <summary>The document roots, or none and the <see cref="Problem" /> that makes the text unreadable.</summary>
    internal sealed record Result(IReadOnlyList<YamlNode> Roots, string? Problem);

    public static Result Read(string? manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return new Result([], null);
        }

        if (HoldsAmbiguousCharacter(manifest))
        {
            return Unreadable("it holds a control character, a byte order mark or a line break other than LF and CRLF");
        }

        if (!TrySplit(manifest, out var parts))
        {
            return Unreadable("a line that begins with --- holds more than a comment");
        }

        var roots = new List<YamlNode>();
        foreach (var part in parts)
        {
            var stream = new YamlStream();
            try
            {
                stream.Load(new StringReader(part));
            }
            catch (Exception)
            {
                return Unreadable("a document has a syntax error or a repeated key");
            }

            if (stream.Documents.Count > 1)
            {
                return Unreadable("more than one document stands between two --- lines");
            }

            roots.AddRange(stream.Documents.Select(document => document.RootNode));
        }

        return new Result(roots, null);
    }

    /// <summary>
    ///     The objects Kubernetes creates from a document: any object with an <c>items</c> list, whatever its kind, stands
    ///     for its items. Only for a root <see cref="WorkloadAllowList.IsPlainTree(YamlNode)" /> accepts.
    /// </summary>
    public static IEnumerable<YamlMappingNode> CreatedObjects(YamlNode root)
    {
        if (root is not YamlMappingNode mapping)
        {
            return [];
        }

        var items = mapping.Children
            .Where(entry => entry.Key is YamlScalarNode { Value: "items" })
            .Select(entry => entry.Value)
            .OfType<YamlSequenceNode>()
            .FirstOrDefault();
        return items is null ? [mapping] : items.Children.SelectMany(CreatedObjects);
    }

    private static Result Unreadable(string reason) => new([], $"cannot be read as YAML: {reason}");

    private static bool HoldsAmbiguousCharacter(string manifest)
    {
        for (var index = 0; index < manifest.Length; index++)
        {
            var character = manifest[index];
            var isLineFeedNext = index + 1 < manifest.Length && manifest[index + 1] == '\n';
            var isPlain = character switch
            {
                '\t' or '\n' => true,
                '\r' => isLineFeedNext,
                '\u2028' or '\u2029' or ByteOrderMark or >= FirstNonCharacter => false,
                _ => !char.IsControl(character)
            };
            if (!isPlain)
            {
                return true;
            }
        }

        return false;
    }

    private static bool TrySplit(string manifest, out List<string> parts)
    {
        parts = [];
        var currentPart = new StringBuilder();
        foreach (var line in manifest.Split('\n'))
        {
            if (!line.StartsWith(Separator, StringComparison.Ordinal))
            {
                currentPart.Append(line).Append('\n');
                continue;
            }

            var textBehindSeparator = line[Separator.Length..].Trim();
            if (textBehindSeparator.Length > 0 && textBehindSeparator[0] != '#')
            {
                return false;
            }

            parts.Add(currentPart.ToString());
            currentPart.Clear();
        }

        parts.Add(currentPart.ToString());
        return true;
    }
}
