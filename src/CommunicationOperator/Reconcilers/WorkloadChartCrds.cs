using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.WorkloadSecretReferences;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Helm creates every object of a chart's <c>crds/</c> files, whatever its kind, outside the manifest and the hooks.
///     A chart whose <c>crds/</c> are installed may therefore hold only CustomResourceDefinitions there.
/// </summary>
public static class WorkloadChartCrds
{
    private const string DefinitionKind = "CustomResourceDefinition";
    private const string DefinitionGroup = "apiextensions.k8s.io/";
    private const string DocumentSeparator = "---";

    /// <summary>Each object in the text of <c>helm show crds</c> that is no CustomResourceDefinition; empty when none.</summary>
    public static IReadOnlyList<string> Violations(string crdFiles)
    {
        var violations = new List<string>();
        if (crdFiles.Split('\n', '\r').Any(IsAmbiguousSeparator))
        {
            violations.Add("the crds/ files hold a document separator with text behind it");
        }

        violations.AddRange(Documents(crdFiles, "the crds/ files", violations)
            .Where(document => !IsEmptyDocument(document) && !IsDefinition(document))
            .Select(document => $"the crds/ files hold {Shown(document)}, which is no {DefinitionKind}"));
        return violations;
    }

    /// <summary>Kubernetes starts a new document at such a line, YAML reads its text as content.</summary>
    private static bool IsAmbiguousSeparator(string line)
    {
        if (!line.StartsWith(DocumentSeparator, StringComparison.Ordinal))
        {
            return false;
        }

        var textBehindSeparator = line[DocumentSeparator.Length..];
        var isSeparated = textBehindSeparator.Length == 0 || char.IsWhiteSpace(textBehindSeparator[0]);
        var isEmptyOrComment = textBehindSeparator.Trim() is "" or ['#', ..];
        return !(isSeparated && isEmptyOrComment);
    }

    private static bool IsEmptyDocument(YamlNode document) =>
        document is YamlScalarNode text && (string.IsNullOrEmpty(text.Value) || WorkloadAllowList.IsNullScalar(text));

    private static bool IsDefinition(YamlNode document) =>
        document is YamlMappingNode mapping &&
        Scalar(mapping, "kind") == DefinitionKind &&
        Scalar(mapping, "apiVersion")?.StartsWith(DefinitionGroup, StringComparison.Ordinal) == true &&
        Child(mapping, "items") is null;

    private static string Shown(YamlNode document) =>
        document is YamlMappingNode mapping && Scalar(mapping, "kind") is { Length: > 0 } kind
            ? $"an object of kind '{kind}'"
            : "an object without a kind";
}

/// <summary>The <c>crds/</c> files of the chart hold an object that is no CustomResourceDefinition.</summary>
public sealed class WorkloadChartCrdsException(string message) : Exception(message);
