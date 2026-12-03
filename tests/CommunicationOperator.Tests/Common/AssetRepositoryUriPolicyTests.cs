using Meshmakers.Octo.Communication.Operator.Common;

namespace Meshmakers.Octo.Communication.Operator.Tests.Common;

/// <summary>
///     AB#10404: one test row per abuse case of the asset repository URL invariant (https unless the host is
///     cluster-internal). Reference: Ariadne's 21 bypass probes on octo-helm-core #56 (AB#9563 comment 6718198) and the
///     invariant comment on AB#10404. The same rows run against the mesh adapter's policy and chart.
/// </summary>
internal class AssetRepositoryUriPolicyTests
{
    [Test]
    // Plain http to a public host.
    [Arguments("http://public.example.com/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // ".svc" as a label in the middle of a public name.
    [Arguments("http://a.svc.example.com/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // A cluster suffix followed by a port and a public name.
    [Arguments("http://a.svc.cluster.local:80.evil.com/", AssetRepositoryUriVerdict.Malformed)]
    // Backslash in the host (parsers disagree where the host ends), over http and https.
    [Arguments(@"http://svc.ns.svc\evil.com/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments(@"https://assets.example.com\evil/", AssetRepositoryUriVerdict.Malformed)]
    // Two ports.
    [Arguments("http://a.svc:80:80/", AssetRepositoryUriVerdict.Malformed)]
    // Trailing dot, empty label, label starting with '-'.
    [Arguments("http://a.svc./", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("http://asset-repo..svc.cluster.local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://-a.svc/", AssetRepositoryUriVerdict.Malformed)]
    // Percent-encoded dot in the host.
    [Arguments("http://a%2esvc/", AssetRepositoryUriVerdict.Malformed)]
    // ".svc" only in the path.
    [Arguments("http://public.example.com/x.svc", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://public.example.com/.svc.cluster.local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Upper-case label and upper-case scheme.
    [Arguments("http://Asset-Repo.octo.svc.cluster.local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Upper-case cluster suffix, a suffix extended by a public domain, a trailing dot (absolute name).
    [Arguments("http://asset-repo.octo.svc.Cluster.Local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://asset-repo.octo.svc.cluster.local.evil.com/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://asset-repo.octo.svc.cluster.local./", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("HTTP://asset-repo.octo.svc/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("Https://assets.example.com/", AssetRepositoryUriVerdict.Malformed)]
    // One slash only.
    [Arguments("http:/asset-repo.octo.svc/", AssetRepositoryUriVerdict.Malformed)]
    // Blank in the host.
    [Arguments("http://asset repo.octo.svc/", AssetRepositoryUriVerdict.Malformed)]
    // Empty host.
    [Arguments("http://:80/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("https://:443/", AssetRepositoryUriVerdict.Malformed)]
    // IPv6 literal, also for https.
    [Arguments("http://[::1]/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("https://[2001:db8::1]/", AssetRepositoryUriVerdict.Malformed)]
    // Non-numeric port.
    [Arguments("http://asset-repo.octo.svc:abc/", AssetRepositoryUriVerdict.Malformed)]
    // Integer and hex IPv4 literals (resolve to a public address) over http.
    [Arguments("http://3405803783/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://0xcb007107/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://203.0.113.7/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // User info, over http and https.
    [Arguments("http://leakuser:leakpw@asset-repo.octo.svc/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("https://leakuser:leakpw@assets.example.com/", AssetRepositoryUriVerdict.Malformed)]
    // Query and fragment.
    [Arguments("https://assets.example.com/?x=1", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("https://assets.example.com/#f", AssetRepositoryUriVerdict.Malformed)]
    // Trailing newline ('$' would accept it, '\z' does not).
    [Arguments("http://asset-repo.octo.svc/\n", AssetRepositoryUriVerdict.Malformed)]
    // Other schemes and relative values.
    [Arguments("ftp://assets.example.com/", AssetRepositoryUriVerdict.Malformed)]
    [Arguments("asset-repo.octo.svc", AssetRepositoryUriVerdict.Malformed)]
    // Accepted: https to a public host with port and path, the cluster-internal forms over http.
    [Arguments("https://assets.example.com:8443/base/", AssetRepositoryUriVerdict.Accepted)]
    [Arguments("https://203.0.113.7/", AssetRepositoryUriVerdict.Accepted)]
    [Arguments("http://octo-mesh-asset-rep-services.octo.svc.cluster.local/", AssetRepositoryUriVerdict.Accepted)]
    [Arguments("http://asset-repo.octo.svc.cluster.local:8080/base/", AssetRepositoryUriVerdict.Accepted)]
    // A StatefulSet pod behind a headless Service: more labels before .svc.cluster.local.
    [Arguments("http://web-0.web.octo.svc.cluster.local/", AssetRepositoryUriVerdict.Accepted)]
    // https to a bare name: TLS verifies the host, so the token does not leave in clear text.
    [Arguments("https://asset-repo/", AssetRepositoryUriVerdict.Accepted)]
    // Abuse case 1: a bare service name resolves through the DNS search domains (node resolv.conf) and can
    // reach an off-cluster host such as asset-repo.corp.example.com - refused over plain http.
    [Arguments("http://asset-repo:8080/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://asset-repo", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Abuse case 2: a short *.svc name has fewer than ndots dots and goes through the search list as well.
    [Arguments("http://octo-mesh-asset-rep-services.octo.svc/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://asset-repo.octo.svc:8080/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Abuse case 3: no namespace label before .svc.cluster.local.
    [Arguments("http://asset-repo.svc.cluster.local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    [Arguments("http://svc.cluster.local/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Another cluster domain needs https.
    [Arguments("http://asset-repo.octo.svc.k8s.example/", AssetRepositoryUriVerdict.PlainHttpToPublicHost)]
    // Not set.
    [Arguments("", AssetRepositoryUriVerdict.NotSet)]
    [Arguments("   ", AssetRepositoryUriVerdict.NotSet)]
    public async Task Evaluate_AbuseCase(string value, AssetRepositoryUriVerdict expected)
    {
        await Assert.That(AssetRepositoryUriPolicy.Evaluate(value)).IsEqualTo(expected);
    }

    [Test]
    public async Task Evaluate_Null_IsNotSet()
    {
        await Assert.That(AssetRepositoryUriPolicy.Evaluate(null)).IsEqualTo(AssetRepositoryUriVerdict.NotSet);
    }

    [Test]
    public async Task ReasonOf_NamesNoValue_AndOnlyRefusedVerdictsHaveOne()
    {
        await Assert.That(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.NotSet)).IsNull();
        await Assert.That(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.Accepted)).IsNull();
        await Assert.That(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.Malformed))
            .IsEqualTo(AssetRepositoryUriPolicy.MalformedReason);
        await Assert.That(AssetRepositoryUriPolicy.ReasonOf(AssetRepositoryUriVerdict.PlainHttpToPublicHost))
            .IsEqualTo(AssetRepositoryUriPolicy.PlainHttpReason);
    }
}
