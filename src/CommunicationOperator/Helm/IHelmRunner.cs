namespace Meshmakers.Octo.Communication.Operator.Helm;

/// <summary>
/// High-level wrapper around the <c>helm</c> CLI. Knows how to register chart
/// repositories, install/upgrade releases and uninstall them. Errors surface
/// as <see cref="HelmException"/> — never silent failures.
/// </summary>
public interface IHelmRunner
{
    /// <summary>
    /// Idempotently registers a Helm chart repository and refreshes its index.
    /// Equivalent to:
    /// <code>
    /// helm repo add {alias} {url} [--username --password]   # or --force-update
    /// helm repo update {alias}
    /// </code>
    /// </summary>
    Task EnsureRepoAsync(string alias, string url, string? username, string? password,
        CancellationToken cancellationToken);

    /// <summary>
    /// Downloads the chart once with <c>helm pull</c> into <paramref name="destinationDirectory"/> and returns the path
    /// of the archive. The dry run, the checks and the install of one deploy all use this file, so a repository cannot
    /// serve other content after the judgement.
    /// </summary>
    /// <exception cref="HelmException">helm failed, or it left no single chart archive.</exception>
    Task<string> PullAsync(string chart, string version, string destinationDirectory,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the content of every file under <c>crds/</c> of the chart archive and of its sub-charts
    /// (<c>helm show crds</c>). Helm creates these objects outside the manifest and the hooks. Empty when there are none.
    /// </summary>
    Task<string> ShowCrdsAsync(string chartArchive, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the chart's own default values (<c>helm show values</c> of the archive; the top-level chart only). The
    /// operator reads the defaults of <c>ingress.annotations</c> from it to null the activator-relevant ones a chart sets
    /// on an <c>octo-ondemand</c> Ingress (AB#10485).
    /// </summary>
    Task<string> ShowValuesAsync(string chartArchive, CancellationToken cancellationToken);

    /// <summary>
    /// Runs <c>helm upgrade --install --rollback-on-failure</c> for the given
    /// release. <c>--rollback-on-failure</c> (Helm 4, replaces the deprecated
    /// <c>--atomic</c>) implies <c>--wait</c> and rolls the release back when
    /// the upgrade fails.
    /// </summary>
    /// <param name="release">Helm release name (typically <c>{tenant}-{workload}</c>).</param>
    /// <param name="chart">Chart reference, e.g. <c>{alias}/{chartName}</c>.</param>
    /// <param name="version">Chart version.</param>
    /// <param name="namespace">Kubernetes namespace.</param>
    /// <param name="valuesFiles">Files passed via <c>-f</c>. Later files override earlier ones.</param>
    /// <param name="setValues">Inline overrides passed via <c>--set</c>.</param>
    /// <param name="description">Text stored as the revision's description (<c>--description</c>), visible in
    /// <c>helm history</c>. The reconciler stamps a fingerprint of the desired state here (AB#6471) so a later
    /// reconciliation can tell from helm alone that exactly this state is already deployed. <c>null</c> omits the flag.</param>
    /// <param name="skipCrds">Adds <c>--skip-crds</c>: the CRDs of <c>crds/</c> directories are not installed
    /// (a chart that may not create cluster-scoped objects).</param>
    Task UpgradeInstallAsync(string release, string chart, string version, string @namespace,
        IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues, string? description,
        CancellationToken cancellationToken, bool skipCrds = false);

    /// <summary>
    /// Runs <c>helm upgrade --install --dry-run=server</c> for the given
    /// release. Same arguments as <see cref="UpgradeInstallAsync"/> minus
    /// <c>--rollback-on-failure</c> (nothing to roll back) plus <c>--dry-run=server</c>,
    /// which submits the manifests to the API server with <c>dryRun=All</c>
    /// — so admission webhooks, OpenAPI schema validation and RBAC checks
    /// all run, but no resources are created. Catches misconfigurations
    /// (missing required values, RBAC, Gatekeeper policies, invalid
    /// annotations) in &lt;2s instead of waiting 5min for the rollback-on-failure
    /// wait timeout. Does NOT catch ImagePull / CrashLoop / probe failures
    /// because no pods are created — those are covered by the
    /// post-failure diagnostic collector path in
    /// <see cref="Diagnostics.IWorkloadDiagnosticsCollector"/>.
    /// <para>
    /// Runs with <c>-o json</c> and returns what helm would apply — the chart version, the manifest and the hooks —
    /// for the operator's allow-list check of the rendered manifest (AB#10274 piece C). The output is parsed, never
    /// logged: a rendered Secret is part of it.
    /// </para>
    /// </summary>
    /// <exception cref="HelmException">helm failed, or its output is not a release.</exception>
    Task<HelmRenderedRelease> UpgradeInstallDryRunAsync(string release, string chart, string version, string @namespace,
        IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs <c>helm uninstall</c>. A release that does not exist is treated
    /// as success.
    /// </summary>
    Task UninstallAsync(string release, string @namespace, CancellationToken cancellationToken);

    /// <summary>
    /// Returns the newest revision of the release via <c>helm history {release} -o json --max 1</c>,
    /// or <c>null</c> when the release does not exist (or the history cannot be read). Used by the
    /// stale-lock recovery (AB#4894): a helm process killed mid-upgrade (operator pod replacement)
    /// leaves the newest revision in a <c>pending-*</c> status that blocks every later
    /// install/upgrade/rollback with "another operation is in progress".
    /// </summary>
    Task<HelmReleaseRevision?> GetLatestReleaseRevisionAsync(string release, string @namespace,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the chart version of the release currently installed under <paramref name="release"/>,
    /// via <c>helm list --filter ^{release}$ -o json</c>. <c>null</c> when nothing is installed, when
    /// helm cannot be read, or when the reported chart does not belong to <paramref name="chartName"/>
    /// (in which case guessing a version would be worse than falling back to the caller's default).
    ///
    /// Used by the reconciliation path (AB#4955) to keep an unpinned workload on the version it is
    /// already running instead of resolving "newest in the repository" anew.
    /// </summary>
    /// <param name="release">Helm release name.</param>
    /// <param name="chartName">Expected chart name — helm reports <c>{name}-{version}</c> and the
    /// name itself may contain dashes, so the version can only be split off against a known name.</param>
    /// <param name="namespace">Kubernetes namespace.</param>
    Task<string?> GetInstalledChartVersionAsync(string release, string chartName, string @namespace,
        CancellationToken cancellationToken);
}

/// <summary>
/// One entry of <c>helm history</c>: the revision number and its status
/// (e.g. <c>deployed</c>, <c>superseded</c>, <c>pending-install</c>, <c>pending-upgrade</c>).
/// </summary>
/// <remarks>
/// <see cref="Description"/> is the revision's <c>description</c> as helm reports it; the reconciler stamps a
/// desired-state fingerprint there on every successful deploy (AB#6471). <c>null</c> when helm reports none.
/// </remarks>
public sealed record HelmReleaseRevision(int Revision, string Status, string? Description = null)
{
    /// <summary>Whether the revision is the live, successfully deployed one.</summary>
    public bool IsDeployed => string.Equals(Status, "deployed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the revision is stuck in one of helm's <c>pending-*</c> states.</summary>
    public bool IsPending => Status.StartsWith("pending-", StringComparison.OrdinalIgnoreCase);
}
