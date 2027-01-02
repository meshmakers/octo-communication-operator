namespace Meshmakers.Octo.Communication.Operator.Options;

/// <summary>
/// Configuration options for the Communication Operator.
/// </summary>
public class OperatorOptions
{
    /// <summary>
    /// Name of the Kubernetes image pull secret to use for adapter pod deployments.
    /// When set, this secret is added to the pod spec of created adapter deployments.
    /// </summary>
    public string? ImagePullSecretName { get; set; }

    /// <summary>
    /// When true, the operator automatically creates DeploymentSite CRs
    /// when tenants are created (via PosCreateTenant distributed event).
    /// </summary>
    public bool AutoManageDeploymentSites { get; set; }

    /// <summary>
    /// Restricts the operator's CR watcher to a single Kubernetes namespace.
    /// When set, the operator only reconciles <c>DeploymentSite</c> resources
    /// in that namespace; CRs in other namespaces are ignored. When null or
    /// empty (the default), the operator watches all namespaces cluster-wide.
    /// Required when running multiple operator instances on the same cluster
    /// (e.g. one per target controller on an edge device) to prevent them
    /// from racing on the same CRs.
    /// </summary>
    public string? WatchNamespace { get; set; }

    /// <summary>
    /// Kubernetes namespace into which auto-created DeploymentSite CRs,
    /// per-tenant broker secrets, and adapter Deployments/Services are placed.
    /// All artefacts of a managed deployment site live in this namespace.
    /// </summary>
    public string DeploymentSiteNamespace { get; set; } = "octo";

    /// <summary>
    /// Kubernetes namespace that <b>adapter pool</b> workloads (AB#4924,
    /// <see cref="Meshmakers.Octo.Communication.Contracts.DataTransferObjects.WorkloadTypeDto.AdapterPool"/>)
    /// are deployed into. A pool member executes work on behalf of tenants that are not the
    /// tenant owning the deployment site, so it deliberately does not live where that tenant's own
    /// workloads live — consumption is attributed to the tenant whose work ran, not to the
    /// lender (concept §4b, Q1).
    ///
    /// 🔴 <b>When empty (the default) deployment site workloads land in <see cref="DeploymentSiteNamespace"/>.</b> That is
    /// not a fallback for lack of a better idea: Kubernetes forbids cross-namespace owner
    /// references, and a namespaced dependent whose owner lives in another namespace is treated
    /// as having a missing owner and is <i>deleted</i> by the garbage collector. The owner of a
    /// deployment site is the lending tenant's <c>DeploymentSite</c> CR, which lives in
    /// <see cref="DeploymentSiteNamespace"/> — so owner-reference garbage collection only exists while the
    /// two namespaces are the same one. <see cref="DeploymentSiteNamespace"/> is already a platform
    /// namespace rather than a tenant namespace, so the default satisfies both halves of Q1.
    ///
    /// Setting this to a different namespace is supported and moves the deployment site's Helm release
    /// there, but the operator then refuses to write the owner reference and says so once per
    /// deploy: an invalid cross-namespace reference would not merely fail to garbage-collect,
    /// it would have the deployment site deleted out from under a live tenant.
    /// </summary>
    public string? PlatformNamespace { get; set; }

    /// <summary>
    /// Cluster-internal URI of the communication controller service,
    /// used as the communicationControllerUri in auto-created DeploymentSite CRs.
    /// </summary>
    public string CommunicationControllerUri { get; set; } = string.Empty;

    /// <summary>
    /// Controller URI projected into the Helm values of every deployed workload. When empty
    /// (the default), <see cref="CommunicationControllerUri"/> is projected — one address serves
    /// both the operator's own hub connection and the workloads, which is correct wherever both
    /// resolve the same name the same way. They stop doing that as soon as the operator needs an
    /// address the workloads cannot use: observed on a local kind cluster, where the operator
    /// reached a host-run controller through a name only it could be given, and every adapter
    /// silently sat at Unregistered while the operator looked healthy (AB#4967). This option
    /// splits the two consumers without changing any existing installation.
    /// </summary>
    public string WorkloadCommunicationControllerUri { get; set; } = string.Empty;

    /// <summary>
    /// Cadence in seconds of the retry loop for deployment site registrations that did not
    /// go through while the hub connection stayed alive (e.g. a transient CkCache error during a
    /// parallel service startup), and the first back-off step of a site whose retry failed: a
    /// site is retried after 1x, 2x, 4x … this value, capped at
    /// <see cref="DeploymentSiteRegistrationRetryMaxSeconds"/> (AB#8160, AB#10423).
    /// Values &lt;= 0 disable the retry loop, leaving only the
    /// reconnect-driven re-registration. Fractional values are allowed
    /// (used by tests to drive the loop fast).
    /// </summary>
    public double DeploymentSiteRegistrationRetrySeconds { get; set; } = 2;

    /// <summary>
    /// Upper bound in seconds of the per-site back-off of the registration retry loop
    /// (AB#8160): a registration the controller keeps rejecting — e.g. the tenant was deleted
    /// while the DeploymentSite CR survived — is not retried more often than this. Values below
    /// <see cref="DeploymentSiteRegistrationRetrySeconds"/> count as that value.
    /// </summary>
    public double DeploymentSiteRegistrationRetryMaxSeconds { get; set; } = 960;

