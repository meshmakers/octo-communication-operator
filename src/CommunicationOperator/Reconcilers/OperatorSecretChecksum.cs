using System.Security.Cryptography;
using System.Text;
using k8s.Models;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The checksum of a release's secret values that a chart may put on its pod template (<c>checksum/secrets</c>), so
///     the pod restarts when a secret value changes. It is an HMAC-SHA256 keyed with a random salt the operator keeps
///     in an annotation of the release's operator Secret, never a plain hash: a pod annotation is readable by everyone
///     who may read the pod, and a plain hash of a short secret can be guessed offline. The salt is reused while the
///     operator Secret of the workload exists, so a redeploy with unchanged values keeps the checksum (no restart).
/// </summary>
internal static class OperatorSecretChecksum
{
    /// <summary>Annotation of the operator Secret that holds the salt (base64, 32 random bytes).</summary>
    public const string SaltAnnotation = "octo-mesh.meshmakers.io/secrets-checksum-salt";

    /// <summary>Helm value the operator sets (with <c>--set</c>) to the checksum when the deploy has secret values.</summary>
    public const string ValuePath = "octoSecretsChecksum";

    private const int SaltBytes = 32;

    /// <summary>A new random salt.</summary>
    public static string NewSalt() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(SaltBytes));

    /// <summary>
    ///     The salt of an operator Secret of the workload, or null when it has none or is not the workload's
    ///     (<paramref name="owner" />). A salt of another length is not reused.
    /// </summary>
    public static string? SaltOf(V1Secret? secret, OperatorSecretOwner owner)
    {
        if (secret is null || !owner.Owns(secret.Metadata) ||
            secret.Metadata.Annotations is null ||
            !secret.Metadata.Annotations.TryGetValue(SaltAnnotation, out var salt))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(salt).Length == SaltBytes ? salt : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    ///     HMAC-SHA256 (lower-case hex) of the secret entries, keyed with <paramref name="salt" />. The entries are
    ///     ordered by path and length-prefixed, so neither their order nor a value that contains a separator changes
    ///     the result for the same set of values.
    /// </summary>
    public static string Compute(string salt, IEnumerable<ValueOverrideDto> secretEntries)
    {
        var key = Convert.FromBase64String(salt);
        using var hmac = new HMACSHA256(key);
        using var buffer = new MemoryStream();
        foreach (var entry in secretEntries.OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            Append(buffer, entry.Path);
            Append(buffer, entry.Value ?? string.Empty);
        }

        return Convert.ToHexString(hmac.ComputeHash(buffer.ToArray())).ToLowerInvariant();
    }

    private static void Append(Stream buffer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Span<byte> length = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length);
        buffer.Write(length);
        buffer.Write(bytes);
    }
}
