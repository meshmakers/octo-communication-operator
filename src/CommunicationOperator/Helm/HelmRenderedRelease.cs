namespace Meshmakers.Octo.Communication.Operator.Helm;

/// <summary>
/// What a <c>helm upgrade --install --dry-run=server -o json</c> says helm would apply (AB#10274 piece C): the chart
/// version it rendered, the release manifest and every hook. The manifest may hold rendered Secrets, so it is only
/// parsed, never logged.
/// </summary>
/// <param name="ChartVersion">The version of the chart helm rendered (<c>chart.metadata.version</c>); <c>null</c> when
/// the output did not carry one.</param>
/// <param name="Manifest">The release manifest: the non-hook objects, as multi-document YAML.</param>
/// <param name="Hooks">The release hooks.</param>
/// <param name="CrdFiles">The files of the chart's own <c>crds/</c> directory (<c>chart.files</c>). Helm installs them on
/// the first install, outside manifest and hooks. CRDs of sub-charts are not in the JSON; the reconciler reads
/// them with <c>helm show crds</c>, and an unlisted chart that ships any is refused or installed without them.</param>
public sealed record HelmRenderedRelease(string? ChartVersion, string Manifest, IReadOnlyList<HelmRenderedHook> Hooks,
    IReadOnlyList<string>? CrdFiles = null)
{
    /// <summary>The chart's <c>crds/</c> files; empty when there are none.</summary>
    public IReadOnlyList<string> CrdFileNames => CrdFiles ?? [];

    /// <summary>The hooks a deploy can create; a test hook runs only on <c>helm test</c>.</summary>
    public IEnumerable<HelmRenderedHook> DeployedHooks => Hooks.Where(hook => !hook.IsTestOnly);
}

/// <summary>One hook of a rendered release.</summary>
/// <param name="Path">The template path helm reports for the hook, for messages.</param>
/// <param name="Manifest">The hook's object as YAML.</param>
/// <param name="Events">The hook events (<c>pre-install</c>, <c>test</c>, …).</param>
public sealed record HelmRenderedHook(string Path, string Manifest, IReadOnlyList<string> Events)
{
    private static readonly string[] TestEvents = ["test", "test-success", "test-failure"];

    /// <summary>
    /// True when every event of the hook is a test event: such a hook runs only on <c>helm test</c>, which the
    /// operator never calls, so it never reaches the cluster.
    /// </summary>
    public bool IsTestOnly => Events.Count > 0 &&
                              Events.All(e => TestEvents.Contains(e.Trim(), StringComparer.OrdinalIgnoreCase));
}