    /// <summary>
    /// How many workload commands (deploy, undeploy, scale) of different helm releases run at
    /// the same time (AB#10423). Commands of the same release always run one after the other,
    /// in the order the controller sent them. Values below 1 count as 1.
    /// </summary>
    public int WorkloadCommandConcurrency { get; set; } = 4;

    /// <summary>
    /// Whether adapter pods should ignore certificate validation.
    /// </summary>
    public bool AdapterIgnoreCertificateValidation { get; set; }

    /// <summary>
    /// RabbitMQ broker host for adapter pods.
    /// </summary>
    public string BrokerHost { get; set; } = string.Empty;

    /// <summary>
    /// RabbitMQ broker virtual host.
    /// </summary>
    public string BrokerVirtualHost { get; set; } = "/";

    /// <summary>
    /// RabbitMQ broker port.
    /// </summary>
    public int BrokerPort { get; set; } = 5672;

    /// <summary>
    /// RabbitMQ broker username for adapter pods.
    /// </summary>
    public string? BrokerUser { get; set; }

    /// <summary>
    /// RabbitMQ broker password for adapter pods.
    /// </summary>
    public string? BrokerPassword { get; set; }

    /// <summary>
    /// PEM-encoded root CA certificate (chain) the operator's own pod was
    /// given via the chart's <c>secrets.rootCa</c> value (see the
    /// operator chart's <c>{fullname}-ca</c> Secret, forwarded here as an
    /// environment variable backed by a <c>secretKeyRef</c>). Set only on
    /// clusters whose ingress/controller endpoint uses a private CA (e.g.
    /// the local kind getting-started quickstart). When set, the operator
    /// injects this same PEM as <c>secrets.rootCa</c> into every deployed
    /// workload's Helm values — unconditionally, because a workload that talks TLS to
    /// the Communication Controller needs the same trust anchor the
    /// operator itself was given, regardless of whether it also opts into
    /// <c>ReceivesClusterSecrets</c>. Unlike <see cref="BrokerPassword"/>,
    /// the value is injected as a plain string, not a secret-flagged
    /// override: the workload chart's own <c>secrets.rootCa</c> handling
    /// (its <c>{fullname}-ca</c> Secret template) <c>b64enc</c>s the value
    /// directly and requires a literal string, not a
    /// <c>valueFrom.secretKeyRef</c> map.
    /// </summary>
    public string? RootCaCertificate { get; set; }

    /// <summary>
    /// Instance prefix for the OctoMesh installation.
    /// </summary>
    public string? InstancePrefix { get; set; }

    /// <summary>
    /// Hostname or IP address where the operator's webhook endpoints are
    /// reachable from the Kubernetes API server. Used only in DEBUG/DEBUGL
    /// builds when KubeOps auto-registers webhook configurations against
    /// this address. When null or empty, the operator picks the first
    /// non-loopback IPv4 address of the host at startup.
    /// </summary>
    public string? DevWebhookHost { get; set; }

    /// <summary>
    /// Port the dev webhook endpoint binds to (HTTPS). Must match the port
    /// the registered <c>MutatingWebhookConfiguration</c> /
    /// <c>ValidatingWebhookConfiguration</c> use. Defaults to 6001.
    /// </summary>
    public ushort DevWebhookPort { get; set; } = 6001;

    /// <summary>
    /// Cluster-internal URI of the reporting service. When set, the operator
    /// injects this into each workload's Helm values as
    /// <c>reportingServiceUri</c>. Leave empty in edge clusters that do not
    /// host a reporting service.
    /// </summary>
    public string? ReportingServiceUri { get; set; }

    /// <summary>
    /// Base URI of the asset repository services the adapters reach (AB#9563), set per cluster from the cluster's
    /// asset repository URL, e.g. <c>http://octo-mesh-asset-rep-services.octo.svc.cluster.local/</c> (the octo-mesh
    /// chart's service <c>&lt;release&gt;-asset-rep-services</c>, port 80); an edge cluster uses the central public URL. When set, the operator
    /// injects it into each workload's Helm values as <c>assetRepositoryServiceUri</c>; the mesh adapter
    /// chart renders it as <c>OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI</c>, and <c>DeployPipeline@1</c>
    /// then deploys through the CK method <c>Pipeline.Deploy-1</c>. Empty (the default) projects nothing:
    /// the node keeps the REST call of the communication controller. A per-adapter ValueOverride (Path
    /// <c>assetRepositoryServiceUri</c>) still wins, context values being the lowest layer.
    /// </summary>
    public string? AssetRepositoryServiceUri { get; set; }

    /// <summary>
    /// Base URL of the AI service's central-key LLM gateway for this cluster (AB#8452). When set, the operator
    /// injects it into each workload's Helm values as <c>llmGatewayUrl</c>, the cluster default the mesh adapter
    /// chart renders as <c>OCTO_ADAPTER__LLMGATEWAYURL</c>. It is the lowest value layer: a per-adapter
    /// ValueOverride (Path <c>llmGatewayUrl</c>) still wins. Leave empty on clusters whose gateway is not open;
    /// the central-key path of <c>AnthropicAiQuery@1</c> then fails closed as before. The adapter chart refuses a
    /// value that is not an absolute http(s) URL at render time.
    /// </summary>
    public string? LlmGatewayUrl { get; set; }

