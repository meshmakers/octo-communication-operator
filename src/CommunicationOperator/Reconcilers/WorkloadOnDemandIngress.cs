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
///     the activator Service, a Service of another release or one of the platform.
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
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, Settings? settings)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            return violations;
        }

        var roots = WorkloadSecretReferences.Documents(rendered.Manifest, "the rendered manifest", violations);
        // The Services a path backend may name: those of the release's manifest. A hook's Service is not counted, as
        // helm deletes it by its hook policy and the Ingress would then route to whatever takes the name.
        var releaseServices = ServiceNames(roots);
        roots.AddRange(WorkloadSecretReferences.HookDocuments(rendered, violations));
        foreach (var obj in roots.SelectMany(RenderedManifestDocuments.CreatedObjects))
        {
            switch (Scalar(obj, "kind"))
            {
                case "Ingress":
                    violations.AddRange(IngressViolations(obj, settings, releaseServices));
                    break;
                case "IngressClass":
                    violations.AddRange(IngressClassViolations(obj));
                    break;
            }
        }

        return violations;
    }

    private static IEnumerable<string> IngressViolations(YamlMappingNode ingress, Settings? settings,
        IReadOnlyCollection<(string? Namespace, string Name)> releaseServices)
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

        var ingressNamespace = metadata is null ? null : Scalar(metadata, "namespace");
        foreach (var violation in PathBackendViolations(name, spec, ingressNamespace, settings, releaseServices))
        {
            yield return violation;
        }
    }

    /// <summary>
    ///     O3 (Tyr F1): every <c>spec.rules[].http.paths[].backend</c> names a Service the same release renders, by
    ///     <c>backend.service.name</c>, and never the activator Service. Anything else - a Service of another release, of
    ///     the platform, a path without a Service, a structure that is no list or map - is refused (fail closed).
    /// </summary>
    private static IEnumerable<string> PathBackendViolations(string name, YamlMappingNode? spec,
        string? ingressNamespace, Settings settings, IReadOnlyCollection<(string? Namespace, string Name)> releaseServices)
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

                if (!releaseServices.Any(rendered => rendered.Name == serviceName &&
                                                     (rendered.Namespace is null || ingressNamespace is null ||
                                                      rendered.Namespace == ingressNamespace)))
                {
                    // The Service name comes from workload values; like every value it is not quoted.
                    yield return $"{name} routes a path to a Service this release does not render";
                }
            }
        }
    }

    private static List<(string? Namespace, string Name)> ServiceNames(IEnumerable<YamlNode> roots)
    {
        var names = new List<(string? Namespace, string Name)>();
        foreach (var obj in roots.SelectMany(RenderedManifestDocuments.CreatedObjects))
        {
            if (Scalar(obj, "kind") == "Service" && Child(obj, "metadata") is YamlMappingNode metadata &&
                Scalar(metadata, "name") is { Length: > 0 } serviceName)
            {
                names.Add((Scalar(metadata, "namespace"), serviceName));
            }
        }

        return names;
    }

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

    private static YamlMappingNode? ChartIngress(string? chartDefaultValues)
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
