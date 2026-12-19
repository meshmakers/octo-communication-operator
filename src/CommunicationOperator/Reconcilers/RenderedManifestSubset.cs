using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The forms of YAML that go-yaml (helm, Kubernetes) and YAMLDotNet read as the same tree. Accepted are only:
///     <list type="bullet">
///         <item>mappings and sequences in block style, <c>{}</c> and <c>[]</c>;</item>
///         <item>sequences of quoted texts on one line (<c>["a", 'b']</c>);</item>
///         <item>quoted keys and values, literal block texts (<c>|</c> with an optional indent and <c>-</c> or <c>+</c>);</item>
///         <item>plain keys and values that start with no YAML indicator, plain values also with <c>-</c> or <c>:</c>
///         directly before a word;</item>
///         <item>comments.</item>
///     </list>
///     The parser events are read one by one, and every character between two of them has to be explained by the block
///     structure or a comment. No tree is built: loading one recurses per level and could end the operator process.
/// </summary>
internal sealed class RenderedManifestSubset
{
    private const int MaximumKeyLength = 256;
    private const string QuotedText = """(?:"(?:[^"\\\n]|\\[^\n])*"|'(?:[^'\n]|'')*')""";

    private static readonly Regex QuotedTextList =
        new($@"\G\[(?:\]| *{QuotedText}(?: *, *{QuotedText})* *\])", RegexOptions.CultureInvariant);

