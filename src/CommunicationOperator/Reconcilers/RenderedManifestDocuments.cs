using Meshmakers.Octo.Communication.Operator.Helm;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Reads rendered helm output into the documents Kubernetes decodes. Kubernetes splits the text only at lines that
///     begin with <c>---</c>, where a line ends with LF or CRLF, and decodes the first YAML document between two such
///     lines; YAMLDotNet also starts a document after <c>...</c> and after other line breaks. So the text is split the
///     same way here, each part is parsed alone, and text the two could take differently is refused as a whole. Inside a
///     part only the forms of <see cref="RenderedManifestSubset" /> are read.
/// </summary>
internal static class RenderedManifestDocuments
{
    private const string SeparatorStart = "---";

    // Kubernetes keeps the first such line as text of the document, where "---#" or "---" with another blank is a key.
    private static readonly Regex SeparatorLine = new(@"^---(?:[ \t]+#.*|[ \t]*)\z", RegexOptions.CultureInvariant);

    private const char ByteOrderMark = '\uFEFF';
    private const char FirstNonCharacter = '\uFFFE';

    /// <summary>The lines between two separators and the number of the first one in the whole text.</summary>
    private sealed record Part(string Text, int FirstLineNumber);

    /// <summary>The document roots, or none and the <see cref="Problem" /> that makes the text unreadable.</summary>
    internal sealed record Result(IReadOnlyList<YamlNode> Roots, string? Problem);

    /// <summary>Why the manifest or a hook that is deployed cannot be read; empty when every one can.</summary>
    public static IReadOnlyList<string> Problems(HelmRenderedRelease rendered) =>
        new[] { ("the rendered manifest", rendered.Manifest) }
            .Concat(rendered.DeployedHooks.Select(hook => ($"hook {hook.Path}", hook.Manifest)))
            .Select(output => (output.Item1, Read(output.Item2).Problem))
            .Where(output => output.Problem is not null)
            .Select(output => $"{output.Item1} {output.Problem}")
            .ToList();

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

        if (!TrySplit(manifest.Replace("\r\n", "\n"), out var parts))
        {
            return Unreadable("a line that begins with --- is no separator (only spaces or tabs may follow, then a comment)");
        }

        var roots = new List<YamlNode>();
        var documentNumber = 0;
        foreach (var part in parts.Where(part => !string.IsNullOrWhiteSpace(part.Text)))
        {
            documentNumber++;
            var stream = new YamlStream();
            try
            {
                var refusal = RenderedManifestSubset.FirstRefusal(part.Text);
                if (refusal is not null)
                {
                    var linesBefore = part.Text.AsSpan(0, refusal.Index).Count('\n');
                    return UnreadableAt(documentNumber, part.FirstLineNumber + linesBefore, refusal.Form);
                }

                stream.Load(new StringReader(part.Text));
            }
            catch (YamlException exception)
            {
                var lineInPart = Math.Max(1, (int)exception.Start.Line);
                return UnreadableAt(documentNumber, part.FirstLineNumber + lineInPart - 1, "a syntax error or a repeated key");
            }
            catch (Exception)
            {
                return UnreadableAt(documentNumber, part.FirstLineNumber, "a document the YAML library cannot load");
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

        return RenderedManifestKeys.Child(mapping, "items") is YamlSequenceNode items
            ? items.Children.SelectMany(CreatedObjects)
            : [mapping];
    }

    private static Result Unreadable(string reason) => new([], $"cannot be read as YAML: {reason}");

    private static Result UnreadableAt(int documentNumber, int lineNumber, string form) =>
        Unreadable($"document {documentNumber}, line {lineNumber}: {form}");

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

    /// <summary>Kubernetes reads line by line and ends every line with LF, also a last one that had no line end.</summary>
    private static bool TrySplit(string manifest, out List<Part> parts)
    {
        parts = [];
        var lines = manifest.Split('\n').ToList();
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        var firstLineIndex = 0;
        for (var lineIndex = 0; lineIndex < lines.Count; lineIndex++)
        {
            if (!lines[lineIndex].StartsWith(SeparatorStart, StringComparison.Ordinal))
            {
                continue;
            }

            if (!SeparatorLine.IsMatch(lines[lineIndex]))
            {
                return false;
            }

            parts.Add(PartOf(lines, firstLineIndex, lineIndex));
            firstLineIndex = lineIndex + 1;
        }

        parts.Add(PartOf(lines, firstLineIndex, lines.Count));
        return true;
    }

    private static Part PartOf(List<string> lines, int firstLineIndex, int endLineIndex)
    {
        var partLines = lines.GetRange(firstLineIndex, endLineIndex - firstLineIndex).Select(line => line + "\n");
        return new Part(string.Concat(partLines), firstLineIndex + 1);
    }
}

/// <summary>The rendered output of a chart cannot be read the way Kubernetes reads it.</summary>
public sealed class RenderedOutputUnreadableException(string message) : Exception(message);
