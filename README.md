# OctoMesh Communication Operator

The Communication Operator is a Kubernetes operator that manages Helm-based mesh workload deployments. It watches `DeploymentSite` custom resources and runs `helm upgrade --install` / `helm uninstall` for each Adapter and Application managed by the pool, driven by events the Communication Controller fires on the `/operatorHub` SignalR channel.

The operator supports both **edge deployment** (running on remote edge clusters connecting to a central controller) and **central deployment** (running alongside the Communication Controller in the same cluster, where CRs are auto-created on tenant creation).

## Configuration

The operator can be configured via environment variables:

| Variable | Description | Default |
|----------|-------------|---------|
| `OPERATOR__AUTOMANAGEDEPLOYMENTSITES` | Auto-create and auto-delete DeploymentSite CRs when the controller broadcasts a deployed or undeployed site | `false` |
| `OPERATOR__WATCHNAMESPACE` | Restricts the CR watcher to a single namespace. Required when multiple operator instances share one cluster (e.g. edge devices running one operator per target controller) so they don't race on each other's CRs. Leave empty to watch all namespaces. | _(empty — watch all)_ |
| `OPERATOR__FORCECLASSICWATCH` | Starts the `DeploymentSite` watcher in classic mode (`resourceVersion=0` without bookmarks, served from the API server's watch cache; the cluster refuses bookmarks on a 0/empty resourceVersion) from the first request. The operator switches to this mode on its own, once and with a WARN, when the API server refuses the default watch with `the required storage feature RequestWatchProgress is disabled`; set this only to skip that detour on a cluster known to have the fault. | `false` |
| `OPERATOR__DEPLOYMENTSITENAMESPACE` | Namespace where auto-created CRs and per-tenant broker secrets live. Helm releases of tenant workloads go to the same namespace; adapter pools go to the platform namespace. | `octo` |
| `OPERATOR__PLATFORMNAMESPACE` | Namespace the workloads of an adapter pool are deployed into. Empty resolves to `OPERATOR__DEPLOYMENTSITENAMESPACE`, which owner-reference garbage collection requires; a distinct namespace moves the release there and disables the owner reference. | _(empty)_ |
| `OPERATOR__DEPLOYMENTSITEREGISTRATIONRETRYSECONDS` | Cadence of the retry loop for deployment-site registrations that did not go through while the connection stayed alive, and the first back-off step (1x, 2x, 4x … per failed retry). Fractional values allowed; `<= 0` disables the loop. | `2` |
| `OPERATOR__DEPLOYMENTSITEREGISTRATIONRETRYMAXSECONDS` | Upper bound of the per-site back-off of that retry loop (a site the controller keeps rejecting, e.g. of a deleted tenant). | `960` |
| `OPERATOR__WORKLOADCOMMANDCONCURRENCY` | Workload commands (deploy, undeploy, scale) of different helm releases that run at the same time; commands of one release always run one after the other. One slot is kept for workloads of new deployment sites. Values below 1 count as 1. | `4` |
| `OPERATOR__COMMUNICATIONCONTROLLERURI` | SignalR endpoint of the Communication Controller (`/operatorHub`). Required in central **and** edge mode: without it the operator never registers its deployment sites. | _(required)_ |
| `OPERATOR__WORKLOADCOMMUNICATIONCONTROLLERURI` | Controller URI projected into every deployed workload's Helm values. Empty projects `OPERATOR__COMMUNICATIONCONTROLLERURI`. Set it when the operator needs an address the workloads cannot use (for example a host-run controller reachable only through a pod `hostAlias`). | _(empty)_ |
| `OPERATOR__INSTANCEPREFIX` | Instance prefix forwarded to workload pods via the Helm chart values | _(none)_ |
| `OCTO_WORKLOADALLOWLIST__MODE` | Workload allow-list (AB#10274 piece C): `Audit` logs what `Enforce` would refuse; `Enforce` refuses a deploy whose repository or rendered manifest breaks the list. Same variables as the communication controller; see [docs/configuration.md](docs/configuration.md#workload-allow-list). Any other value stops the start. | `Audit` |
| `OCTO_WORKLOADALLOWLIST__HELMREPOSITORIES__<n>` / `__IMAGEREGISTRIES__<n>` / `__CLUSTERSCOPEDCHARTS__<n>__REPOSITORYURL` + `__CHARTNAME` | The allowed Helm repositories, image registries (registry/namespace prefixes) and charts that may render cluster-scoped objects. | _(empty)_ |
| `OCTO_WORKLOADALLOWLIST__CLUSTERSECRETTENANTIMAGES__<n>__TENANTID` + `__REPOSITORY` | Per tenant the image repository its workloads with cluster secrets may name as `image.repository`: a path without host, or with a host that is an image registry entry without a path while `OPERATOR__IMAGEREGISTRY` is empty; see [docs/configuration.md](docs/configuration.md#workload-allow-list). An invalid entry stops the start. | _(empty)_ |
| `OPERATOR__IMAGEREGISTRY` | Private container registry the cluster pulls workload images from, projected into each workload as `image.privateRegistry`. Leave empty when the cluster pulls from a public registry. | _(none)_ |
| `OPERATOR__IRONOCRLICENSEKEY` | IronOCR licence key, injected as the secret-flagged `secrets.ironOcrLicenseKey` into the charts that read it (today the mesh adapter). Supply via `secretKeyRef`. Unset is supported: OCR then fails only when a document needs it. | _(none)_ |
| `OPERATOR__DASH0WEBAUTHTOKEN` | Dash0 browser-RUM ingest token, injected as the secret-flagged `secrets.dash0WebAuthToken` into the browser frontend charts. Create it with the Ingesting permission only: browsers see this value. | _(none)_ |
| `OPERATOR__DASH0__ENDPOINT` / `__DATASET` / `__ENVIRONMENT` | Non-secret Dash0 browser-RUM context, projected into every workload as `dash0.*`. | _(none)_ |
| `OPERATOR__HELM__FORCECONFLICTS` | Adds `--force-conflicts` to `helm upgrade`, so a server-side apply takes ownership of fields held by another field manager instead of refusing. Only a hand-written `kubectl set …` / `kubectl patch` creates such a manager, and forcing past it overwrites those values on every deploy from then on — so this stays off unless an operator decides otherwise. The other remedy needs no flag: delete the Deployment and let the chart own it again. Never applied to the `--dry-run=server` pre-flight. | `false` |
| `OPERATOR__ADAPTERIGNORECERTIFICATEVALIDATION` | Forwarded to workload pods via the Helm chart values (dev only) | `false` |
| `OPERATOR__BROKERHOST` | RabbitMQ host for workload pods | _(required when AutoManageDeploymentSites=true)_ |
| `OPERATOR__BROKERVIRTUALHOST` | RabbitMQ virtual host | `/` |
| `OPERATOR__BROKERPORT` | RabbitMQ port | `5672` |
| `OPERATOR__BROKERUSER` | RabbitMQ username for broker secrets | _(required when AutoManageDeploymentSites=true)_ |
| `OPERATOR__BROKERPASSWORD` | RabbitMQ password for broker secrets | _(required when AutoManageDeploymentSites=true)_ |
| `OPERATOR__ROOTCACERTIFICATE` | PEM-encoded root CA certificate (chain) the operator's own pod trusts (chart value `secrets.rootCa`, forwarded here from the chart's `{fullname}-ca` Secret). When set, injected as a plain-string `secrets.rootCa` value into every deployed workload, unconditionally — see below. | _(none)_ |
| `OPERATOR__REPORTINGSERVICEURI` | Cluster-internal URI of the reporting service. Projected into each workload's Helm values as `reportingServiceUri`. | _(none)_ |
| `OPERATOR__ASSETREPOSITORYSERVICEURI` | Base URI of the asset repository services the adapters reach (AB#9563). Projected into each workload's Helm values as `assetRepositoryServiceUri`, which the mesh adapter chart renders as `OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI`; its `DeployPipeline@1` node then deploys through the CK method `System.Communication/Pipeline.Deploy-1` instead of the REST call. Lowest layer: a per-adapter ValueOverride (Path `assetRepositoryServiceUri`) still wins. Empty = nothing projected, the REST call stays; a value that breaks the asset repository rule is not projected either: https unless the host is cluster-internal (`<service>.<namespace>.svc.cluster.local`, lower-case labels, the first starting with a letter; a bare service name and a short `*.svc` name are refused, they can resolve off-cluster through the DNS search domains), because the adapters send their service-account token there; the host has only letters, digits, `.` and `-` with an optional numeric port, no user info, query, fragment or blank, the scheme in lower case (AB#10404, the rule of the operator chart, octo-helm-core #56); the operator then logs one WARN at startup without the value. Residual risk the URL cannot close: every name with fewer than `ndots` (5) dots, `<service>.<namespace>.svc.cluster.local` included, is first tried with the search domains of the pod and the node, also for an existing Service, so a search domain with a wildcard record can answer before the cluster DNS; an ExternalName Service under that name points at an external host. Prefer https; a cluster domain other than `cluster.local` needs https. Setting or changing it changes the desired state of every workload, so the next reconciliation redeploys each workload of the cluster once. | _(none)_ |
| `OPERATOR__LLMGATEWAYURL` | Base URL of the AI service's central-key LLM gateway on this cluster. Projected into each workload's Helm values as `llmGatewayUrl`, the cluster default the mesh adapter renders as `OCTO_ADAPTER__LLMGATEWAYURL`. Lowest layer: a per-adapter ValueOverride (Path `llmGatewayUrl`) still wins. Set only where the gateway is open; empty = nothing projected, the central-key path fails closed. A value that is not an absolute http(s) URL without user info, query or fragment (the form the adapter accepts) is not projected either. Setting or changing it changes the desired state of every workload, so the next reconciliation redeploys each workload of the cluster once. | _(none)_ |
| `OPERATOR__DEFAULTWRITEMODE` | Mode of the runtime engine's default writer rule (octo-construction-kit-engine `DataPermissions:DefaultWriters:Mode`) in the workloads of this cluster: `Off`, `AuditOnly` or `Enforce`. Projected into each workload's Helm values as `dataPermissions.defaultWriteMode`, which the engine adapters render as `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE`. The engine adapters are the charts in `WorkloadContextValuesBuilder.ChartsReadingMinimumWriteMode`: `octo-mesh-adapter` and `octo-eda-adapter` (the EDA adapter hosts the engine through the mesh-adapter SDK; its chart renders the modes only from the release that adds them on, so release that chart before this operator, else an EDA workload under an `Enforce` bound is refused). It is also every engine adapter's lower bound (`--set dataPermissions.minimumWriteMode`, beats every values file): a per-adapter ValueOverride (Path `dataPermissions.defaultWriteMode`) may raise the mode (Off < AuditOnly < Enforce), never lower it, so the cluster value is the only roll-back lever. The operator proves the bound on the dry run: a rendered engine adapter that runs a lower mode, or no mode under an `Enforce` bound (a pinned chart version without the writer modes, an EDA chart without them), is refused before any secret or install (`WorkloadWriteModeBound`). A refusal leaves the running revision untouched: an adapter on a pinned chart without the writer modes keeps running its earlier revision (engine default AuditOnly) until its workload is changed, so check the workloads' deploy errors after switching a cluster to `Enforce`. The check judges the main containers of every pod in the manifest, in a list and in the hooks, whatever object carries it, and every variable the adapter binds to the setting; what it does not judge is in [What the mode checks judge](docs/reconcilers.md#what-the-mode-checks-judge). Empty or any other value = no mode projected, the adapter keeps the engine default `AuditOnly`, lower bound `AuditOnly`. Set it to the same mode as the core services of the cluster. Setting or changing it changes the desired state of every workload, so the next reconciliation redeploys each workload of the cluster once. | _(none)_ |
| `OPERATOR__TYPEROLESMODE` | Mode of the runtime engine's per-type writer sets (octo-construction-kit-engine `DataPermissions:DefaultWriters:TypeRolesMode`; e.g. the deploy-deciding System.Communication types need `CommunicationManagement` or `TenantManagement`) in the workloads of this cluster: `Off`, `AuditOnly` or `Enforce`. Projected into every workload as `dataPermissions.typeRolesMode` and passed to every engine adapter (`octo-mesh-adapter`, `octo-eda-adapter`) as the lower bound `--set dataPermissions.minimumTypeRolesMode`, which a per-adapter ValueOverride may raise, never lower; after the dry run the rendered release must carry `OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE` at least at the bound, or the deploy is refused before any secret or install (bound `AuditOnly`: a container without the variable passes, an explicit `Off` is refused; bound `Enforce`: every container must carry `Enforce`). Empty (default) projects nothing and passes no bound, and the rendered release is checked against the floor `AuditOnly`: no workload changes. Setting or changing it changes the desired state of every workload of the cluster, so the next reconciliation redeploys each once. Any other value is taken as `Enforce` (fail closed) with one WARN at startup. Known limitation (as for `OPERATOR__DEFAULTWRITEMODE`): the check reads the rendered variable, not the adapter image version - an image built before the engine knew the setting ignores the setting. Chart value `operator.typeRolesMode` (octo-helm-core). | _(none)_ |
| `OPERATOR__RUNTIMEREADGUARDMODE` | Mode of the node read guard of the adapters on this cluster (octo-construction-kit-engine `RuntimeReadGuard:Mode`, read by the mesh adapter's node reads): `Off`, `Warn` or `Enforce`. Projected into every workload's Helm values as `runtimeReadGuard.mode` (lowest layer), which the adapter charts render as `OCTO_RUNTIMEREADGUARD__MODE`, and passed to the charts in `WorkloadContextValuesBuilder.ChartsReadingMinimumReadMode` (`octo-mesh-adapter`, `octo-eda-adapter`) as the lower bound `--set runtimeReadGuard.minimumMode`: a per-adapter ValueOverride (Path `runtimeReadGuard.mode`) may raise the mode (Off < Warn < Enforce), never lower it, so the cluster value is the only roll-back lever. Other charts get no `--set`. The operator proves the bound on the dry run: a rendered adapter whose container runs a lower mode (the engine reads the value case-insensitively and runs any other text as `Warn`), takes it from `valueFrom`/`envFrom`, or runs no mode under an `Enforce` bound (a chart version that does not read `runtimeReadGuard.minimumMode` yet) is refused before any secret or install; the running revision stays untouched, so release the adapter charts before a cluster switches to `Enforce`. Empty (default) or any other value projects nothing and passes no bound: the adapters keep their chart default `Warn` and no workload changes. Setting or changing it changes the desired state of every workload, so the next reconciliation redeploys each once. Chart value `operator.runtimeReadGuardMode` (octo-helm-core). | _(none)_ |
| `OPERATOR__MCPSERVERALLOWLIST` | The MCP servers the mesh adapters of this cluster may send a service-account or delegated caller token to (`McpToolCall@1`, `LlmQuery@1`, `AnthropicAiQuery@1`): base URLs separated by comma, semicolon or white space, e.g. `https://mcp.example.com`. Passed to every workload of the charts in `WorkloadContextValuesBuilder.ChartsReadingMcpServerAllowList` (`octo-mesh-adapter`) as `--set mcpServerAllowList`, **also when it is empty**, so neither a workload's ValuesYaml nor a ValueOverride (Path `mcpServerAllowList`) can set the list. A mesh adapter release whose rendered `OCTO_ADAPTER__MCPSERVERALLOWLIST` is missing (a chart before the variable), differs from this value or uses `valueFrom` is refused before any secret or install. Other adapters that host the MCP nodes (such as `octo-eda-adapter`) get no `--set`; the adapter SDK reads the list only from that variable, so they send no MCP token. The dry run of **every** workload is judged too: any container env entry whose name .NET configuration binds to the same key (`OCTO_ADAPTER__MCPSERVERALLOWLIST` in any case, with `__` or `:`) must carry exactly this value as a literal, so no chart can render a list of its own. Charts that host the MCP nodes (`octo-mesh-adapter`, `octo-eda-adapter`) may not read `envFrom`; any other chart may, unless a ConfigMap or Secret of the same release carries the key (a source outside the release is not judged). **Exception to the chart version a reconciliation keeps:** a reconciliation of an unpinned mesh adapter normally lands on the installed chart version; when that version does not render the cluster's list, or renders a text the operator cannot read and so cannot prove it, the operator resolves the newest chart instead and judges that one. So the first reconciliation after the operator upgrade moves every unpinned mesh adapter to the newest chart. A workload pinned to an older chart is still refused until it moves. Not judged (known limitation): an `image.tag` override with an adapter image older than the list, which ignores the variable, and the points in [What the mode checks judge](docs/reconcilers.md#what-the-mode-checks-judge). The adapter checks each entry (https only, plain http only on loopback). Empty (default): the adapters send no such token to any MCP server - `McpToolCall@1` fails, the two LLM nodes run without MCP tools. The value is part of the desired state of every mesh adapter, so the first reconciliation after an operator upgrade redeploys each mesh adapter once, and so does a change of the value. Chart value `operator.mcpServerAllowList` (octo-helm-core). | _(none)_ |
| `OPERATOR__RUNTIMEREADGUARDDEFAULTTAKE` / `OPERATOR__RUNTIMEREADGUARDMAXRESULTTAKE` | Cluster default of the node read cap: the take of a node read without take / the largest take a node read may have. Projected into every workload as `runtimeReadGuard.defaultTake` / `runtimeReadGuard.maxResultTake` (lowest layer: a per-adapter ValueOverride may still set other caps). A whole number from 1; unset or anything below 1 projects nothing (the adapters cap nothing). Setting or changing it redeploys every workload once. Chart values `operator.runtimeReadGuardDefaultTake` / `operator.runtimeReadGuardMaxResultTake`. | _(none)_ |
| `OPERATOR__AUTHURI` | Public URI of the identity service issuing the access tokens secured trigger nodes accept. Projected into each workload's Helm values as `authUri`. Must be the public issuer address, not a cluster-internal service name — the adapter compares it against the token's `iss` claim. | _(none)_ |
| `OPERATOR__ADDITIONALVALIDISSUERS__<n>` | Additional token issuer values workloads accept on top of `OPERATOR__AUTHURI` (split-horizon setups). Projected into each workload's Helm values as the `additionalValidIssuers` list; the adapter chart renders them as `OCTO_ADAPTER__ADDITIONALVALIDISSUERS__<n>`, widening only the issuer string comparison (signing keys still come from the authority's discovery document). Needed where callers mint tokens under a different host name than the one workloads reach the identity service by — e.g. the local kind dev cluster: `authUri=https://host.docker.internal:5003` while tokens are minted via `https://localhost:5003/`. | _(none)_ |
| `OPERATOR__AUTHENTICATION__ISSUERURI` | Public issuer URI of the identity service the operator obtains its **own** access token from, for the `/operatorHub` connection. Optional — see [Operator hub authentication](#operator-hub-authentication). | _(none)_ |
| `OPERATOR__AUTHENTICATION__CLIENTID` | Client id of the confidential OAuth client representing this operator. Empty ⇒ the operator connects without a token, exactly as before. | _(none)_ |
| `OPERATOR__AUTHENTICATION__CLIENTSECRET` | Client secret for that client. Supply via `secretKeyRef`, like `OPERATOR__BROKERPASSWORD`. | _(none)_ |
| `OPERATOR__AUTHENTICATION__TENANTID` | Tenant the operator authenticates **against** (`acr_values=tenant:…`). Set it to the installation's **system tenant** (`OctoSystem` by default). | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__MONGODBHOST` | MongoDB connection string projected into workload `clusterDependencies.mongodbHost`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__MONGODBREPLICASET` | MongoDB replica-set name projected into workload `clusterDependencies.mongodbReplicaSet`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__RABBITMQHOST` | RabbitMQ host projected into workload `clusterDependencies.rabbitMqHost`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__RABBITMQUSER` | RabbitMQ user projected into workload `clusterDependencies.rabbitMqUser`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__STREAMDATAHOST` | CrateDB host projected into workload `clusterDependencies.streamDataHost`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__STREAMDATAUSER` | CrateDB user projected into workload `clusterDependencies.streamDataUser`. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__SYSTEMDATABASENAME` | System database name of the instance, projected into every workload. Must mirror the core services of the same instance; empty on a single-instance cluster. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__STREAMDATASCHEMAINSTANCEPREFIX` | CrateDB schema prefix of the instance, projected into every workload. Must mirror the core services; empty on a single-instance cluster. | _(none)_ |
| `OPERATOR__CLUSTERDEPENDENCIES__TENANTDATABASEPREFIX` | MongoDB tenant-database prefix of the instance, projected as `clusterDependencies.tenantDatabasePrefix`. Must mirror the core services. | _(none)_ |
| `OPERATOR__INGRESS__CLASSNAME` | Ingress class projected into workload `ingress.className`. | _(none)_ |
| `OPERATOR__INGRESS__CONTROLLER` | Ingress controller the workload Ingresses are written for: `nginx` or `traefik` (AB#10485). Empty derives it from the class name: one that contains `traefik` means Traefik. With Traefik, `nginx.ingress.kubernetes.io/*` entries of `OPERATOR__INGRESS__ANNOTATIONS` are left out of the workload values; with ingress-nginx or an unknown value every annotation is projected as before. The operator chart renders it always (`operator.ingress.controller`, else derived from `operator.ingress.className`). Under Traefik the HTTP activator's `default-backend` is left out too unless `OPERATOR__INGRESS__ONDEMAND__ACTIVATORSERVICE` is set; startup WARNs name an unknown value and the left-out annotations. | _(derived)_ |
| `OPERATOR__INGRESS__ONDEMAND__ACTIVATORSERVICE` | HTTP activator under Traefik (AB#10485): name of the communication controller Service in the workload namespace. Set (with controller `traefik`), every ingress-enabled workload runs on the Ingress class `octo-ondemand` with the activator as `default-backend` and the pinned timeouts and body size below, applied after the workload's own values; an `octo-ondemand` Ingress with any other nginx/Traefik/legacy-class annotation, `spec.defaultBackend` or a resource backend is refused. No effect with ingress-nginx. See [configuration](docs/configuration.md). | _(none: activator off under Traefik)_ |
| `OPERATOR__INGRESS__ONDEMAND__PROXYREADTIMEOUT` / `__PROXYSENDTIMEOUT` / `__PROXYBODYSIZE` | Pinned `proxy-read-timeout`, `proxy-send-timeout` (whole seconds) and `proxy-body-size` of an `octo-ondemand` Ingress. A malformed value turns the activator off and refuses every `octo-ondemand` Ingress (startup WARN names the setting). | `600` / `600` / `300m` |
| `OPERATOR__INGRESS__BODYSIZE` | Largest request body of a workload Ingress under Traefik without the activator (AB#10485), e.g. `25m`. The operator writes a Traefik buffering Middleware `<release>-body-size` per workload with this limit, `memRequestBodyBytes` (see `OPERATOR__INGRESS__MEMREQUESTBODYSIZE`) and `disableResponseBuffer: true` (responses stream), pins the Ingress' `router.middlewares` annotation to it and refuses a workload whose rendered Ingress lacks it (also any other rendered Traefik object such as `IngressRouteTCP`/`UDP` or a Middleware, a Gateway API route, and every Ingress while `OPERATOR__INGRESS__CLASSNAME` is empty); no workload value raises it. Needs RBAC on `middlewares.traefik.io` in the workload namespace: chart value `operator.ingress.middlewareNamespaces` for namespaces other than the deployment site namespace (a 403 fails the deploy and names it). No effect with ingress-nginx. See [configuration](docs/configuration.md). | _(the `proxy-body-size` entry of `OPERATOR__INGRESS__ANNOTATIONS`, else `25m`)_ |
| `OPERATOR__INGRESS__MEMREQUESTBODYSIZE` | Largest part of a workload request body the Traefik body-size Middleware keeps in memory (AB#10485, Tyr's prod-1 condition 2), same format as `OPERATOR__INGRESS__BODYSIZE`; the rest goes to a temporary file. Written as `memRequestBodyBytes` = `min(this, body limit)`; `0`, a negative or a malformed value falls back to `1m` (startup WARN names the setting, never the value). The Traefik CRDs must know `memRequestBodyBytes` and `disableResponseBuffer`, or the API server drops them silently: [read-back check](docs/configuration.md#traefik-middleware-read-back-check). No effect with ingress-nginx. | `1m` |
| `OPERATOR__INGRESS__CLUSTERISSUER` | cert-manager ClusterIssuer projected into workload `ingress.annotations["cert-manager.io/cluster-issuer"]`. | _(none)_ |
| `OPERATOR__INGRESS__TLS` | TLS flag projected into workload `ingress.tls`. Leave unset to keep the chart default. | _(unset)_ |
| `OPERATOR__INGRESS__ANNOTATIONS__<n>__NAME` / `__VALUE` | Additional ingress annotations projected into workload `ingress.annotations` (indexed name/value pairs because annotation keys contain dots/slashes, e.g. `nginx.ingress.kubernetes.io/proxy-body-size`). An entry named like the cluster-issuer annotation overrides `OPERATOR__INGRESS__CLUSTERISSUER`. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__MONGODBUSERPASSWORD` | MongoDB user password injected as secret-flagged override `secrets.databaseUser` when the workload's `ReceivesClusterSecrets` flag is true. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__MONGODBADMINPASSWORD` | MongoDB admin password injected as `secrets.databaseAdmin` when the flag is true. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__STREAMDATAPASSWORD` | CrateDB password injected as `secrets.streamDataPassword` when the flag is true. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__SECRETENCRYPTIONKEYS__<kid>` | SECRET attribute key ring, one variable per key id (lowercase, e.g. `..._KEYS__k1`); injected as `secrets.secretEncryption.keys.<kid>` when the flag is true. `k1` is the cluster's instance secret. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__SECRETENCRYPTIONACTIVEKEYID` | Active key id, injected as plain `secrets.secretEncryption.activeKeyId`. Unset with exactly one key = that key. | _(none)_ |
| `OPERATOR__CLUSTERSECRETS__SECRETENCRYPTIONLEGACYV1KEY` | Key for legacy `enc:v1:` values (the instance secret), injected as `secrets.secretEncryption.legacyV1Key`. | _(none)_ |

The cluster-dependency, reporting-URI and ingress fields are all optional. Each value that is set is injected into every deployed workload's Helm values as the **lowest** precedence layer — the workload's own `ValuesYaml` and structured overrides win over it. Edge operators typically leave the cloud-side dependency hosts empty so per-workload values supply edge-local equivalents.

The `ClusterSecrets.*` settings are different: they are injected only when the workload itself opts in via the `ReceivesClusterSecrets` flag on its CK Adapter entity. They appear in the rendered manifest as `valueFrom.secretKeyRef` envelopes pointing at the operator-managed Secret of the release, not as plain values. That Secret gets a new random name with every deploy, so a deploy of such a workload restarts its pods (see [docs/reconcilers.md](docs/reconcilers.md#operator-secret-of-a-workload-with-cluster-secrets)). The adapter chart's `secrets.*` paths must accept both plaintext strings (legacy) and `valueFrom` maps — see the `octo-mesh.secretEnv` helper in `octo-mesh-adapter` / `octo-eda-adapter` chart templates.

The SECRET attribute key ring (`ClusterSecrets.SecretEncryptionKeys` / `SecretEncryptionActiveKeyId` / `SecretEncryptionLegacyV1Key`) uses the same `ReceivesClusterSecrets` gate. It is injected as `secrets.secretEncryption.keys.<kid>` (secret-flagged, emitted in ordinal kid order so reconciles stay stable), `secrets.secretEncryption.activeKeyId` (plain) and `secrets.secretEncryption.legacyV1Key` (secret-flagged). The kid keeps its case through configuration binding (`OPERATOR__CLUSTERSECRETS__SECRETENCRYPTIONKEYS__k1`). The operator chart derives the ring from `operator.clusterSecrets.instanceSecretKey` (key id `k1`).

`BrokerPassword` and `RootCaCertificate` do not depend on `ReceivesClusterSecrets`. `BrokerPassword` goes only to the charts that read it (`WorkloadReconciler.ChartsReadingBrokerPassword`); a workload that gets it may set only the value keys listed in [docs/reconcilers.md](docs/reconcilers.md#value-keys-of-a-workload-with-cluster-secrets). `RootCaCertificate` goes to every workload, because on private-CA clusters each one needs the TLS trust anchor the operator itself was given. `BrokerPassword` still renders as a `valueFrom.secretKeyRef` envelope like the gated secrets above; `RootCaCertificate` is the one exception that renders as a plain string at `secrets.rootCa` — the workload chart's own root-CA handling `b64enc`s the value directly and requires a literal, not a `valueFrom` map.

For central deployment the operator creates one broker secret per deployment site (`brokerusername` / `brokerpassword` from `BrokerUser` / `BrokerPassword`) and injects `BrokerPassword` as `secrets.rabbitmq` into the workloads whose chart reads it; it receives its deployment-site and workload events over the `/operatorHub` connection, not over RabbitMQ.

### Operator hub authentication

The operator can present a client-credentials access token on its `/operatorHub` connection to the
Communication Controller. It is acquired at startup and refreshed for the lifetime of the process,
and the SDK reads it on every (re)connect.

**Configuring it is optional and the default is the previous behaviour.** With no
`OPERATOR__AUTHENTICATION__CLIENTID` the operator starts and connects anonymously, precisely as
every installation does today. This is deliberate: the operator is the control plane for all
workload management, so a hard requirement would take the whole fleet down on upgrade.

```yaml
Operator:
  Authentication:
    IssuerUri: https://identity.example.com   # public issuer, not a cluster-internal name
    ClientId: octo-communication-operator
    ClientSecret: <from a secretKeyRef>
    TenantId: OctoSystem                          # the system tenant — see below
```

**Which tenant, and why it matters.** The operator is tenant-crossing: one process, one connection,
every tenant's deployment sites. `/operatorHub` is correspondingly *not* tenant-scoped — the controller gates it
with `SystemCommunicationApiPolicy`, a plain `scope=octo_api` requirement that never asks which
tenant the caller belongs to. `TenantId` therefore does not decide what the operator may do; it
decides which tenant's `ClientStore` the identity service resolves `ClientId` in. Register the
operator's client in the **system tenant** and name it here. Pinning the credential to one of the
managed tenants would let a tenant delete take the whole fleet's credential with it — including the
credential needed to tear that tenant's own deployment sites down.

Omitting `TenantId` is only safe for a client that is provably unmirrored: a
`client_credentials` request without `acr_values` is refused with `invalid_request` as soon as the
client id is ambiguous (flagged `AutoProvisionInChildTenants`, a mirror itself, or with live mirror
rows). Always set it. The operator logs a warning at startup when a client id is configured without
one.

**Token renewal.** An established SignalR connection is authorized once, at connect time, and the
controller does not set `CloseOnAuthenticationExpiration` — so an expiring token does not drop a live
connection. The exposure is the *re*connect, which happens routinely (controller rollout, node drain,
network blip, SDK watchdog). `OperatorAccessTokenService` therefore replaces the token five minutes
before its own expiry; a failed acquisition retries every 30 seconds and keeps the previous token in
the meantime.

**Rollout order.** The controller's `/operatorHub` gate ships in `LogOnly`. Roll operators
with credentials out **first**, read the controller's `LogOnly` warnings until no operator connection
is listed as failing the policy any more, and only then set
`OCTO_OPERATORHUBAUTHORIZATION__MODE=Enforce` on the controller. Arming it earlier disconnects every
operator that has not been given a credential yet — central and edge alike — leaving all deployment sites
unregistered and no workload deploys.

## Getting started as developer

Install kind (see for full documentation [here](https://kind.sigs.k8s.io/docs/user/quick-start/))

On macOS via Homebrew:
```bash
brew install kind
```

On Windows via Chocolatey (https://chocolatey.org/packages/kind)
```pwsh
choco install kind
```

On Windows via Winget (https://github.com/microsoft/winget-pkgs/tree/master/manifests/k/Kubernetes/kind)
```pwsh
winget install Kubernetes.kind
```

Create a cluster:
```bash
./src/scripts/Create-KindTestCluster.ps1
```

Connect to the cluster:
```bash
kubectl cluster-info --context kind-kind
```

Install the CRDs (located in the `octo-helm` repository):
```bash
cd ~/meshmakers/octo-helm/src 
helm install --namespace octo-operator-system --create-namespace octo-mesh-crds ./octo-mesh-crds/
```

No source edits are needed for the dev webhook endpoint. In DEBUG/DEBUGL
builds the operator picks the first non-loopback IPv4 address of the host
at startup and generates a self-signed TLS cert + KubeOps webhook
configuration against it. The chosen address is logged on the first line:

```
INFO Dev webhook endpoint: https://192.168.x.y:6001
```

To override (multi-NIC hosts, VPN-only setups), set either of:

- `Operator:DevWebhookHost` and `Operator:DevWebhookPort` in
  `src/CommunicationOperator/appsettings.Development.json`
- `OCTO_OPERATOR__DEVWEBHOOKHOST` and `OCTO_OPERATOR__DEVWEBHOOKPORT`
  environment variables

Run the operator in debug mode

Apply the secret and the deployment site to create a first communication:
```bash
kubectl create ns octo   # skip if it already exists
kubectl -n octo apply -f ./src/scripts/test-cluster-secret-local.yaml
kubectl -n octo apply -f ./src/scripts/test-cluster-deployment-site-local.yaml
```


## During development


# Generate CRD and deployment files
Run it from the project directory `src/CommunicationOperator`; the output goes to the local `config/` folder.
```bash
dotnet kubeops g op meshmakers-octo-communication-operator ./CommunicationOperator.csproj --out config --clear-out
```
The shipped CRD is the `octo-mesh-crds` chart of `octo-helm-core`
(`src/octo-mesh-crds/templates/deploymentsites_octo-mesh_meshmakers_io.yaml`); merge the regenerated spec into it and keep the `helm.sh/resource-policy: keep` annotation, which the generator does not emit (without it Helm may delete the CRD and every `DeploymentSite` with it).

## Tests

Unit tests live in `tests/CommunicationOperator.Tests/` and use **TUnit** with **NSubstitute** for mocking, matching the convention of the sibling `octo-communication-controller-services` repository.

Build the solution and run the test suite:

```bash
# Canonical (same as Azure Pipeline):
dotnet test --solution Octo.CommunicationOperator.sln -c DebugL -- --report-trx --report-trx-filename test-results.trx

# Quick form during development:
dotnet build Octo.CommunicationOperator.sln -c DebugL
dotnet run --project tests/CommunicationOperator.Tests/CommunicationOperator.Tests.csproj -c DebugL --no-build
```

The test runner is opted into Microsoft.Testing.Platform via `global.json` at the repo root. See `AGENTS.md` and `docs/build-test-ci.md` for details about the .NET 10 / MTP arguments.