    private static readonly Regex DoubleQuotedText = new(
        @"^""(?:[^""\\\t]|\\(?:[0abtnvfre ""\\N_LP\n]|x[0-9A-Fa-f]{2}|u[0-9A-Fa-f]{4}|U[0-9A-Fa-f]{8}))*""\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex SingleQuotedText = new(@"^'(?:[^'\t]|'')*'\z", RegexOptions.CultureInvariant);
    private static readonly Regex BlankLine = new(@"\n *\n", RegexOptions.CultureInvariant);

    private static readonly Regex LiteralTextHeader =
        new(@"\G\|(?:[1-9]?[-+]?|[-+][1-9])(?:\n|\z)(?!(?: *\n)* *\t)", RegexOptions.CultureInvariant);

    private const string DocumentMarker = @"(?!---|\.\.\.)";
    private const string NoIndicator = @"[^-?:,\[\]{}#&*!|>'""%@`\s]";

    private static readonly Regex PlainKeyStart = new($"^{DocumentMarker}{NoIndicator}", RegexOptions.CultureInvariant);

    private static readonly Regex PlainValueStart =
        new($"^{DocumentMarker}(?:{NoIndicator}|-[A-Za-z0-9./_-]|:[A-Za-z0-9])", RegexOptions.CultureInvariant);

    private static readonly Regex PlainContinuationStart =
        new($"^{DocumentMarker}[^?#]", RegexOptions.CultureInvariant);

    private static readonly Regex BooleanWord =
        new("^(?:y|n|yes|no|on|off|true|false)\\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NullOrMergeWord =
        new("^(?:~|null|<<)\\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex NumberWord = new(
        @"^(?:\+?(?:0[xob][0-9a-f_]*|[0-9._]+(?:e[-+]?[0-9_]*)?|\.inf)|\.nan)\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly string _text;
    private readonly IParser _parser;
    private readonly Stack<Collection> _openCollections = new();
    private int _position;
    private int _nodeCount;
    private int _documentCount;

    /// <summary>The place of a refused form, as a character index, and its name; never anything of the text.</summary>
    internal sealed record Refusal(int Index, string Form);

    private sealed class Collection(bool isMapping)
    {
        public bool IsMapping { get; } = isMapping;
        public bool IsKeyNext { get; set; } = isMapping;
    }

    private RenderedManifestSubset(string text)
    {
        _text = text;
        _parser = new Parser(new StringReader(text));
    }

    /// <summary>
    ///     The first form of <paramref name="text" />, whose lines end with LF, that is outside the subset; none when the
    ///     text can be loaded. Throws a <see cref="YamlException" /> on a syntax error.
    /// </summary>
    public static Refusal? FirstRefusal(string text) => new RenderedManifestSubset(text).Walk();

    private Refusal? Walk()
    {
        while (_parser.MoveNext())
        {
            var refusal = Judge(_parser.Current!);
            if (refusal is not null)
            {
                return refusal;
            }
        }

        return ReadStructure(_text.Length);
    }

    private Refusal? Judge(ParsingEvent parsingEvent)
    {
        var index = (int)parsingEvent.Start.Index;
        switch (parsingEvent)
        {
            case DocumentStart documentStart:
                if (++_documentCount > 1)
                {
                    return new Refusal(index, "a second document without a --- line before it");
                }

                return documentStart.IsImplicit ? null : new Refusal(index, "a directive");
            case DocumentEnd { IsImplicit: false }:
                return new Refusal(index, "a ... line");
            case AnchorAlias:
                return new Refusal(index, "an anchor or alias");
            case NodeEvent node:
                return JudgeNode(node, index);
            case MappingEnd or SequenceEnd:
                _openCollections.Pop();
                return null;
            default:
                return null;
        }
    }

    private Refusal? JudgeNode(NodeEvent node, int index)
    {
        if (!node.Anchor.IsEmpty)
        {
            return new Refusal(index, "an anchor or alias");
        }

        if (!node.Tag.IsEmpty)
        {
            return new Refusal(index, "a tag");
        }

        if (++_nodeCount > WorkloadAllowList.MaxNodes || _openCollections.Count > WorkloadAllowList.MaxDepth)
        {
            return new Refusal(index, "a document with too many levels or nodes");
        }

        var isKey = false;
        if (_openCollections.TryPeek(out var parent) && parent.IsMapping)
        {
            isKey = parent.IsKeyNext;
            parent.IsKeyNext = !isKey;
            if (!isKey && ReadColon() is { } missingColon)
            {
                return missingColon;
            }
        }

        if (isKey && node is not Scalar)
        {
            return new Refusal(index, "a key that is no text");
        }

        return node switch
        {
            MappingStart { Style: MappingStyle.Flow } => JudgeFlowMapping(index),
            SequenceStart { Style: SequenceStyle.Flow } => JudgeFlowSequence(index),
            MappingStart => Open(isMapping: true),
            SequenceStart => Open(isMapping: false),
            Scalar scalar => JudgeScalar(scalar, index, isKey),
            _ => new Refusal(index, "an unknown form")
        };
    }

    private Refusal? Open(bool isMapping)
    {
        _openCollections.Push(new Collection(isMapping));
        return null;
    }

    private Refusal? JudgeFlowMapping(int index)
    {
        const string emptyMapping = "{}";
        if (string.CompareOrdinal(_text, index, emptyMapping, 0, emptyMapping.Length) != 0)
        {
            return new Refusal(index, "a flow mapping with entries");
        }

        var refusal = ReadStructure(index);
        _parser.MoveNext();
        _position = index + emptyMapping.Length;
        return refusal;
    }

    private Refusal? JudgeFlowSequence(int index)
    {
        var refusedSequence = new Refusal(index, "a flow sequence of anything but quoted texts on one line");
        var quotedTexts = QuotedTextList.Match(_text, index);
        if (!quotedTexts.Success)
        {
            return refusedSequence;
        }

        var refusal = ReadStructure(index);
        while (refusal is null && _parser.MoveNext() && _parser.Current is not SequenceEnd)
        {
            refusal = _parser.Current is Scalar item && ++_nodeCount <= WorkloadAllowList.MaxNodes
                ? JudgeQuotedText(item, (int)item.Start.Index)
                : refusedSequence;
        }

        _position = index + quotedTexts.Length;
        var endsAtTheSamePlace = refusal is not null || _parser.Current!.Start.Index == _position - 1;
        return endsAtTheSamePlace ? refusal : refusedSequence;
    }

    private Refusal? JudgeScalar(Scalar scalar, int index, bool isKey)
    {
        var isEmptyPlace = scalar.Style == ScalarStyle.Plain && scalar.Value.Length == 0;
        if (isEmptyPlace)
        {
            return isKey ? new Refusal(index, "an empty key") : null;
        }

        var endIndex = (int)scalar.End.Index;
        if (isKey && endIndex - index > MaximumKeyLength)
        {
            return new Refusal(index, $"a key longer than {MaximumKeyLength} characters");
        }

        var refusal = ReadStructure(index) ?? scalar.Style switch
        {
            ScalarStyle.Plain when isKey => JudgePlainKey(RawText(scalar), index),
            ScalarStyle.Plain => JudgePlainValue(scalar, index),
            ScalarStyle.Literal => LiteralTextHeader.IsMatch(_text, index)
                ? null
                : new Refusal(index, "a literal block text with more than | on its first line or a tab before its first word"),
            ScalarStyle.Folded => new Refusal(index, "a folded block text"),
            _ => JudgeQuotedText(scalar, index)
        };
        _position = endIndex;
        return refusal;
    }

    private static Refusal? JudgePlainKey(string key, int index)
    {
        if (!PlainKeyStart.IsMatch(key) || HoldsTabOrIndicator(key) || key.Contains('\n'))
        {
            return new Refusal(index, "an unquoted key with an indicator, a tab or a line break");
        }

        return BooleanWord.IsMatch(key) || NullOrMergeWord.IsMatch(key) || IsNumber(key)
            ? new Refusal(index, "an unquoted key that is a boolean, a number, null or a merge key")
            : null;
    }

    // go-yaml removes every "_" before it reads a number.
    private static bool IsNumber(string key) =>
        NumberWord.IsMatch(key) || NumberWord.IsMatch(key.Replace("_", string.Empty));

    private Refusal? JudgePlainValue(Scalar scalar, int index)
    {
        var lines = RawText(scalar).Split('\n').Select(line => line.Trim(' ')).ToList();
        if (!PlainValueStart.IsMatch(lines[0]))
        {
            return new Refusal(index, "an unquoted text that starts with an indicator");
        }

        if (BooleanWord.IsMatch(scalar.Value) && scalar.Value is not ("true" or "false"))
        {
            return new Refusal(index, "a boolean not written as true or false");
        }

        var isReadableOnEveryLine = lines.Skip(1).All(line => PlainContinuationStart.IsMatch(line)) &&
                                    !HoldsTabOrIndicator(scalar.Value) &&
                                    scalar.Value == string.Join(' ', lines);
        return isReadableOnEveryLine
            ? null
            : new Refusal(index, "an unquoted text with a tab, an empty line or an indicator inside");
    }

    private static bool HoldsTabOrIndicator(string plainText) =>
        plainText.Contains('\t') || plainText.Contains(": ") || plainText.Contains(" #") || plainText.EndsWith(':');

    private Refusal? JudgeQuotedText(Scalar scalar, int index)
    {
        var rawText = RawText(scalar);
        var isReadable = scalar.Style switch
        {
            ScalarStyle.DoubleQuoted => DoubleQuotedText.IsMatch(rawText),
            ScalarStyle.SingleQuoted => SingleQuotedText.IsMatch(rawText),
            _ => false
        };
        return isReadable && !BlankLine.IsMatch(rawText)
            ? null
            : new Refusal(index, "a quoted text with a tab, an empty line or an unknown escape");
    }

    private string RawText(Scalar scalar) => _text[(int)scalar.Start.Index..(int)scalar.End.Index];

    private Refusal? ReadColon()
    {
        var isColon = _position < _text.Length && _text[_position] == ':' && IsBlankOrEnd(_position + 1);
        if (!isColon)
        {
            return new Refusal(_position, "a key without a colon directly behind it");
        }

        _position++;
        return null;
    }

    /// <summary>Reads up to <paramref name="endIndex" />: blanks, line ends, comments and the dashes of a sequence.</summary>
    private Refusal? ReadStructure(int endIndex)
    {
        for (; _position < endIndex; _position++)
        {
            var isBehindBlank = _position == 0 || IsBlankOrEnd(_position - 1);
            switch (_text[_position])
            {
                case ' ' or '\n':
                case '-' when isBehindBlank && IsBlankOrEnd(_position + 1):
                    continue;
                case '#' when isBehindBlank:
                    var lineEnd = _text.IndexOf('\n', _position);
                    _position = lineEnd < 0 ? endIndex - 1 : lineEnd;
                    continue;
                case '?':
                    return new Refusal(_position, "an explicit key");
                case '\t':
                    return new Refusal(_position, "a tab outside of a text");
                default:
                    return new Refusal(_position, "text that belongs to no key, value or comment");
            }
        }

        return null;
    }

    private bool IsBlankOrEnd(int index) => index >= _text.Length || _text[index] is ' ' or '\n';
}
