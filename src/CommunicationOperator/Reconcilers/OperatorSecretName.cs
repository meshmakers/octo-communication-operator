using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Names of the Secret the operator writes for a release: the fixed <c>{release}-octo-secrets</c>, or one no
///     earlier pod or revision can name, <c>{release}-cs{128-bit random}-octo-secrets</c>. The random part is never
///     logged above Debug nor sent to the controller; <see cref="Redact" /> removes it from any text.
/// </summary>
internal static partial class OperatorSecretName
{
    private const string Suffix = "-octo-secrets";
    private const string RandomPartMarker = "cs";
    private const int RandomByteCount = 16;

    public static string Fixed(string release) => release + Suffix;

    public static string NewRandom(string release)
    {
        var randomPart = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(RandomByteCount));
        return $"{release}-{RandomPartMarker}{randomPart}{Suffix}";
    }

    /// <summary>Whether <paramref name="secretName" /> is a random name of exactly this release.</summary>
    public static bool IsRandomOf(string release, string secretName) =>
        secretName.StartsWith(release + "-", StringComparison.Ordinal) &&
        RandomTail().IsMatch(secretName[release.Length..]);

    /// <summary>Removes the random part of every operator Secret name, also of one that a cut text ends in.</summary>
    public static string Redact(string text) => RandomPart().Replace(text, "-***");

    public static string? RedactOptional(string? text) => text is null ? null : Redact(text);

    [GeneratedRegex(@"^-cs[0-9a-f]{32}-octo-secrets\z", RegexOptions.CultureInvariant)]
    private static partial Regex RandomTail();

    [GeneratedRegex("-cs[0-9a-f]{8,32}", RegexOptions.CultureInvariant)]
    private static partial Regex RandomPart();
}

/// <summary>
///     A call on an operator Secret failed. Carries the redacted reason only, and no inner exception, because the text
///     of a Kubernetes error names the Secret and ends in logs and the workload status.
/// </summary>
public sealed class OperatorSecretException(string message) : Exception(message);
