using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Common;
using Meshmakers.Octo.Communication.Operator.Options;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
/// Builds the cluster-context YAML the operator passes to <c>helm upgrade</c>
/// as the <i>first</i> <c>-f</c> file. Carries non-secret values the operator
/// already knows about either the cluster (Mongo / RabbitMQ / CrateDB hosts,
/// reporting service URI, instance prefix, ingress defaults) or the workload
/// itself (tenant id, runtime entity id) so the per-workload
/// <c>ValuesYaml</c> does not have to repeat them.
///
/// Helm value precedence is preserved by file order: this layer is the
/// lowest, the workload's own <c>ValuesYaml</c> overrides it, and structured
/// per-value overrides override both.
///
/// Secret-flagged values are deliberately <b>not</b> handled here — those go
/// through <see cref="WorkloadOverrideYamlBuilder"/> via the operator-owned
/// <c>{release}-octo-secrets</c> Secret.
/// </summary>
public static class WorkloadContextValuesBuilder
{
    /// <summary>
    /// Returns the assembled context YAML, or <c>null</c> when neither the
    /// operator options nor the workload identity yield any value (e.g. an
    /// edge operator with empty options and a missing workload — which should
    /// not happen in practice).
    /// </summary>
    /// <param name="options">Operator-side cluster context.</param>
    /// <param name="workload">
    /// Workload being deployed. Supplies <c>tenantId</c> / <c>adapterRtId</c>
    /// at the top level so the chart can reference them without duplicating
    /// the values on the CK entity. Pass <c>null</c> only for unit tests that
    /// want to exercise the options layer in isolation.
    /// </param>
    public static string? Build(OperatorOptions options, WorkloadDeployedDto? workload = null)
    {
        var root = new Dictionary<string, object>();

        if (workload != null)
        {
            if (!string.IsNullOrWhiteSpace(workload.TenantId))
            {
                root["tenantId"] = workload.TenantId;
            }
            if (!string.IsNullOrWhiteSpace(workload.WorkloadRtId))
            {
                // Chart-side path stays "adapterRtId" — historical naming.
                // The value is the workload's runtime id regardless of
                // whether it is an Adapter or an Application; Application
                // charts that need it can read the same key.
                root["adapterRtId"] = workload.WorkloadRtId;
            }
        }

        if (!string.IsNullOrWhiteSpace(options.InstancePrefix))
        {
            root["instancePrefix"] = options.InstancePrefix!;
        }

        // Workloads may need a different controller address than the operator's own hub
        // connection (see OperatorOptions.WorkloadCommunicationControllerUri); empty falls back
        // to the shared URI, so existing installations project exactly what they always did.
        var workloadControllerUri = !string.IsNullOrWhiteSpace(options.WorkloadCommunicationControllerUri)
            ? options.WorkloadCommunicationControllerUri
            : options.CommunicationControllerUri;
        if (!string.IsNullOrWhiteSpace(workloadControllerUri))
        {
            root["communicationControllerServiceUri"] = workloadControllerUri;
        }

        if (!string.IsNullOrWhiteSpace(options.ReportingServiceUri))
        {
            root["reportingServiceUri"] = options.ReportingServiceUri!;
        }

        // AB#9563 — the asset repository of the cluster: with it the mesh adapter's DeployPipeline@1 deploys through the
        // CK method Pipeline.Deploy-1 instead of the REST call, sending its service-account token there. AB#10404: a value
        // set outside the chart (env, kustomize, an older chart) is projected only when it holds the invariant of
        // AssetRepositoryUriPolicy (https unless the host is cluster-internal); anything else projects nothing, the REST
        // path stays and AssetRepositoryUriStartupCheck logs one WARN without the value.
        if (IsValidAssetRepositoryUrl(options.AssetRepositoryServiceUri))
        {
            root["assetRepositoryServiceUri"] = options.AssetRepositoryServiceUri!.Trim();
        }

        // AB#8452 — cluster default of the central-key LLM gateway. Context values are the lowest layer, so a
        // per-adapter ValueOverride (Path llmGatewayUrl) keeps winning; empty projects nothing (fail closed). A value
        // the adapter would refuse (not http(s), user info, query, fragment) is not projected either: set outside the
        // chart (which validates it), it would otherwise fail the render of every adapter on the cluster.
        if (IsValidLlmGatewayUrl(options.LlmGatewayUrl))
        {
            root["llmGatewayUrl"] = options.LlmGatewayUrl!.Trim();
        }

        // AB#10093 — cluster mode of the runtime engine's default writer rule in the workloads (the mesh adapter hosts
        // the engine). Lowest layer: a per-adapter ValueOverride (Path dataPermissions.defaultWriteMode) may raise it,
        // never lower it - the reconciler passes the cluster's mode as the lower bound with --set (MinimumWriteMode).
        // Only the three exact mode names are projected: anything else would fail the render of every adapter on the
        // cluster, and projecting nothing keeps the engine default AuditOnly.
        var dataPermissions = new Dictionary<string, object>();
        if (IsValidDefaultWriteMode(options.DefaultWriteMode))
        {
            dataPermissions["defaultWriteMode"] = options.DefaultWriteMode!.Trim();
        }

        // AB#10577 — cluster mode of the engine's per-type writer sets (same layering and lower bound as the default
        // writer mode, bound MinimumTypeRolesMode). Unset projects nothing; an invalid value is projected as Enforce
        // (fail closed, as the engine takes it), never dropped to the weaker engine default.
        var typeRolesMode = EffectiveTypeRolesMode(options);
        if (typeRolesMode is not null)
        {
            dataPermissions["typeRolesMode"] = typeRolesMode;
        }

        if (dataPermissions.Count > 0)
        {
            root["dataPermissions"] = dataPermissions;
        }

        // Cluster mode and caps of the node read guard. Lowest layer: a per-adapter ValueOverride (Path
        // runtimeReadGuard.*) may set other caps and raise the mode, never lower it - the reconciler passes the cluster's
        // mode as the lower bound with --set (MinimumReadMode). Only the three exact mode names and whole numbers from 1
        // are projected; unset or anything else projects nothing, so the adapters keep their chart defaults.
        var runtimeReadGuard = new Dictionary<string, object>();
        if (IsValidReadGuardMode(options.RuntimeReadGuardMode))
        {
            runtimeReadGuard["mode"] = options.RuntimeReadGuardMode!.Trim();
        }

        if (options.RuntimeReadGuardDefaultTake is > 0)
        {
            runtimeReadGuard["defaultTake"] = options.RuntimeReadGuardDefaultTake.Value;
        }

        if (options.RuntimeReadGuardMaxResultTake is > 0)
        {
            runtimeReadGuard["maxResultTake"] = options.RuntimeReadGuardMaxResultTake.Value;
        }

        if (runtimeReadGuard.Count > 0)
        {
            root["runtimeReadGuard"] = runtimeReadGuard;
        }

        // 🔴 AB#5303 item 2 — the projection that was lost. AdapterReconciler emitted
        // OCTO_ADAPTER__IGNORECERTIFICATEVALIDATION into the pod's environment until it was deleted
        // with the move to Helm (028739e, 2026-05-13); the chart never grew an equivalent, and a
        // week later the field was dropped from the CR spec on the grounds that "operator code only
        // ever stored them into PoolDescriptor and never read them again" — true, but only because
        // the single reader had been deleted seven days earlier. OperatorOptions kept the option and
        // nothing read it since. Projected only when true: the chart renders no variable for false,
        // so an absent value cannot be read as a deliberate one.
        if (options.AdapterIgnoreCertificateValidation)
        {
            root["ignoreCertificateValidation"] = true;
        }

        if (!string.IsNullOrWhiteSpace(options.AuthUri))
        {
            root["authUri"] = options.AuthUri!;
        }

        // Split-horizon issuer widening (see OperatorOptions.AdditionalValidIssuers):
        // whitespace-only entries are dropped rather than projected, because the
        // adapter normalizes each entry with a trailing slash and an empty entry
        // would silently widen the comparison to "/".
        var additionalIssuers = options.AdditionalValidIssuers
            .Where(i => !string.IsNullOrWhiteSpace(i))
            .ToList();
        if (additionalIssuers.Count > 0)
        {
            root["additionalValidIssuers"] = additionalIssuers;
        }

        if (!string.IsNullOrWhiteSpace(options.ImageRegistry))
        {
            // Adapter / application charts read `.Values.image.privateRegistry`
            // and prepend it to the image reference. The leaf path is nested
            // under `image` to match the chart's existing values shape.
            root["image"] = new Dictionary<string, object>
            {
                ["privateRegistry"] = options.ImageRegistry!,
            };
        }

        var deps = BuildClusterDependencies(options.ClusterDependencies);
        if (deps.Count > 0)
        {
            root["clusterDependencies"] = deps;
        }

        var dash0 = BuildDash0(options.Dash0);
        if (dash0.Count > 0)
        {
            root["dash0"] = dash0;
        }

        var ingress = BuildIngress(options.Ingress, workload);
        if (ingress.Count > 0)
        {
            root["ingress"] = ingress;
        }
        // publicUri is a top-level chart key, not nested under `ingress.*`
        // (see octo-mesh-adapter/templates/ingress.yaml host rule). Only
        // emitted when the workload has opted in and supplied a Hostname.
        if (workload is { IngressEnabled: true } && !string.IsNullOrWhiteSpace(workload.Hostname))
        {
            root["publicUri"] = $"https://{workload.Hostname}";
        }

        if (root.Count == 0)
        {
            return null;
        }

        var serializer = new SerializerBuilder()
            .WithNamingConvention(CamelCaseNamingConvention.Instance)
            .WithEventEmitter(next => new QuotedStringEventEmitter(next))
            .Build();
        return serializer.Serialize(root);
    }