    /// <summary>
    /// Mode of the runtime engine's default writer rule in the workloads of this cluster (AB#10093,
    /// octo-construction-kit-engine <c>DataPermissions:DefaultWriters:Mode</c>): <c>Off</c>, <c>AuditOnly</c> or
    /// <c>Enforce</c>, written exactly so. When set, the operator injects it into each workload's Helm values as
    /// <c>dataPermissions.defaultWriteMode</c>, which the mesh adapter chart renders as
    /// <c>OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE</c>. It is also the lower bound of every mesh adapter (passed with
    /// <c>--set dataPermissions.minimumWriteMode</c>, which no values file overrides): a per-adapter ValueOverride (Path
    /// <c>dataPermissions.defaultWriteMode</c>) may raise the mode (order Off &lt; AuditOnly &lt; Enforce), never lower
    /// it. Empty (the default) or any other value projects no mode, the adapter keeps the engine default
    /// <c>AuditOnly</c> and the lower bound is <c>AuditOnly</c>; the operator chart refuses any other value at render
    /// time. Setting or changing it changes the desired state of every workload, so each is redeployed once.
    /// </summary>
    public string? DefaultWriteMode { get; set; }

    /// <summary>
    /// Mode of the runtime engine's per-type writer sets in the workloads of this cluster (AB#10577,
    /// octo-construction-kit-engine <c>DataPermissions:DefaultWriters:TypeRolesMode</c>; e.g. the deploy-deciding
    /// System.Communication types need <c>CommunicationManagement</c> or <c>TenantManagement</c>): <c>Off</c>,
    /// <c>AuditOnly</c> or <c>Enforce</c>. When set, the operator injects it into each workload's Helm values as
    /// <c>dataPermissions.typeRolesMode</c>, which the mesh adapter chart renders as
    /// <c>OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE</c>, and passes it as every mesh adapter's lower bound
    /// (<c>--set dataPermissions.minimumTypeRolesMode</c>): a per-adapter ValueOverride (Path
    /// <c>dataPermissions.typeRolesMode</c>) may raise the mode, never lower it. Empty (the default) projects nothing and
    /// passes no bound - the adapters keep the engine default <c>AuditOnly</c> and no workload changes; a rendered mesh
    /// adapter release below <c>AuditOnly</c> is still refused. Any other value is taken as <c>Enforce</c> (fail closed, as
    /// the engine does) and logged at start; the operator chart refuses it at render time. Setting or changing it changes
    /// the context values of every workload (of every chart), so each is redeployed once.
    /// </summary>
    public string? TypeRolesMode { get; set; }

    /// <summary>
    /// Mode of the node read guard in the workloads of this cluster (octo-construction-kit-engine
    /// <c>RuntimeReadGuard:Mode</c>, read by the mesh adapter's node reads): <c>Off</c>, <c>Warn</c> or <c>Enforce</c>,
    /// written exactly so. When set, the operator injects it into each workload's Helm values as
    /// <c>runtimeReadGuard.mode</c> (lowest layer), which the adapter charts render as <c>OCTO_RUNTIMEREADGUARD__MODE</c>,
    /// and passes it as the lower bound of the charts in
    /// <see cref="Reconcilers.WorkloadContextValuesBuilder.ChartsReadingMinimumReadMode"/> (<c>--set
    /// runtimeReadGuard.minimumMode</c>, which no values file overrides): a per-adapter ValueOverride (Path
    /// <c>runtimeReadGuard.mode</c>) may raise the mode (order Off &lt; Warn &lt; Enforce), never lower it. Empty (the
    /// default) or any other value projects nothing and passes no bound: the adapters keep their chart default
    /// <c>Warn</c>. The operator chart refuses any other value at render time. Setting or changing it changes the
    /// desired state of every workload, so each is redeployed once.
    /// </summary>
    public string? RuntimeReadGuardMode { get; set; }

    /// <summary>
    /// Cluster default of the node read cap's <c>defaultTake</c> (the take of a node read without take). When
    /// it is a whole number from 1 to 2147483647, the operator injects it into each workload's Helm values as
    /// <c>runtimeReadGuard.defaultTake</c> (lowest layer: a per-adapter ValueOverride still sets another cap). Unset (the
    /// default) or anything below 1 projects nothing, so the adapters cap nothing.
    /// </summary>
    public int? RuntimeReadGuardDefaultTake { get; set; }

    /// <summary>
    /// Cluster default of the node read cap's <c>maxResultTake</c> (the largest take a node read may have).
    /// Projected as <c>runtimeReadGuard.maxResultTake</c> by the same rules as <see cref="RuntimeReadGuardDefaultTake"/>.
    /// </summary>
    public int? RuntimeReadGuardMaxResultTake { get; set; }

    /// <summary>
    /// The MCP servers the mesh adapters of this cluster may send a service-account or delegated caller token to
    /// (<c>McpToolCall@1</c>, <c>LlmQuery@1</c>, <c>AnthropicAiQuery@1</c>): base URLs separated by comma, semicolon or
    /// white space, e.g. the installation's MCP service. The operator passes it to every adapter of the charts in
    /// <see cref="Reconcilers.WorkloadContextValuesBuilder.ChartsReadingMcpServerAllowList"/> with <c>--set
    /// mcpServerAllowList</c>, also when it is empty, so neither a workload's ValuesYaml nor a ValueOverride can set the
    /// list. Empty (the default): the adapters send no such token to any MCP server (fail closed). The adapter checks
    /// each entry. Env <c>OPERATOR__MCPSERVERALLOWLIST</c>.
    /// </summary>
    public string? McpServerAllowList { get; set; }

