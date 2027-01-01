using System.Text;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The HTTP activator under Traefik (AB#10485, option a with guard). Traefik serves the dedicated Ingress class
///     <see cref="ClassName" /> through its ingress-nginx provider, which honours <c>nginx.ingress.kubernetes.io/*</c>
///     annotations - including dangerous ones such as <c>auth-url</c>, <c>server-alias</c> or a <c>default-backend</c>
///     to another Service. The invariant: an Ingress of that class carries only the four annotations of
///     <see cref="PinnedAnnotations" /> with the values of the operator's cluster settings, and no workload value can
///     change its class, backend or annotations. Its path backends name only Services the same release renders, never
///     the activator Service, a Service of another release or one of the platform. A missing namespace on either side
///     means the release namespace; the Ingress lies in the release namespace, and so does every Service it names. Such a
///     Service is a <c>v1</c> Service with a selector that carries <c>app.kubernetes.io/instance</c> with the release
///     name, and not of type <c>ExternalName</c>. No release - with or without such an Ingress - renders Endpoints or
///     EndpointSlice objects that could point a Service elsewhere, or claims another release's instance value for its
///     pods (O10, O11).
///     <list type="number">
///         <item>
///             <see cref="PinnedValuesYaml" />: a values file the operator applies after the workload's ValuesYaml and
///             ValueOverrides. It sets <c>ingress.className</c> and the pinned annotations, and nulls every other
///             activator-relevant annotation the chart itself sets by default (helm deletes a key a later layer nulls
///             only when the chart's defaults hold it).
///         </item>
///         <item>
///             <see cref="Violations" />: the check of the dry-run manifest. Anything a workload value adds (helm cannot
///             delete a key only a workload layer holds) refuses the deploy instead of being dropped silently.
///         </item>
///     </list>
///     The cluster's ValidatingAdmissionPolicy of the operator chart pins the same content server-side.
/// </summary>
public static class WorkloadOnDemandIngress
{
    /// <summary>The Ingress class Traefik's ingress-nginx provider serves for the activator.</summary>
    public const string ClassName = "octo-ondemand";

    /// <summary>The <c>spec.controller</c> of an IngressClass Traefik's ingress-nginx provider serves.</summary>
    public const string ControllerClass = "meshmakers.io/octo-ondemand";

    /// <summary>The ingress-nginx annotation naming the activator Service.</summary>
    public const string DefaultBackendAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "default-backend";

    /// <summary>The pinned read timeout annotation.</summary>
    public const string ReadTimeoutAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "proxy-read-timeout";

    /// <summary>The pinned send timeout annotation.</summary>
    public const string SendTimeoutAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "proxy-send-timeout";

    /// <summary>The pinned body size annotation.</summary>
    public const string BodySizeAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "proxy-body-size";

    /// <summary>The legacy class annotation (before <c>spec.ingressClassName</c>).</summary>
    public const string LegacyClassAnnotation = "kubernetes.io/ingress.class";

    /// <summary>Annotation prefix of Traefik's own Kubernetes Ingress provider.</summary>
    public const string TraefikAnnotationPrefix = "traefik.ingress.kubernetes.io/";

    private static readonly Regex ServiceName = new("^[a-z]([-a-z0-9]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex Seconds = new("^[1-9][0-9]{0,4}$", RegexOptions.CultureInvariant);
    private static readonly Regex BodySize = new("^[1-9][0-9]{0,5}[kmg]?$", RegexOptions.CultureInvariant);

    /// <summary>The label a release's pods and its path Services' selectors carry with the release name.</summary>
    public const string InstanceLabel = "app.kubernetes.io/instance";

    /// <summary>
    ///     The shape of a release name of this operator, <c>{tenant}-{workloadRtId}</c> with the 24 hex digits of the
    ///     runtime id (<see cref="WorkloadReconciler" /> ReleaseName). A name truncated to helm's limit has another shape.
    /// </summary>
    private static readonly Regex ReleaseShape = new("^[a-z0-9][-a-z0-9]*-[0-9a-f]{24}$", RegexOptions.CultureInvariant);

    /// <summary>The pinned annotations of an <see cref="ClassName" /> Ingress, by name.</summary>
    public sealed record Settings(string ActivatorService, string ReadTimeout, string SendTimeout, string BodySize)
    {
        /// <summary>The four annotations and their values.</summary>
        public IReadOnlyDictionary<string, string> PinnedAnnotations => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DefaultBackendAnnotation] = ActivatorService,
            [ReadTimeoutAnnotation] = ReadTimeout,
            [SendTimeoutAnnotation] = SendTimeout,
            [BodySizeAnnotation] = BodySize,
        };
    }

    /// <summary>
    ///     The settings in force: <c>null</c> unless the controller is Traefik and the activator Service is set. With a
    ///     malformed value (Service name, timeout or body size) also <c>null</c>, so every <see cref="ClassName" />
    ///     Ingress is refused (fail closed); <see cref="Problem" /> names the value.
    /// </summary>
    public static Settings? Resolve(IngressDefaultsOptions ingress)
    {
        if (ingress.ResolveController() != "traefik" || string.IsNullOrWhiteSpace(ingress.OnDemand.ActivatorService))
        {
            return null;
        }

        return Problem(ingress) is null
            ? new Settings(ingress.OnDemand.ActivatorService!.Trim(), ingress.OnDemand.ProxyReadTimeout.Trim(),
                ingress.OnDemand.ProxySendTimeout.Trim(), ingress.OnDemand.ProxyBodySize.Trim())
            : null;
    }

    /// <summary>The first malformed onDemand setting (name only, the values are cluster config), or <c>null</c>.</summary>
    public static string? Problem(IngressDefaultsOptions ingress)
    {
        var onDemand = ingress.OnDemand;
        if (string.IsNullOrWhiteSpace(onDemand.ActivatorService))
        {
            return null;
        }

        if (!ServiceName.IsMatch(onDemand.ActivatorService.Trim()))
        {
            return "Operator:Ingress:OnDemand:ActivatorService is no Service name (RFC 1035 label)";
        }

        if (!Seconds.IsMatch(onDemand.ProxyReadTimeout?.Trim() ?? string.Empty))
        {
            return "Operator:Ingress:OnDemand:ProxyReadTimeout is no whole number of seconds";
        }

        if (!Seconds.IsMatch(onDemand.ProxySendTimeout?.Trim() ?? string.Empty))
        {
            return "Operator:Ingress:OnDemand:ProxySendTimeout is no whole number of seconds";
        }

        return BodySize.IsMatch(onDemand.ProxyBodySize?.Trim() ?? string.Empty)
            ? null
            : "Operator:Ingress:OnDemand:ProxyBodySize is no size such as 300m";
    }

    /// <summary>
    ///     True for an annotation an <see cref="ClassName" /> Ingress may not carry unless pinned: every ingress-nginx and
    ///     Traefik annotation and the legacy class annotation, compared without case and surrounding blanks.
    /// </summary>
    internal static bool IsGuardedAnnotation(string name)
    {
        var key = name.Trim();
        return key.StartsWith(IngressDefaultsOptions.NginxAnnotationPrefix, StringComparison.OrdinalIgnoreCase) ||
               key.StartsWith(TraefikAnnotationPrefix, StringComparison.OrdinalIgnoreCase) ||
               key.Equals(LegacyClassAnnotation, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    ///     The values file applied after every workload layer, or <c>null</c> when the activator is off or the chart's
    ///     default values have no <c>ingress</c> mapping (then nothing is passed, so a chart with a strict values schema
    ///     and no Ingress keeps rendering; an <see cref="ClassName" /> Ingress it renders anyway is refused by
    ///     <see cref="Violations" />).
    /// </summary>
    /// <param name="settings">The settings in force (<see cref="Resolve" />).</param>
    /// <param name="chartDefaultValues">The chart's own <c>values.yaml</c> (<c>helm show values</c>).</param>
    public static string? PinnedValuesYaml(Settings? settings, string? chartDefaultValues)
    {
        if (settings is null || ChartIngress(chartDefaultValues) is not { } chartIngress)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append("ingress:\n");
        builder.Append("  className: ").Append(Quoted(ClassName)).Append('\n');
        builder.Append("  annotations:\n");
        foreach (var (name, value) in settings.PinnedAnnotations)
        {
            builder.Append("    ").Append(Quoted(name)).Append(": ").Append(Quoted(value)).Append('\n');
        }

        var pinned = settings.PinnedAnnotations;
        var defaults = Child(chartIngress, "annotations") as YamlMappingNode;
        foreach (var name in DefaultAnnotationNames(defaults).Where(IsGuardedAnnotation)
                     .Where(name => !pinned.ContainsKey(name)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            builder.Append("    ").Append(Quoted(name)).Append(": null\n");
        }

        return builder.ToString();
    }

    /// <summary>
    ///     Every Ingress (and IngressClass) of the rendered release - manifest and hooks - that breaks the invariant, by
    ///     object and annotation name; values are never quoted. Empty when none. Judged for every cluster: an
    ///     <see cref="ClassName" /> Ingress is refused outright while <paramref name="settings" /> is <c>null</c>.
    /// </summary>
    /// <param name="rendered">What the dry run rendered.</param>
    /// <param name="settings">The cluster's activator settings; <c>null</c> without the activator under Traefik.</param>
    /// <param name="releaseNamespace">
    ///     The namespace helm installs the release into (<c>-n</c>): an object without <c>metadata.namespace</c> lands
    ///     there (O7).
    /// </param>
    /// <param name="release">
    ///     The helm release name (<c>{tenant}-{workloadRtId}</c>): the <c>app.kubernetes.io/instance</c> value a path
    ///     Service selects on and the only release-shaped instance value the release's objects may carry (O11).
    /// </param>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, Settings? settings,
        string releaseNamespace, string release)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(release);
        var violations = new List<string>();
        if (rendered is null)
        {
            return violations;
        }

        var roots = WorkloadSecretReferences.Documents(rendered.Manifest, "the rendered manifest", violations);
        // The Services a path backend may name: those of the release's manifest. A hook's Service is not counted, as
        // helm deletes it by its hook policy and the Ingress would then route to whatever takes the name.
        var releaseServices = ServiceNames(roots, releaseNamespace, release);
        var hookRoots = WorkloadSecretReferences.HookDocuments(rendered, violations).ToList();
        var hookObjects = hookRoots.SelectMany(RenderedManifestDocuments.CreatedObjects).ToList();
        roots.AddRange(hookRoots);
        var objects = roots.SelectMany(RenderedManifestDocuments.CreatedObjects).ToList();
        foreach (var obj in objects)
        {
            switch (Scalar(obj, "kind"))
            {
                case "Ingress":
                    violations.AddRange(IngressViolations(obj, settings, releaseNamespace, release, releaseServices));
                    break;
                case "IngressClass":
                    violations.AddRange(IngressClassViolations(obj));
                    break;
            }
        }

        // O8/O10: no release renders Endpoints or an EndpointSlice, in the manifest or in a hook, whatever its
        // apiVersion and whether or not it has an octo-ondemand Ingress itself. An EndpointSlice labelled
        // kubernetes.io/service-name: <a Service of another release> adds addresses to that Service, so a second release
        // in the same site namespace could route the on-demand path of the first one to a platform or foreign workload.
        foreach (var obj in objects.Where(obj => IsEndpointsKind(Scalar(obj, "kind"))))
        {
            violations.Add($"{Shown(obj)} is an Endpoints or EndpointSlice object, which no workload may render");
        }

        // O11: no release claims the app.kubernetes.io/instance value of another release, so the pods of a path
        // Service, which selects on its own release's value, are always that release's.
        violations.AddRange(ForeignInstanceViolations(objects, release));

        if (objects.Any(obj => Scalar(obj, "kind") == "Ingress" && UsesOnDemandClass(obj)))
        {
            // A hook Service replaces a manifest Service of its name (helm deletes a hook object by name before it
            // creates it), so a hook could swap the path's selector Service for an ExternalName or selectorless one.
            // Such a release renders no Service in a hook, whatever its apiVersion.
            foreach (var obj in hookObjects.Where(obj =>
                         Scalar(obj, "kind") is { } kind && kind.Trim().Equals("Service", StringComparison.OrdinalIgnoreCase)))
            {
                violations.Add($"{Shown(obj)} is a Service in a hook of a release with an {ClassName} Ingress, which " +
                               "may render Services only in its manifest");
            }
        }

        return violations;
    }

    /// <summary>
    ///     O11: every map key <see cref="InstanceLabel" /> anywhere in the release's objects (pod and pod-template labels,
    ///     selectors) whose value has the shape of a release name (<see cref="ReleaseShape" />) is the release's own name
    ///     or begins with it and a hyphen. Other values (a chart's <c>fullnameOverride</c>, the platform's release names)
    ///     cannot be a release of this operator and pass; a value that is no text is refused (fail closed). Values come
    ///     from workload values and are not quoted.
    /// </summary>
    private static IEnumerable<string> ForeignInstanceViolations(IEnumerable<YamlMappingNode> objects, string release)
    {
        foreach (var obj in objects)
        {
            foreach (var mapping in RenderedManifestTrees.Mappings(obj))
            {
                if (Child(mapping, InstanceLabel) is not { } value)
                {
                    continue;
                }

                if (value is not YamlScalarNode { Value: var text })
                {
                    yield return $"{Shown(obj)} carries {InstanceLabel} with a value that is no text";
                    continue;
                }

                if (text is not null && ReleaseShape.IsMatch(text) && text != release &&
                    !text.StartsWith(release + "-", StringComparison.Ordinal))
                {
                    yield return $"{Shown(obj)} carries {InstanceLabel} with the name of another release";
                }
            }
        }
    }

    private static bool IsEndpointsKind(string? kind) =>
        kind is not null && (kind.Trim().Equals("Endpoints", StringComparison.OrdinalIgnoreCase) ||
                             kind.Trim().Equals("EndpointSlice", StringComparison.OrdinalIgnoreCase));

    /// <summary>True when the Ingress names <see cref="ClassName" /> in its spec or through the legacy annotation.</summary>
    private static bool UsesOnDemandClass(YamlMappingNode ingress)
    {
        var metadata = Child(ingress, "metadata") as YamlMappingNode;
        var annotations = metadata is null ? null : Child(metadata, "annotations") as YamlMappingNode;
        var spec = Child(ingress, "spec") as YamlMappingNode;
        var specClass = spec is null ? null : Child(spec, "ingressClassName");
        // An ingressClassName that is no text is refused by IngressViolations; here it counts, fail closed.
        return specClass is not null and not YamlScalarNode ||
               IsOnDemandClass((specClass as YamlScalarNode)?.Value) ||
               (annotations?.Children.Any(entry =>
                   entry.Key is YamlScalarNode { Value: { } key } &&
                   key.Trim().Equals(LegacyClassAnnotation, StringComparison.OrdinalIgnoreCase) &&
                   IsOnDemandClass((entry.Value as YamlScalarNode)?.Value)) ?? false);
    }

    private static IEnumerable<string> IngressViolations(YamlMappingNode ingress, Settings? settings,
        string releaseNamespace, string release, IReadOnlyCollection<RenderedService> releaseServices)
    {
        var name = Shown(ingress);
        var metadata = Child(ingress, "metadata") as YamlMappingNode;
        var annotations = metadata is null ? null : Child(metadata, "annotations") as YamlMappingNode;
        var spec = Child(ingress, "spec") as YamlMappingNode;

        var legacyClass = annotations?.Children
            .Where(entry => entry.Key is YamlScalarNode { Value: { } key } && key.Trim().Equals(LegacyClassAnnotation,
                StringComparison.OrdinalIgnoreCase))
            .Select(entry => (entry.Value as YamlScalarNode)?.Value)
            .ToList() ?? [];
        if (legacyClass.Any(value => IsOnDemandClass(value)))
        {
            yield return $"{name} names the class {ClassName} through the legacy annotation {LegacyClassAnnotation}";
        }

        var specClass = spec is null ? null : Child(spec, "ingressClassName");
        if (specClass is not null and not YamlScalarNode)
        {
            yield return $"{name} has an ingressClassName that is no text";
            yield break;
        }

        if (!IsOnDemandClass((specClass as YamlScalarNode)?.Value) && !legacyClass.Any(value => IsOnDemandClass(value)))
        {
            yield break;
        }

        if (settings is null)
        {
            yield return $"{name} uses the class {ClassName}, but this cluster has no activator under Traefik " +
                         "(Operator:Ingress:OnDemand), so no workload may use it";
            yield break;
        }

        // O7: the Ingress lies in the release namespace; one with another explicit namespace is refused.
        var ingressNamespace = ResolvedNamespace(metadata is null ? null : Child(metadata, "namespace"), releaseNamespace);
        if (ingressNamespace != releaseNamespace)
        {
            yield return $"{name} is rendered in another namespace than the release";
        }

        // O11: a release whose name lost the shape of {tenant}-{workloadRtId} (truncated to helm's limit) is not
        // protected by the instance rule of every other release, so it may not use the class (fail closed).
        if (!ReleaseShape.IsMatch(release))
        {
            yield return $"{name} belongs to a release whose name is not of the form <tenant>-<workload id> " +
                         "(truncated), which may not use the class";
        }

        var pinned = settings.PinnedAnnotations;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (keyNode, valueNode) in annotations?.Children ??
                                             Enumerable.Empty<KeyValuePair<YamlNode, YamlNode>>())
        {
            if (keyNode is not YamlScalarNode { Value: { } key })
            {
                yield return $"{name} has an annotation key that is no text";
                continue;
            }

            if (valueNode is not YamlScalarNode)
            {
                // A nested map (a dotted ValueOverride path such as ingress.annotations.nginx.ingress...) or a secret
                // reference is no annotation at all; refused rather than left to the API server.
                yield return $"{name} carries the annotation {key} with a value that is no text";
                continue;
            }

            if (pinned.TryGetValue(key, out var expected))
            {
                seen.Add(key);
                if (valueNode is not YamlScalarNode { Value: var value } || value != expected)
                {
                    yield return $"{name} carries {key} with another value than the cluster's onDemand setting";
                }

                continue;
            }

            if (IsGuardedAnnotation(key))
            {
                yield return $"{name} carries the annotation {key}, which an {ClassName} Ingress may not carry";
            }
        }

        foreach (var missing in pinned.Keys.Where(key => !seen.Contains(key)))
        {
            yield return $"{name} lacks the annotation {missing}";
        }

        if (spec is not null && Child(spec, "defaultBackend") is not null)
        {
            yield return $"{name} has a spec.defaultBackend";
        }

        if (spec is not null && RenderedManifestTrees.Mappings(spec).Any(mapping => Child(mapping, "resource") is not null))
        {
            yield return $"{name} has a resource backend";
        }

        foreach (var violation in PathBackendViolations(name, spec, ingressNamespace, settings, releaseServices))
        {
            yield return violation;
        }
    }

    /// <summary>
    ///     O3 (Tyr F1): every <c>spec.rules[].http.paths[].backend</c> names a Service the same release renders, by
    ///     <c>backend.service.name</c>, and never the activator Service. Anything else - a Service of another release, of
    ///     the platform, a path without a Service, a structure that is no list or map - is refused (fail closed). The
    ///     Service counts only in the Ingress's resolved namespace (O7), and only as a <c>v1</c> Service with a selector
    ///     that is not of type <c>ExternalName</c> (O8, O9) and that selects on the release's instance value (O11); every
    ///     Service of that name and namespace must qualify (O12).
    /// </summary>
    private static IEnumerable<string> PathBackendViolations(string name, YamlMappingNode? spec,
        string? ingressNamespace, Settings settings, IReadOnlyCollection<RenderedService> releaseServices)
    {
        var rules = spec is null ? null : Child(spec, "rules");
        if (rules is null)
        {
            yield break;
        }

        if (rules is not YamlSequenceNode ruleList)
        {
            yield return $"{name} has spec.rules that are no list";
            yield break;
        }

        foreach (var rule in ruleList.Children)
        {
            if (rule is not YamlMappingNode ruleMapping)
            {
                yield return $"{name} has a rule that is no map";
                continue;
            }

            var http = Child(ruleMapping, "http");
            if (http is null)
            {
                // A host-only rule is served by the default backend, which is the pinned activator annotation.
                continue;
            }

            if (http is not YamlMappingNode httpMapping || Child(httpMapping, "paths") is not YamlSequenceNode paths)
            {
                yield return $"{name} has a rule whose http.paths is no list";
                continue;
            }

            foreach (var path in paths.Children)
            {
                var backend = path is YamlMappingNode pathMapping ? Child(pathMapping, "backend") as YamlMappingNode : null;
                var service = backend is null ? null : Child(backend, "service") as YamlMappingNode;
                var serviceName = service is null ? null : Scalar(service, "name");
                if (string.IsNullOrEmpty(serviceName))
                {
                    yield return $"{name} has a path whose backend names no Service";
                    continue;
                }

                if (serviceName == settings.ActivatorService)
                {
                    yield return $"{name} routes a path to the activator Service, which only the default-backend may name";
                    continue;
                }

                var matches = releaseServices
                    .Where(rendered => rendered.Name == serviceName && rendered.Namespace == ingressNamespace).ToList();
                if (matches.Count == 0)
                {
                    // The Service name comes from workload values; like every value it is not quoted.
                    yield return $"{name} routes a path to a Service this release does not render";
                    continue;
                }

                if (matches.Any(rendered => rendered.IsExternalName))
                {
                    yield return $"{name} routes a path to a Service of type ExternalName";
                }

                if (matches.Any(rendered => !rendered.HasSelector))
                {
                    yield return $"{name} routes a path to a Service without a selector";
                }
                else if (matches.Any(rendered => !rendered.SelectsOwnInstance))
                {
                    // O11: a selector without the release's instance value could match pods of another release or of
                    // the platform in the shared site namespace.
                    yield return $"{name} routes a path to a Service whose selector does not carry {InstanceLabel} " +
                                 "with the release name";
                }
            }
        }
    }

    /// <summary>
    ///     The Services of the release's manifest: only <c>apiVersion: v1</c>, <c>kind: Service</c> (O9; a custom
    ///     resource of kind Service is none), each with its resolved namespace (O7), its type and whether it has a
    ///     selector (O8).
    /// </summary>
    private static List<RenderedService> ServiceNames(IEnumerable<YamlNode> roots, string releaseNamespace,
        string release)
    {
        var services = new List<RenderedService>();
        foreach (var obj in roots.SelectMany(RenderedManifestDocuments.CreatedObjects))
        {
            if (Scalar(obj, "apiVersion") == "v1" && Scalar(obj, "kind") == "Service" &&
                Child(obj, "metadata") is YamlMappingNode metadata &&
                Scalar(metadata, "name") is { Length: > 0 } serviceName)
            {
                var spec = Child(obj, "spec") as YamlMappingNode;
                var type = spec is null ? null : Child(spec, "type");
                var selector = spec is null ? null : Child(spec, "selector");
                services.Add(new RenderedService(ResolvedNamespace(Child(metadata, "namespace"), releaseNamespace),
                    serviceName,
                    // A type that is no text is judged like ExternalName: fail closed.
                    IsExternalName: type is not null &&
                                    (type is not YamlScalarNode { Value: { } typeText } ||
                                     typeText.Trim().Equals("ExternalName", StringComparison.OrdinalIgnoreCase)),
                    HasSelector: selector is YamlMappingNode { Children.Count: > 0 },
                    SelectsOwnInstance: selector is YamlMappingNode selectorMapping &&
                                        Scalar(selectorMapping, InstanceLabel) == release));
            }
        }

        return services;
    }

    /// <summary>
    ///     The namespace an object lands in: its explicit <c>metadata.namespace</c>, or the release namespace when it has
    ///     none (an empty value or a plain YAML null too, as helm and the API server treat it). A namespace that is no text resolves to no
    ///     namespace, so it never equals the release namespace (fail closed).
    /// </summary>
    private static string? ResolvedNamespace(YamlNode? namespaceNode, string releaseNamespace) => namespaceNode switch
    {
        null => releaseNamespace,
        YamlScalarNode { Value: var value } when string.IsNullOrEmpty(value) => releaseNamespace,
        // The plain YAML null forms (namespace: ~, namespace: null) are unset too; a quoted "null" is a name.
        YamlScalarNode { Style: YamlDotNet.Core.ScalarStyle.Plain, Value: "~" or "null" or "Null" or "NULL" } =>
            releaseNamespace,
        YamlScalarNode { Value: var value } => value,
        _ => null,
    };

    /// <summary>A v1 Service of the release's manifest, for the path backend check.</summary>
    private sealed record RenderedService(string? Namespace, string Name, bool IsExternalName, bool HasSelector,
        bool SelectsOwnInstance);

    private static IEnumerable<string> IngressClassViolations(YamlMappingNode ingressClass)
    {
        var spec = Child(ingressClass, "spec") as YamlMappingNode;
        var controller = spec is null ? null : Scalar(spec, "controller");
        var metadata = Child(ingressClass, "metadata") as YamlMappingNode;
        var className = metadata is null ? null : Scalar(metadata, "name");
        if (IsOnDemandClass(className) ||
            (controller is not null && controller.Trim().Equals(ControllerClass, StringComparison.OrdinalIgnoreCase)))
        {
            yield return $"{Shown(ingressClass)} is an IngressClass of the activator ({ClassName} / {ControllerClass}), " +
                         "which no workload may render";
        }
    }

    private static bool IsOnDemandClass(string? value) =>
        value is not null && value.Trim().Equals(ClassName, StringComparison.OrdinalIgnoreCase);

    internal static YamlMappingNode? ChartIngress(string? chartDefaultValues)
    {
        if (string.IsNullOrWhiteSpace(chartDefaultValues))
        {
            return null;
        }

        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(chartDefaultValues));
            return stream.Documents.FirstOrDefault()?.RootNode is YamlMappingNode root
                ? Child(root, "ingress") as YamlMappingNode
                : null;
        }
        catch (YamlDotNet.Core.YamlException)
        {
            return null;
        }
    }

    private static IEnumerable<string> DefaultAnnotationNames(YamlMappingNode? defaults) =>
        defaults?.Children.Keys.OfType<YamlScalarNode>().Select(key => key.Value).OfType<string>() ?? [];

    private static string Quoted(string text) =>
        "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Shown(YamlMappingNode obj) =>
        $"{Scalar(obj, "kind")}/{(Child(obj, "metadata") is YamlMappingNode metadata ? Scalar(metadata, "name") : null)}";
}

/// <summary>An Ingress of the workload breaks the invariant of the <c>octo-ondemand</c> class (AB#10485).</summary>
public sealed class WorkloadOnDemandIngressException(string message) : Exception(message);