    /// <summary>
    /// Projects the cluster's Dash0 browser-RUM context. Only the non-secret half lives here —
    /// the ingest token travels as a secret-flagged value override
    /// (<c>secrets.dash0WebAuthToken</c>) so it lands in the per-release Kubernetes Secret
    /// instead of the rendered manifest.
    /// <para>
    /// Emitted for EVERY workload, not just the frontend charts. Helm ignores a value a chart
    /// does not declare, so a Loxone adapter simply never reads it — and the alternative, an
    /// allowlist here as well as on the token, would mean a new frontend chart silently gets the
    /// token and no endpoint, which reads as "Dash0 is off here" rather than as a mistake.
    /// </para>
    /// </summary>
    private static Dictionary<string, object> BuildDash0(Dash0Options dash0)
    {
        var map = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(dash0.Endpoint)) map["endpoint"] = dash0.Endpoint!;
        if (!string.IsNullOrWhiteSpace(dash0.Dataset)) map["dataset"] = dash0.Dataset!;
        if (!string.IsNullOrWhiteSpace(dash0.Environment)) map["environment"] = dash0.Environment!;
        return map;
    }

    private static Dictionary<string, object> BuildClusterDependencies(ClusterDependenciesOptions deps)
    {
        var map = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(deps.MongodbHost)) map["mongodbHost"] = deps.MongodbHost!;
        if (!string.IsNullOrWhiteSpace(deps.MongodbReplicaSet)) map["mongodbReplicaSet"] = deps.MongodbReplicaSet!;
        if (!string.IsNullOrWhiteSpace(deps.RabbitMqHost)) map["rabbitMqHost"] = deps.RabbitMqHost!;
        if (!string.IsNullOrWhiteSpace(deps.RabbitMqUser)) map["rabbitMqUser"] = deps.RabbitMqUser!;
        if (!string.IsNullOrWhiteSpace(deps.StreamDataHost)) map["streamDataHost"] = deps.StreamDataHost!;
        if (!string.IsNullOrWhiteSpace(deps.StreamDataUser)) map["streamDataUser"] = deps.StreamDataUser!;
        // Instance isolation (Epic AB#4944): both stay unset on a single-instance cluster,
        // so the workload keeps the compiled-in system database and the unprefixed CrateDB
        // schema names — byte-identical values for every existing installation.
        if (!string.IsNullOrWhiteSpace(deps.SystemDatabaseName)) map["systemDatabaseName"] = deps.SystemDatabaseName!;
        if (!string.IsNullOrWhiteSpace(deps.StreamDataSchemaInstancePrefix))
        {
            map["streamDataSchemaInstancePrefix"] = deps.StreamDataSchemaInstancePrefix!;
        }

        // AB#8797: same rule - unset on a single-instance cluster, so nothing changes there.
        if (!string.IsNullOrWhiteSpace(deps.TenantDatabasePrefix))
        {
            map["tenantDatabasePrefix"] = deps.TenantDatabasePrefix!;
        }
        return map;
    }

    private static Dictionary<string, object> BuildIngress(IngressDefaultsOptions ingress, WorkloadDeployedDto? workload)
    {
        var map = new Dictionary<string, object>();

        // Per-workload opt-in: only emit `ingress.enabled=true` when the workload
        // explicitly asked for it AND carries a hostname. The controller-side
        // validation already rejects IngressEnabled+empty Hostname at Deploy time;
        // the defensive Hostname check here keeps the operator path safe in case
        // an older controller version sends an inconsistent DTO. When false we
        // omit the key entirely — the chart's own default (ingress.enabled=false
        // in values.yaml) then wins, leaving the workload cluster-internal.
        if (workload is { IngressEnabled: true } && !string.IsNullOrWhiteSpace(workload.Hostname))
        {
            map["enabled"] = true;
        }

        // Cluster-wide defaults stack on top and apply to every workload regardless
        // of per-workload opt-in. Charts that don't render an Ingress (enabled
        // stays false) simply ignore these keys.
        if (!string.IsNullOrWhiteSpace(ingress.ClassName)) map["className"] = ingress.ClassName!;
        if (ingress.Tls.HasValue) map["tls"] = ingress.Tls.Value;

        var annotations = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(ingress.ClusterIssuer))
        {
            annotations["cert-manager.io/cluster-issuer"] = ingress.ClusterIssuer!;
        }
        // AB#10485: under Traefik the ingress-nginx annotations are left out (an nginx proxy-body-size or
        // configuration-snippet means nothing to Traefik), see IngressDefaultsOptions.Controller.
        var foreignPrefix = ingress.ForeignAnnotationPrefix();
        foreach (var annotation in ingress.Annotations)
        {
            if (string.IsNullOrWhiteSpace(annotation.Name) || string.IsNullOrWhiteSpace(annotation.Value))
            {
                continue;
            }

            if (foreignPrefix != null && annotation.Name!.Trim().StartsWith(foreignPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            annotations[annotation.Name!] = annotation.Value!;
        }
        if (annotations.Count > 0)
        {
            map["annotations"] = annotations;
        }
        return map;
    }

    /// <summary>
    ///     True when the trimmed <paramref name="value" /> holds the asset repository invariant
    ///     (<see cref="AssetRepositoryUriPolicy" />, AB#10404): https, or plain http only to a cluster-internal host.
    /// </summary>
    internal static bool IsValidAssetRepositoryUrl(string? value) =>
        AssetRepositoryUriPolicy.Evaluate(value?.Trim()) == AssetRepositoryUriVerdict.Accepted;

    /// <summary>
    ///     True for the modes of the engine's default writer rule the mesh adapter chart accepts (AB#10093):
    ///     <c>Off</c>, <c>AuditOnly</c> or <c>Enforce</c>, case-sensitive (surrounding blanks ignored), as the chart
    ///     checks the value case-sensitively and fails the render of every adapter of the cluster otherwise.
    /// </summary>
    internal static bool IsValidDefaultWriteMode(string? value) =>
        value?.Trim() is "Off" or "AuditOnly" or "Enforce";

    /// <summary>Helm value path of the cluster's lower bound for the default writer mode (AB#10093).</summary>
    internal const string MinimumWriteModePath = "dataPermissions.minimumWriteMode";

    /// <summary>
    ///     Charts that host the runtime engine and read <see cref="MinimumWriteModePath"/> and
    ///     <see cref="MinimumTypeRolesModePath"/>: the mesh adapter and the EDA adapter, which hosts the engine through the
    ///     mesh-adapter SDK (the <c>octo-eda-adapter</c> chart renders the modes only from the release that adds them on,
    ///     so release that chart first - an older one renders no mode and the dry-run proof refuses it under a bound).
    /// </summary>
    internal static readonly IReadOnlySet<string> ChartsReadingMinimumWriteMode =
        new HashSet<string>(StringComparer.Ordinal) { "octo-mesh-adapter", "octo-eda-adapter" };

    /// <summary>
    ///     The lower bound of the default writer mode a workload may run with (AB#10093, Odin's decision 6720715): the
    ///     cluster's mode (<see cref="OperatorOptions.DefaultWriteMode"/>), or <c>AuditOnly</c> - the engine default -
    ///     when the cluster sets none or an invalid one. The operator passes it with <c>--set</c>, which beats every
    ///     values file, so neither the workload's <c>ValuesYaml</c> nor a ValueOverride can lower it; the chart runs the
    ///     higher of this bound and <c>dataPermissions.defaultWriteMode</c> (order Off &lt; AuditOnly &lt; Enforce). A
    ///     workload may raise its own mode, never lower it below the cluster's. <c>null</c> for charts that do not read
    ///     the bound (an unknown value could break a chart with a strict values schema).
    /// </summary>
    internal static string? MinimumWriteMode(OperatorOptions options, string? chartName)
    {
        if (chartName is null || !ChartsReadingMinimumWriteMode.Contains(chartName))
        {
            return null;
        }

        return IsValidDefaultWriteMode(options.DefaultWriteMode) ? options.DefaultWriteMode!.Trim() : "AuditOnly";
    }

    /// <summary>
    ///     True for the node read guard modes the operator projects: <c>Off</c>, <c>Warn</c> or <c>Enforce</c>,
    ///     case-sensitive (surrounding blanks ignored), the values the operator chart accepts.
    /// </summary>
    internal static bool IsValidReadGuardMode(string? value) =>
        value?.Trim() is "Off" or "Warn" or "Enforce";

    /// <summary>Helm value path of the cluster's MCP server allow-list of the mesh adapter.</summary>
    internal const string McpServerAllowListPath = "mcpServerAllowList";

    /// <summary>Charts that read <see cref="McpServerAllowListPath"/>.</summary>
    internal static readonly IReadOnlySet<string> ChartsReadingMcpServerAllowList =
        new HashSet<string>(StringComparer.Ordinal) { "octo-mesh-adapter" };

    /// <summary>
    ///     The MCP server allow-list a workload runs with: the cluster's <see cref="OperatorOptions.McpServerAllowList"/>
    ///     (trimmed, empty when unset) for the charts in <see cref="ChartsReadingMcpServerAllowList"/>, passed with
    ///     <c>--set</c> also when empty, which beats every values file, so neither the workload's <c>ValuesYaml</c> nor a
    ///     ValueOverride can set the list. <c>null</c> - nothing passed - for charts outside the list.
    /// </summary>
    internal static string? McpServerAllowList(OperatorOptions options, string? chartName)
    {
        if (chartName is null || !ChartsReadingMcpServerAllowList.Contains(chartName))
        {
            return null;
        }

        return ClusterMcpServerAllowList(options);
    }

    /// <summary>The cluster's MCP server allow-list, trimmed, empty when unset.</summary>
    internal static string ClusterMcpServerAllowList(OperatorOptions options) =>
        options.McpServerAllowList?.Trim() ?? string.Empty;

    /// <summary>
    ///     What the dry-run proof asks of a chart: the charts in <see cref="ChartsReadingMcpServerAllowList"/> must render
    ///     the cluster's list, the other charts hosting the MCP nodes (<see cref="ChartsReadingMinimumWriteMode"/>) may
    ///     not read <c>envFrom</c>, and every other chart may render the variable only with the cluster's list.
    /// </summary>
    internal static WorkloadMcpServerAllowListProof.ChartRule McpServerAllowListRule(string? chartName)
    {
        if (chartName is not null && ChartsReadingMcpServerAllowList.Contains(chartName))
        {
            return WorkloadMcpServerAllowListProof.ChartRule.MustRender;
        }

        return chartName is not null && ChartsReadingMinimumWriteMode.Contains(chartName)
            ? WorkloadMcpServerAllowListProof.ChartRule.MayRenderWithoutEnvFrom
            : WorkloadMcpServerAllowListProof.ChartRule.MayRender;
    }

    /// <summary>Helm value path of the cluster's lower bound for the node read guard mode.</summary>
    internal const string MinimumReadModePath = "runtimeReadGuard.minimumMode";

    /// <summary>
    ///     Charts that read <see cref="MinimumReadModePath"/>: the adapters whose node reads the read guard
    ///     governs. A list of its own, separate from <see cref="ChartsReadingMinimumWriteMode"/> (today the same charts).
    /// </summary>
    internal static readonly IReadOnlySet<string> ChartsReadingMinimumReadMode =
        new HashSet<string>(StringComparer.Ordinal) { "octo-mesh-adapter", "octo-eda-adapter" };

    /// <summary>
    ///     The lower bound of the node read guard mode a workload may run with: the cluster's mode
    ///     (<see cref="OperatorOptions.RuntimeReadGuardMode"/>) for the charts in
    ///     <see cref="ChartsReadingMinimumReadMode"/>, passed with <c>--set</c>, which beats every values file, so neither
    ///     the workload's <c>ValuesYaml</c> nor a ValueOverride can lower it; the chart runs the higher of this bound and
    ///     <c>runtimeReadGuard.mode</c> (order Off &lt; Warn &lt; Enforce). <c>null</c> - no bound, nothing passed - when
    ///     the cluster sets no valid mode (no workload changes) or for charts outside the list.
    /// </summary>
    internal static string? MinimumReadMode(OperatorOptions options, string? chartName)
    {
        if (chartName is null || !ChartsReadingMinimumReadMode.Contains(chartName))
        {
            return null;
        }

        return IsValidReadGuardMode(options.RuntimeReadGuardMode) ? options.RuntimeReadGuardMode!.Trim() : null;
    }

    /// <summary>Helm value path of the cluster's lower bound for the mode of the per-type writer sets (AB#10577).</summary>
    internal const string MinimumTypeRolesModePath = "dataPermissions.minimumTypeRolesMode";

    /// <summary>
    ///     The cluster's mode of the engine's per-type writer sets (AB#10577, <see cref="OperatorOptions.TypeRolesMode"/>):
    ///     <c>null</c> when unset or blank; <c>Off</c>, <c>AuditOnly</c> or <c>Enforce</c> as configured (case-sensitive,
    ///     surrounding blanks ignored); <c>Enforce</c> for any other value - fail closed, as the engine takes an undefined
    ///     mode, so a typo set outside the chart never weakens the rule (<see cref="IsInvalidTypeRolesMode"/>).
    /// </summary>
    internal static string? EffectiveTypeRolesMode(OperatorOptions options)
    {
        var value = options.TypeRolesMode?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return IsValidDefaultWriteMode(value) ? value : "Enforce";
    }

    /// <summary>True when <see cref="OperatorOptions.TypeRolesMode"/> is set but not one of the three mode names.</summary>
    internal static bool IsInvalidTypeRolesMode(OperatorOptions options) =>
        !string.IsNullOrWhiteSpace(options.TypeRolesMode) && !IsValidDefaultWriteMode(options.TypeRolesMode);

    /// <summary>
    ///     The lower bound of the per-type writer sets' mode a workload may run with (AB#10577): the cluster's mode
    ///     (<see cref="EffectiveTypeRolesMode"/>) for charts that read <see cref="MinimumTypeRolesModePath"/>, passed with
    ///     <c>--set</c> so neither the workload's <c>ValuesYaml</c> nor a ValueOverride can lower it. <c>null</c> - no
    ///     bound, nothing passed - when the cluster sets no mode (the chart then keeps the engine default as its floor
    ///     and no workload changes) or for charts that do not read the bound.
    /// </summary>
    internal static string? MinimumTypeRolesMode(OperatorOptions options, string? chartName)
    {
        if (chartName is null || !ChartsReadingMinimumWriteMode.Contains(chartName))
        {
            return null;
        }

        return EffectiveTypeRolesMode(options);
    }

    /// <summary>
    ///     The mode the rendered release of a mesh adapter must at least run for the per-type writer sets (AB#10577,
    ///     Kassandra round 1 on the adapter chart): the cluster's bound (<see cref="MinimumTypeRolesMode"/>), or the engine
    ///     default <c>AuditOnly</c> when the cluster sets none. Without a <c>--set</c> bound the chart takes a
    ///     <c>dataPermissions.minimumTypeRolesMode</c> from the workload's own values; this floor refuses such a release
    ///     when it renders <c>Off</c>, without changing the command line or the fingerprint of any workload. <c>null</c>
    ///     for charts that do not read the bound.
    /// </summary>
    internal static string? TypeRolesModeCheckBound(OperatorOptions options, string? chartName)
    {
        if (chartName is null || !ChartsReadingMinimumWriteMode.Contains(chartName))
        {
            return null;
        }

        return EffectiveTypeRolesMode(options) ?? "AuditOnly";
    }

    /// <summary>
    ///     True for the URL form the mesh adapter and its chart accept for the LLM gateway (AB#8452): an
    ///     absolute http or https URL with a host and no user info, query or fragment (surrounding blanks ignored). The scheme
    ///     must be written in lower case, because the chart checks the value with the case-sensitive regex
    ///     <c>^https?://</c> and fails the render of every adapter of the cluster otherwise (<see cref="Uri.Scheme" /> is
    ///     normalized and would let <c>HTTPS://</c> through). Null, blank and anything else is false.
    /// </summary>
    internal static bool IsValidLlmGatewayUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (!(trimmed.StartsWith("http://", StringComparison.Ordinal) ||
              trimmed.StartsWith("https://", StringComparison.Ordinal)) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        return (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrEmpty(uri.Host) &&
               string.IsNullOrEmpty(uri.UserInfo) &&
               string.IsNullOrEmpty(uri.Query) &&
               string.IsNullOrEmpty(uri.Fragment);
    }
}