    /// <summary>
    /// Public URI of the identity service issuing the access tokens that
    /// secured trigger nodes accept. When set, the operator injects this into
    /// each workload's Helm values as <c>authUri</c>. This must be the public
    /// issuer address rather than a cluster-internal service name: the adapter
    /// uses it as the expected issuer of the token, not merely as an address to
    /// fetch signing keys from. Leave empty in clusters whose workloads expose
    /// no secured routes.
    /// </summary>
    public string? AuthUri { get; set; }

    /// <summary>
    /// Additional token issuer values workloads accept on top of
    /// <see cref="AuthUri"/> (split-horizon setups). When set, the operator
    /// injects the list into each workload's Helm values as
    /// <c>additionalValidIssuers</c>; the adapter chart renders them as
    /// <c>OCTO_ADAPTER__ADDITIONALVALIDISSUERS__&lt;n&gt;</c>, widening only the
    /// issuer STRING comparison (signing keys still come from
    /// <see cref="AuthUri"/>'s discovery document). Needed wherever callers
    /// obtain tokens under a different host name than the one the workloads
    /// reach the identity service by — e.g. the local kind dev cluster, where
    /// adapters use <c>https://host.docker.internal:5003</c> while tokens are
    /// minted via <c>https://localhost:5003/</c>. Env-bindable as
    /// <c>OPERATOR__ADDITIONALVALIDISSUERS__0</c> etc. Empty (default) projects
    /// nothing.
    /// </summary>
    public string[] AdditionalValidIssuers { get; set; } = [];

    /// <summary>
    /// Private container registry the cluster uses to pull workload images
    /// (e.g. <c>docker.mm.cloud</c>). When set, the operator projects this
    /// into each workload's Helm values as <c>image.privateRegistry</c>, so
    /// the chart renders the image reference as
    /// <c>{registry}/{repository}:{tag}</c> instead of pulling from
    /// docker.io. Leave empty when the cluster pulls from a public
    /// registry.
    /// </summary>
    public string? ImageRegistry { get; set; }

    /// <summary>
    /// Credentials the operator uses to obtain its own access token for the
    /// Communication Controller's <c>/operatorHub</c> (AB#5062). Optional: an
    /// operator with no client id connects exactly as it always has, without a
    /// token. See <see cref="OperatorAuthenticationOptions"/>.
    /// </summary>
    public OperatorAuthenticationOptions Authentication { get; set; } = new();

    /// <summary>
    /// Cluster-internal service endpoints (Mongo, RabbitMQ, CrateDB) that
    /// workloads need. Each field is optional: only those that are set are
    /// projected into the workload's Helm values at deploy time. Edge
    /// operators typically leave the cloud-side hosts empty and let the
    /// per-workload <c>ValuesYaml</c> supply local equivalents instead.
    /// </summary>
    public ClusterDependenciesOptions ClusterDependencies { get; set; } = new();

    /// <summary>
    /// Cluster-wide ingress defaults (class name, cert-manager issuer, TLS
    /// flag) that the operator injects into every workload chart that exposes
    /// an ingress. Per-workload <c>ValuesYaml</c> or structured overrides can
    /// still override individual annotations.
    /// </summary>
    public IngressDefaultsOptions Ingress { get; set; } = new();

    /// <summary>
    /// Cluster-internal data-store credentials (Mongo + CrateDB) the operator
    /// injects into a workload's Helm values as secret-flagged value
    /// overrides when the workload's Adapter entity opts in via
    /// <c>ReceivesClusterSecrets</c>. The RabbitMQ broker password is NOT in
    /// here — it lives on <see cref="BrokerPassword"/> and goes to every chart
    /// that reads it (<c>WorkloadReconciler.ChartsReadingBrokerPassword</c>),
    /// whatever the opt-in. Pair this with secrets in the
    /// operator's Kubernetes namespace (typically populated by the deployment
    /// pipeline from Vault).
    /// </summary>
    public ClusterSecretsOptions ClusterSecrets { get; set; } = new();

    /// <summary>
    /// IronOCR licence key, projected as the secret-flagged value override
    /// <c>secrets.ironOcrLicenseKey</c> into the workloads whose chart reads it
    /// (AB#5449). Before this the key was a literal in the mesh adapter's source,
    /// so every rotation was a code change and every clone of that repository
    /// carried a live commercial key.
    /// <para>
    /// Cluster-wide rather than per workload because one licence covers the whole
    /// estate — the same reason <see cref="BrokerPassword"/> lives here. Populated
    /// from Vault by the deployment pipeline, exactly like the broker password.
    /// </para>
    /// <para>
    /// 🔴 Unset is a supported state: only <c>PdfOcrExtraction@1</c> needs the key
    /// and most tenants never run OCR, so an adapter deployed without it starts
    /// normally and fails only when a document actually requires OCR. Nothing here
    /// validates it — see <c>MeshAdapterConfiguration.IronOcrLicenseKey</c>.
    /// </para>
    /// </summary>
    public string? IronOcrLicenseKey { get; set; }

