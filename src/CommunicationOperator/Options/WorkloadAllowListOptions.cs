namespace Meshmakers.Octo.Communication.Operator.Options;

/// <summary>
/// What the operator's workload allow-list does with a deploy that breaks it (AB#10274 piece C).
/// </summary>
public enum WorkloadAllowListMode
{
    /// <summary>
    /// No deploy outcome changes; every deploy an enforcing operator would refuse is logged as a warning
    /// <c>Workload allow-list (Audit) ... would be refused in Enforce - &lt;rule&gt;</c>. <b>The default</b> and
    /// the enum's zero value.
    /// </summary>
    Audit = 0,

    /// <summary>
    /// A deploy that breaks the allow-list is refused before <c>helm upgrade</c> runs; the workload status names
    /// the rule.
    /// </summary>
    Enforce = 1,
}

/// <summary>
/// The operator's own copy of the cluster's workload allow-list: the second gate on the operator side of the wire
/// (AB#10274 piece C, acceptance criterion 3). Same configuration section and environment variables as the
/// communication controller's gate (pieces B and D), so one list per cluster drives both.
/// </summary>
/// <remarks>
/// <para>
/// Invariant: every <c>helm upgrade --install</c> of a workload is preceded by a check of exactly what helm applies:
/// the Helm repository URL is on <see cref="HelmRepositories"/>, and every object of the server-side dry run's
/// manifest and hooks uses only images under <see cref="ImageRegistries"/>, stays in the target namespace, and is
/// namespaced unless the chart is on <see cref="ClusterScopedCharts"/>.
/// </para>
/// <para>
/// Environment variables: <c>OCTO_WORKLOADALLOWLIST__MODE</c> (<c>Audit</c> | <c>Enforce</c>),
/// <c>OCTO_WORKLOADALLOWLIST__HELMREPOSITORIES__0</c>, <c>OCTO_WORKLOADALLOWLIST__IMAGEREGISTRIES__0</c>,
/// <c>OCTO_WORKLOADALLOWLIST__CLUSTERSCOPEDCHARTS__0__REPOSITORYURL</c> and <c>…__0__CHARTNAME</c>. The
/// controller-only key <c>ClusterSecretCharts</c> is ignored here.
/// </para>
/// </remarks>
public class WorkloadAllowListOptions
{
    /// <summary>Configuration section, the same as the controller's.</summary>
    public const string SectionName = "WorkloadAllowList";

    /// <summary>Enforcement mode; <see cref="WorkloadAllowListMode.Audit"/> when unset.</summary>
    public WorkloadAllowListMode Mode { get; set; } = WorkloadAllowListMode.Audit;

    /// <summary>
    /// Helm repository URLs a workload chart may come from, compared after normalisation (scheme and host lower
    /// case, default port and trailing slash dropped; a URL with user info, query or fragment never matches).
    /// </summary>
    public List<string> HelmRepositories { get; set; } = [];

    /// <summary>
    /// Image registries, or registry/namespace prefixes, the rendered manifest may pull from, e.g.
    /// <c>docker.io/meshmakers</c>. An entry must start with a registry host (a dot, a port, or <c>localhost</c>).
    /// </summary>
    public List<string> ImageRegistries { get; set; } = [];

    /// <summary>
    /// The (repository, chart) pairs whose rendered manifest may contain cluster-scoped objects (ClusterRole,
    /// CustomResourceDefinition, Namespace, webhook configurations, …). Empty by default: no workload chart may.
    /// </summary>
    public List<WorkloadAllowListChartOptions> ClusterScopedCharts { get; set; } = [];

    /// <summary>
    /// The image repositories a workload that receives cluster secrets may name in its own values (AB#10774), per
    /// tenant: with an entry, <c>image.repository</c> may be exactly that repository and <c>image.tag</c> a plain tag,
    /// for workloads of that tenant only. The registry (<c>image.privateRegistry</c>) stays the cluster context's; a
    /// repository may carry a registry host only when that host is an <see cref="ImageRegistries" /> entry without a path
    /// and <c>Operator:ImageRegistry</c> is empty (AB#11745, <see cref="WorkloadAllowListRegistration" />).
    /// Empty by default: every tenant image value is refused. Environment variables
    /// <c>OCTO_WORKLOADALLOWLIST__CLUSTERSECRETTENANTIMAGES__0__TENANTID</c> and <c>…__0__REPOSITORY</c>.
    /// </summary>
    public List<WorkloadAllowListTenantImageOptions> ClusterSecretTenantImages { get; set; } = [];
}

/// <summary>One image repository one tenant may name for its workloads that receive cluster secrets.</summary>
public class WorkloadAllowListTenantImageOptions
{
    /// <summary>
    /// Tenant id, compared without case against the tenant the controller deploys the workload for (never a value of
    /// the workload).
    /// </summary>
    public string TenantId { get; set; } = string.Empty;

    /// <summary>
    /// Image repository without tag, e.g. <c>meshmakers/fda-seen-adapter</c>, or with the registry host of a listed bare
    /// <see cref="WorkloadAllowListOptions.ImageRegistries" /> entry, e.g. <c>registry.example.com/meshmakers/adapter</c>;
    /// compared exactly.
    /// </summary>
    public string Repository { get; set; } = string.Empty;
}

/// <summary>One Helm chart of one repository.</summary>
public class WorkloadAllowListChartOptions
{
    /// <summary>Helm repository URL, compared after normalisation.</summary>
    public string RepositoryUrl { get; set; } = string.Empty;

    /// <summary>Chart name, compared exactly.</summary>
    public string ChartName { get; set; } = string.Empty;
}
