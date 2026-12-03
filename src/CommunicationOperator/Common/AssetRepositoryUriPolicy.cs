using System.Text.RegularExpressions;

namespace Meshmakers.Octo.Communication.Operator.Common;

/// <summary>Outcome of <see cref="AssetRepositoryUriPolicy.Evaluate" />.</summary>
public enum AssetRepositoryUriVerdict
{
    /// <summary>Null, empty or blank: nothing is projected, <c>DeployPipeline@1</c> keeps the REST call.</summary>
    NotSet,

    /// <summary>The value holds the invariant and may be projected.</summary>
    Accepted,

    /// <summary>
    ///     Not an absolute lower-case http(s) URL whose authority is a host of <c>[A-Za-z0-9.-]</c> with an optional
    ///     numeric port and no user info, query, fragment or blank.
    /// </summary>
    Malformed,

    /// <summary>Plain <c>http</c> to a host that is not cluster-internal.</summary>
    PlainHttpToPublicHost,
}

/// <summary>
///     The rule for the asset repository URL the adapters send their service-account token to (AB#9563, AB#10404). It
///     is the same rule as the operator chart of octo-helm-core (#56, <c>deployment.yaml</c>) and the mesh adapter chart:
///     <list type="bullet">
///         <item>
///             an absolute URL with the lower-case scheme <c>http</c> or <c>https</c>; the authority is a host name or
///             IPv4 of <c>[A-Za-z0-9.-]</c> (starting and ending with a letter or digit) plus an optional numeric port, so
///             user info, a backslash, a blank, an empty host and an IPv6 literal fail; no query or fragment;
///         </item>
///         <item>
///             <c>http</c> only to a cluster-internal host of the form
///             <c>&lt;service&gt;.&lt;namespace&gt;(.&lt;label&gt;)*.svc.cluster.local</c>, lower-case DNS labels, the first one
///             starting with a letter (so integer or hex IPv4 literals such as <c>3405803783</c> fail). A bare service name
///             and a short <c>*.svc</c> name are refused: they go through the DNS search domains and can
///             resolve off-cluster.
///             Residual risk the URL cannot close: every name with fewer than <c>ndots</c> (5) dots,
///             <c>&lt;service&gt;.&lt;namespace&gt;.svc.cluster.local</c> included, is first tried with the search
///             domains of the pod and the node, also for an existing Service, so a search domain with a wildcard
///             record can answer before the cluster DNS; an ExternalName Service under that name points at an
///             external host. Prefer https; a cluster domain other than <c>cluster.local</c> needs https.
///         </item>
///     </list>
///     The regular expressions are matched case-sensitively and anchored with <c>\A</c>/<c>\z</c> (<c>$</c> would accept a
///     trailing newline). Callers never log or return the value itself: it may carry user info.
/// </summary>
public static partial class AssetRepositoryUriPolicy
{
    /// <summary>Reason text for <see cref="AssetRepositoryUriVerdict.Malformed" />; never contains the value.</summary>
    public const string MalformedReason =
        "it must be an absolute http(s) URL whose host has only letters, digits, '.' and '-' with an optional numeric port, without user info, query, fragment or blanks";

    /// <summary>Reason text for <see cref="AssetRepositoryUriVerdict.PlainHttpToPublicHost" />; never contains the value.</summary>
    public const string PlainHttpReason =
        "it must use https unless the host is cluster-internal (<service>.<namespace>.svc.cluster.local), because the adapters send their service-account token there";

    [GeneratedRegex(@"\Ahttps?://[A-Za-z0-9]([-A-Za-z0-9.]*[A-Za-z0-9])?(:[0-9]{1,5})?(/[^\s?#]*)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedUrl();

    [GeneratedRegex(@"\A[a-z]([-a-z0-9]*[a-z0-9])?(\.[a-z0-9]([-a-z0-9]*[a-z0-9])?)+\.svc\.cluster\.local\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ClusterInternalHost();

    /// <summary>Evaluates <paramref name="value" /> as it is (the caller decides whether to trim it first).</summary>
    public static AssetRepositoryUriVerdict Evaluate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return AssetRepositoryUriVerdict.NotSet;
        }

        if (!WellFormedUrl().IsMatch(value))
        {
            return AssetRepositoryUriVerdict.Malformed;
        }

        if (!value.StartsWith("http://", StringComparison.Ordinal))
        {
            return AssetRepositoryUriVerdict.Accepted;
        }

        // The well-formed match guarantees "http://<host>[:<port>][/<path>]" with a host free of ':' and '/'.
        var authority = value["http://".Length..];
        var slash = authority.IndexOf('/', StringComparison.Ordinal);
        if (slash >= 0)
        {
            authority = authority[..slash];
        }

        var colon = authority.IndexOf(':', StringComparison.Ordinal);
        var host = colon >= 0 ? authority[..colon] : authority;
        return ClusterInternalHost().IsMatch(host)
            ? AssetRepositoryUriVerdict.Accepted
            : AssetRepositoryUriVerdict.PlainHttpToPublicHost;
    }

    /// <summary>The reason text of a refused verdict, or <c>null</c> for <see cref="AssetRepositoryUriVerdict.NotSet" /> and <see cref="AssetRepositoryUriVerdict.Accepted" />.</summary>
    public static string? ReasonOf(AssetRepositoryUriVerdict verdict) => verdict switch
    {
        AssetRepositoryUriVerdict.Malformed => MalformedReason,
        AssetRepositoryUriVerdict.PlainHttpToPublicHost => PlainHttpReason,
        _ => null,
    };
}