    /// <summary>
    /// Dash0 browser-RUM ingest token, injected as the secret-flagged value override
    /// <c>secrets.dash0WebAuthToken</c> into the workloads whose chart reads it. Follows the
    /// <see cref="IronOcrLicenseKey"/> pattern exactly: one token per cluster, populated from
    /// Vault by the deployment pipeline, delivered through the per-release Kubernetes Secret.
    /// <para>
    /// Cluster-wide rather than per workload for a reason that matters here more than it does
    /// for OCR: the tenant apps are operator-deployed, so their Helm values live on the
    /// Application entity, not in git. The alternative — a value override per tenant — would
    /// write the token in clear text into every tenant database and leave each newly
    /// provisioned tenant silently without RUM until someone remembered to add it.
    /// </para>
    /// <para>
    /// 🔴 This token is NOT a confidentiality boundary. A browser-RUM token is served to every
    /// visitor inside the page and is readable in any dev-tools session — it must be created
    /// with the Ingesting permission ONLY. It is handled as a secret here so it does not sit in
    /// a rendered manifest or a tenant database, not because the value stays hidden.
    /// </para>
    /// <para>
    /// Unset is a supported state and the default: the apps treat a missing endpoint or token as
    /// "Dash0 not activated here" and skip SDK initialisation entirely.
    /// </para>
    /// </summary>
    public string? Dash0WebAuthToken { get; set; }

    /// <summary>
    /// Non-secret Dash0 browser-RUM context (ingest URL, dataset, environment) projected into
    /// every workload chart through <see cref="Reconcilers.WorkloadContextValuesBuilder"/>.
    /// Bound from <c>Operator:Dash0</c>.
    /// </summary>
    public Dash0Options Dash0 { get; set; } = new();

    /// <summary>
    /// How the operator invokes <c>helm</c> (AB#5325).
    /// </summary>
    public HelmOptions Helm { get; set; } = new();

    /// <summary>
    ///     Forces the operator's custom-resource watchers into the classic list-and-watch mode (AB#6898)
    ///     from the very first request (<c>OPERATOR__FORCECLASSICWATCH=true</c>).
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         By default the operator starts a watch without a <c>resourceVersion</c>, which the API server
    ///         answers with a consistent read from etcd and therefore needs the optional etcd feature
    ///         <c>RequestWatchProgress</c>. When that feature is off the server refuses every such watch with
    ///         HTTP 500 and the operator would retry the refused request forever. The operator detects this
    ///         refusal on its own and falls back; this switch skips the detour for clusters that are known to
    ///         have the fault.
    ///     </para>
    ///     <para>
    ///         Classic mode starts the watch at <c>resourceVersion=0</c>: the API server replays the current
    ///         state from its watch cache as <c>ADDED</c> events and then streams live changes (and bookmarks),
    ///         without a consistent read from etcd. The initial snapshot may be slightly stale.
    ///     </para>
    /// </remarks>
    public bool ForceClassicWatch { get; set; }
}

/// <summary>
/// Helm invocation behaviour (AB#5325).
/// </summary>
public class HelmOptions
{
    /// <summary>
    /// When true, <c>helm upgrade</c> is given <c>--force-conflicts</c>, so a server-side apply takes
    /// ownership of fields another field manager holds instead of refusing. Default <c>false</c>.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         🔴 <b>Off by default, and that is the decision, not an oversight.</b> The only way a
    ///         foreign manager appears on a workload this operator deploys is a person writing to the
    ///         object directly (<c>kubectl set image</c> / <c>set env</c> / <c>patch</c> all leave one
    ///         behind). Forcing past that overwrites what they set, silently, on every deploy from then
    ///         on — an operator may well want exactly that, but it has to be their call.
    ///     </para>
    ///     <para>
    ///         What it buys: without it such a workload is stuck. Server-side apply refuses, helm's own
    ///         rollback refuses for the same reason, and the release is left in <c>failed</c> state —
    ///         so a retry makes it worse. The alternative remedy needs no option: delete the Deployment
    ///         and let the chart own it again. Both are named in the error
    ///         (<see cref="Helm.HelmFieldOwnershipConflict" />).
    ///     </para>
    ///     <para>
    ///         Never applied to the pre-flight dry run: that asks "would this apply", and forcing its
    ///         way past a conflict would answer a question nobody asked.
    ///     </para>
    /// </remarks>
    public bool ForceConflicts { get; set; }

}

/// <summary>
/// Cluster-level Dash0 browser-RUM settings. Non-secret by construction — the ingest URL and the
/// dataset name are visible in the page's network traffic anyway; the token lives in
/// <see cref="OperatorOptions.Dash0WebAuthToken"/>.
/// </summary>
/// <remarks>
/// Mirrors the <c>services.studio.dash0</c> block the octo-mesh chart already carries for the
/// Refinery Studio, so a cluster configures the same three values in the same shape whether the
/// frontend is deployed by that chart or rolled out as a tenant workload by this operator.
/// </remarks>
public class Dash0Options
{
    /// <summary>
    /// OTLP/HTTP ingress base URL, excluding the <c>/v1/*</c> suffix the web SDK appends — e.g.
    /// <c>https://ingress.europe-west4.gcp.dash0.com</c>. Empty disables RUM for every workload
    /// on this cluster regardless of whether a token is configured.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>Dash0 dataset, e.g. <c>prod-1</c>. May also be encoded in the auth token.</summary>
    public string? Dataset { get; set; }

    /// <summary>
    /// Value reported as the OpenTelemetry <c>deployment.environment</c>. Conventionally the
    /// cluster name, so RUM and backend telemetry from one cluster group together.
    /// </summary>
    public string? Environment { get; set; }
}

/// <summary>
/// Client-credentials configuration the operator authenticates its own
/// <c>/operatorHub</c> connection with (AB#5062).
/// </summary>
/// <remarks>
/// <para>
/// Bound from <c>Operator:Authentication</c>, i.e. <c>OPERATOR__AUTHENTICATION__ISSUERURI</c>,
/// <c>__CLIENTID</c>, <c>__CLIENTSECRET</c>, <c>__TENANTID</c>.
/// </para>
/// <para>
/// 🔴 <b>Every field is optional and the operator starts and connects without them.</b> This is a
/// deliberate compatibility guarantee, not an oversight: the operator is the control plane for
/// all workload management, and every installation in the estate — central and edge — currently
/// runs without any of these keys. A hard requirement here would take the whole fleet down on
/// upgrade, which is precisely the outage this work item exists to prevent. Unconfigured, the
/// operator connects anonymously exactly as before; the controller's <c>/operatorHub</c> gate
/// (AB#5059) must therefore stay in <c>LogOnly</c> until every operator has been given
/// credentials.
/// </para>
/// </remarks>
public class OperatorAuthenticationOptions
{
    /// <summary>
    /// Public issuer URI of the identity service (e.g. <c>https://connect.test-2.mm.cloud</c>).
    /// OIDC discovery runs against it, so it must be the address the identity service itself
    /// issues tokens under — not a cluster-internal service name whose discovery document would
    /// advertise a different issuer than the controller validates against.
    /// </summary>
    public string? IssuerUri { get; set; }

    /// <summary>
    /// Client id of the confidential OAuth client representing this operator. When empty, no
    /// token is acquired and the operator connects unauthenticated (see the remarks on
    /// <see cref="OperatorAuthenticationOptions"/>).
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Client secret for <see cref="ClientId"/>. Supply it through a <c>secretKeyRef</c>-backed
    /// environment variable the same way <c>OPERATOR__BROKERPASSWORD</c> is supplied — never as a
    /// literal in a values file.
    /// </summary>
    public string? ClientSecret { get; set; }

    /// <summary>
    /// The tenant the operator authenticates <b>against</b>, sent as
    /// <c>acr_values=tenant:{TenantId}</c> on the token request.
    /// </summary>
    /// <remarks>
    /// <para>
    /// 🔴 <b>This is a deliberate identity decision, not an address.</b> The operator is
    /// tenant-crossing by construction: one process, one hub connection, every tenant's deployment sites and
    /// workloads. Accordingly <c>/operatorHub</c> is <b>not</b> tenant-scoped — the controller
    /// gates it with <c>SystemCommunicationApiPolicy</c>, which is a plain
    /// <c>scope=octo_api</c> requirement and never asks which tenant the caller belongs to. So the
    /// value here does not decide what the operator may do; it decides which tenant's
    /// <c>ClientStore</c> the identity service resolves <see cref="ClientId"/> in.
    /// </para>
    /// <para>
    /// Set it to the installation's <b>system tenant</b> (<c>OctoSystem</c> by default) and
    /// register the operator's client there. Two reasons, both structural: the operator's
    /// authority is system-level, and pinning it to one of the tenants it manages would let a
    /// tenant delete take the credential of the entire fleet with it — including the credential
    /// needed to tear that very tenant's deployment sites down.
    /// </para>
    /// <para>
    /// ⚠️ <b>Leaving it empty is only safe for a provably unmirrored client (AB#5058).</b> A
    /// <c>client_credentials</c> request without <c>acr_values</c> is refused outright with
    /// <c>invalid_request</c> as soon as the client id is ambiguous — flagged
    /// <c>AutoProvisionInChildTenants</c>, being a mirror itself, or having live
    /// <c>RtClientMirror</c> rows. Since a fleet-wide credential is exactly the kind of client
    /// somebody eventually flags for mirroring, always set this rather than relying on the
    /// unambiguous case holding forever. The operator logs a warning at startup when a client id
    /// is configured without one.
    /// </para>
    /// </remarks>
    public string? TenantId { get; set; }

    /// <summary>
    /// Whether enough is configured to attempt a token request at all. The secret is not part of
    /// the check — a public client has none, and a confidential client with a missing secret must
    /// fail loudly at the token endpoint rather than silently degrade to an anonymous connection
    /// that looks healthy until the gate is armed.
    /// </summary>
    public bool IsEnabled => !string.IsNullOrWhiteSpace(IssuerUri) && !string.IsNullOrWhiteSpace(ClientId);
}

/// <summary>
/// Cluster-internal service hostnames projected into workload Helm values.
/// </summary>
public class ClusterDependenciesOptions
{
    /// <summary>MongoDB connection string (comma-separated host:port list).</summary>
    public string? MongodbHost { get; set; }

    /// <summary>MongoDB replica set name. Optional.</summary>
    public string? MongodbReplicaSet { get; set; }

    /// <summary>RabbitMQ broker hostname (in-cluster service name).</summary>
    public string? RabbitMqHost { get; set; }

    /// <summary>RabbitMQ broker username.</summary>
    public string? RabbitMqUser { get; set; }

    /// <summary>CrateDB hostname (in-cluster service name).</summary>
    public string? StreamDataHost { get; set; }

    /// <summary>CrateDB username.</summary>
    public string? StreamDataUser { get; set; }

    /// <summary>
    /// MongoDB system database holding the tenant registry (Epic AB#4944 instance isolation).
    /// Must match the core services' <c>serviceDefaults.systemDatabaseName</c>: a workload
    /// resolves its tenant through this database, so an instance running on a non-default
    /// system database gets "Tenant '…' does not exist" on every CK-model load without it.
    /// Empty keeps the workload's compiled-in default (<c>OctoSystem</c>).
    /// </summary>
    public string? SystemDatabaseName { get; set; }

    /// <summary>
    /// CrateDB schema instance prefix (AB#4946). Must match the core services'
    /// <c>clusterDependencies.streamDataSchemaInstancePrefix</c> — without it a second
    /// instance's workloads read and write the unprefixed schemas of the first one.
    /// Empty keeps the legacy, unprefixed schema names.
    /// </summary>
    public string? StreamDataSchemaInstancePrefix { get; set; }

    /// <summary>
    /// MongoDB tenant-database prefix (AB#8797). Must match the core services'
    /// <c>clusterDependencies.tenantDatabasePrefix</c> (<c>OCTO_SYSTEM__TENANTDATABASEPREFIX</c>), so every
    /// process of the instance derives and accepts the same tenant database names. Empty keeps the
    /// unprefixed names.
    /// </summary>
    public string? TenantDatabasePrefix { get; set; }
}

/// <summary>
/// Cluster-side credentials the operator can inject into opted-in workloads.
/// </summary>
public class ClusterSecretsOptions
{
    /// <summary>MongoDB user password (the non-admin runtime user).</summary>
    public string? MongodbUserPassword { get; set; }

    /// <summary>MongoDB admin password.</summary>
    public string? MongodbAdminPassword { get; set; }

    /// <summary>CrateDB password for the stream-data user.</summary>
    public string? StreamDataPassword { get; set; }

    /// <summary>
    /// SECRET attribute key ring (AB#5536): key id → base64 32-byte AES-256 key, projected into
    /// the workload as <c>secrets.secretEncryption.keys.&lt;kid&gt;</c> (secret-flagged) and rendered by
    /// the mesh adapter chart as <c>OCTO_SECRETENCRYPTION__KEYS__&lt;kid&gt;</c>. Bound from
    /// <c>OPERATOR__CLUSTERSECRETS__SECRETENCRYPTIONKEYS__&lt;kid&gt;</c>; the key id keeps its case
    /// because it is the id the engine writes into the <c>enc:v2:&lt;kid&gt;:</c> envelope header.
    /// The first key <c>k1</c> is the cluster's existing instance secret (concept AB#5528,
    /// decision 3). Empty entries are skipped.
    /// </summary>
    public Dictionary<string, string> SecretEncryptionKeys { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Key id new SECRET values are encrypted with (<c>SecretEncryption:ActiveKeyId</c>). When unset
    /// and <see cref="SecretEncryptionKeys"/> holds exactly one key, that key is the active one.
    /// </summary>
    public string? SecretEncryptionActiveKeyId { get; set; }

    /// <summary>
    /// Key that decrypts legacy <c>enc:v1:</c> values (<c>SecretEncryption:LegacyV1Key</c>) — the
    /// instance secret those values were written with.
    /// </summary>
    public string? SecretEncryptionLegacyV1Key { get; set; }
}

/// <summary>
/// Ingress defaults projected into workload Helm values.
/// </summary>
public class IngressDefaultsOptions
{
    /// <summary>Annotation prefix of ingress-nginx.</summary>
    public const string NginxAnnotationPrefix = "nginx.ingress.kubernetes.io/";

    /// <summary>Ingress class name (<c>nginx</c>, <c>traefik</c>).</summary>
    public string? ClassName { get; set; }

    /// <summary>
    /// The ingress controller the workload Ingresses are written for (AB#10485): <c>nginx</c> or <c>traefik</c>,
    /// case-insensitive. Empty derives it from <see cref="ClassName"/>: a class name that contains <c>traefik</c>
    /// means Traefik, any other (or none) means ingress-nginx - the same rule as the octo-mesh chart's
    /// <c>ingress.controller</c>. With Traefik, ingress-nginx <see cref="Annotations"/> (prefix
    /// <see cref="NginxAnnotationPrefix"/>) are left out of the workload values, so a cluster that switches the class
    /// does not carry nginx annotations or configuration snippets into Traefik Ingresses. With ingress-nginx, or any
    /// other value, every annotation is projected as before AB#10485.
    /// </summary>
    public string? Controller { get; set; }

    /// <summary>
    /// The controller <see cref="Controller"/> and <see cref="ClassName"/> select: <c>nginx</c>, <c>traefik</c>, or
    /// <c>null</c> for a <see cref="Controller"/> value that names neither.
    /// </summary>
    public string? ResolveController()
    {
        var controller = Controller?.Trim();
        if (string.IsNullOrEmpty(controller))
        {
            return ClassName?.Contains("traefik", StringComparison.OrdinalIgnoreCase) == true ? "traefik" : "nginx";
        }

        if (string.Equals(controller, "nginx", StringComparison.OrdinalIgnoreCase))
        {
            return "nginx";
        }

        return string.Equals(controller, "traefik", StringComparison.OrdinalIgnoreCase) ? "traefik" : null;
    }

    /// <summary>
    /// The annotation prefix whose <see cref="Annotations"/> are left out of the workload values: the ingress-nginx
    /// prefix for Traefik, otherwise <c>null</c> (with ingress-nginx, or an unknown <see cref="Controller"/>, every
    /// annotation is projected exactly as before AB#10485).
    /// </summary>
    public string? ForeignAnnotationPrefix() => ResolveController() == "traefik" ? NginxAnnotationPrefix : null;

    /// <summary>
    /// cert-manager ClusterIssuer name written into the
    /// <c>cert-manager.io/cluster-issuer</c> ingress annotation.
    /// </summary>
    public string? ClusterIssuer { get; set; }

    /// <summary>
    /// When set, projects <c>ingress.tls</c> on the workload values.
    /// Null leaves the chart default in place.
    /// </summary>
    public bool? Tls { get; set; }

    /// <summary>
    /// Additional ingress annotations projected into every workload's
    /// <c>ingress.annotations</c> (e.g. nginx proxy-body-size / timeouts).
    /// Modeled as a list of name/value pairs because annotation keys contain
    /// dots and slashes, which cannot appear in environment-variable names —
    /// the chart binds entries as <c>OPERATOR__INGRESS__ANNOTATIONS__n__NAME</c> /
    /// <c>__VALUE</c>. An entry named like the cluster-issuer annotation wins
    /// over <see cref="ClusterIssuer"/>.
    /// </summary>
    public List<IngressAnnotationOption> Annotations { get; set; } = [];

    /// <summary>
    /// Largest request body of a workload Ingress under Traefik (AB#10485, Tyr's F1), as nginx writes it: digits with an
    /// optional unit <c>k</c>, <c>m</c> or <c>g</c> (1024-based), e.g. <c>25m</c>. Empty takes the value of the
    /// <c>nginx.ingress.kubernetes.io/proxy-body-size</c> entry of <see cref="Annotations"/>, and without one
    /// <c>25m</c>; a malformed value (also <c>0</c>) falls back to <c>25m</c> with a WARN at startup. The operator writes a
    /// Traefik buffering Middleware per workload with this limit and references it from every workload Ingress
    /// (<see cref="Reconcilers.WorkloadTraefikBodyLimit"/>); no workload value can raise it. Not used with ingress-nginx
    /// or while a valid <see cref="IngressOnDemandOptions.ActivatorService"/> setting is in force (a malformed one keeps
    /// the limit).
    /// </summary>
    public string? BodySize { get; set; }

    /// <summary>
    /// Largest part of a workload request body Traefik's buffering Middleware keeps in memory; the rest goes to a temporary
    /// file (AB#10485, Tyr's prod-1 condition 2). Same format as <see cref="BodySize"/>; empty is <c>1m</c>. The value
    /// written is never above the body limit (<c>min(this, BodySize)</c>); a malformed value (also <c>0</c> or a negative
    /// one) falls back to <c>1m</c> with a WARN at startup. Used only where <see cref="BodySize"/> is.
    /// </summary>
    public string? MemRequestBodySize { get; set; }

    /// <summary>
    /// The HTTP activator under Traefik (AB#10485): with <see cref="ResolveController"/> = <c>traefik</c> and
    /// <see cref="IngressOnDemandOptions.ActivatorService"/> set, every workload Ingress runs on the dedicated class
    /// <c>octo-ondemand</c>, which Traefik serves through its ingress-nginx provider, with the activator as
    /// default-backend and the timeouts and body size of these settings. Nothing of it applies with ingress-nginx.
    /// </summary>
    public IngressOnDemandOptions OnDemand { get; set; } = new();
}

/// <summary>
/// Cluster settings of the <c>octo-ondemand</c> Ingress class (AB#10485, see
/// <see cref="IngressDefaultsOptions.OnDemand"/>). They are the only source of the activator Service, the timeouts and
/// the body size of such an Ingress: no workload value can change them, and an <c>octo-ondemand</c> Ingress that carries
/// anything else is refused.
/// </summary>
public class IngressOnDemandOptions
{
    /// <summary>
    /// Name of the communication controller Service in the workload namespace that answers for a workload without a
    /// ready endpoint (the HTTP activator, AB#4923). Empty (the default) leaves the activator off under Traefik.
    /// </summary>
    public string? ActivatorService { get; set; }

    /// <summary>Seconds Traefik waits for an answer (<c>proxy-read-timeout</c>); above the wake budget.</summary>
    public string ProxyReadTimeout { get; set; } = "600";

    /// <summary>Seconds Traefik waits while sending the request (<c>proxy-send-timeout</c>).</summary>
    public string ProxySendTimeout { get; set; } = "600";

    /// <summary>Largest request body (<c>proxy-body-size</c>, e.g. <c>300m</c>).</summary>
    public string ProxyBodySize { get; set; } = "300m";
}

/// <summary>
/// A single ingress annotation name/value pair (see
/// <see cref="IngressDefaultsOptions.Annotations"/>).
/// </summary>
public class IngressAnnotationOption
{
    /// <summary>Annotation key, e.g. <c>nginx.ingress.kubernetes.io/proxy-body-size</c>.</summary>
    public string? Name { get; set; }

    /// <summary>Annotation value, e.g. <c>25m</c>.</summary>
    public string? Value { get; set; }
}
