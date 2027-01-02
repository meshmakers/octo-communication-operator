using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using YamlDotNet.RepresentationModel;
using static Meshmakers.Octo.Communication.Operator.Reconcilers.RenderedManifestKeys;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     The request body limit of the workload Ingresses under Traefik (AB#10485, Tyr's follow-up F1). Under ingress-nginx
///     the cluster's <c>nginx.ingress.kubernetes.io/proxy-body-size</c> annotation limited every workload; Traefik ignores
///     it, and the operator leaves it out there. Instead, for every workload:
///     <list type="bullet">
///         <item>
///             the operator writes a Traefik <c>Middleware</c> <c>{release}-body-size</c> into the release namespace
///             (buffering with <c>maxRequestBodyBytes</c> = the cluster's body size, <c>memRequestBodyBytes</c> =
///             <c>min(Operator:Ingress:MemRequestBodySize, body size)</c> and <c>disableResponseBuffer: true</c>, so
///             responses stream and a request body holds at most that much memory),
///             with the annotation <c>kubernetes.io/ingress.class</c>, before helm installs the Ingress;
///         </item>
///         <item>
///             its own values file, after every workload layer, pins <c>traefik.ingress.kubernetes.io/router.middlewares</c>
///             to that Middleware;
///         </item>
///         <item>
///             the check of the dry-run render refuses any Ingress that does not reference it or uses another class, any
///             IngressRoute route without it, every other rendered Traefik object (IngressRouteTCP/UDP, Middleware,
///             TLSOption, ServersTransport, ...), any Gateway API route, and every Ingress while the cluster sets no class.
///         </item>
///     </list>
///     Invariant: under Traefik no workload Ingress is served without the cluster's body limit, and no workload value can
///     raise it - only <c>Operator:Ingress:BodySize</c> can; every Middleware the operator writes streams responses
///     (<c>disableResponseBuffer: true</c>) and keeps at most <c>memRequestBodyBytes</c> (never above the limit) of a
///     request in memory. The Traefik CRDs must know both fields, or the API server prunes them silently. Nothing of it applies with ingress-nginx or while a valid HTTP
///     activator setting is in force (<see cref="IngressOnDemandOptions.ActivatorService" />; a malformed one keeps the
///     limit): then every workload Ingress the operator pins runs on the class <c>octo-ondemand</c>, whose body size
///     <see cref="WorkloadOnDemandIngress" /> pins.
/// </summary>
public static class WorkloadTraefikBodyLimit
{
    /// <summary>The body size when the cluster configures none (the nginx value of every cluster before Traefik).</summary>
    public const string DefaultBodySize = "25m";

    /// <summary>API group of Traefik's CRDs (Traefik v3).</summary>
    public const string MiddlewareGroup = "traefik.io";

    /// <summary>API version of the Middleware CRD.</summary>
    public const string MiddlewareVersion = "v1alpha1";

    /// <summary>Plural of the Middleware CRD.</summary>
    public const string MiddlewarePlural = "middlewares";

    /// <summary>The Ingress annotation of Traefik's Kubernetes Ingress provider that names the router's middlewares.</summary>
    public const string RouterMiddlewaresAnnotation = WorkloadOnDemandIngress.TraefikAnnotationPrefix + "router.middlewares";

    /// <summary>The legacy class annotation the Middleware carries, as Traefik's CRD provider filters on it.</summary>
    public const string IngressClassAnnotation = WorkloadOnDemandIngress.LegacyClassAnnotation;

    /// <summary>The nginx annotation the body size is taken from when <see cref="IngressDefaultsOptions.BodySize" /> is unset.</summary>
    public const string NginxBodySizeAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "proxy-body-size";

    /// <summary>Name of the operator's values file that pins <see cref="RouterMiddlewaresAnnotation" />.</summary>
    public const string ValuesFileName = "values-traefik-body-size.yaml";

    private const string NameSuffix = "-body-size";

    /// <summary>A size as nginx writes it: 1-6 digits, optional unit k, m or g (1024-based); 0 (no limit) is none.</summary>
    private static readonly Regex Size = new("^([1-9][0-9]{0,5})([kmg]?)$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The in-memory part of a buffered request body when the cluster configures none (Traefik's own default).</summary>
    public const string DefaultMemRequestBodySize = "1m";

    /// <summary>The limit in force for the workloads of the cluster.</summary>
    /// <param name="BodySize">The size as configured, e.g. <c>25m</c>.</param>
    /// <param name="MaxRequestBodyBytes">The same in bytes.</param>
    /// <param name="IngressClass">The cluster's Ingress class, or <c>null</c> when it sets none.</param>
    /// <param name="MemRequestBodyBytes">
    ///     Bytes of a request body Traefik keeps in memory before it spills to a temporary file; never above
    ///     <paramref name="MaxRequestBodyBytes" />.
    /// </param>
    public sealed record Settings(string BodySize, long MaxRequestBodyBytes, string? IngressClass,
        long MemRequestBodyBytes);

    /// <summary>
    ///     The settings in force: <c>null</c> unless the controller is Traefik and the HTTP activator is not in force (a
    ///     malformed activator setting keeps the limit: the activator is off then, and its Ingresses are refused).
    ///     The size is <see cref="IngressDefaultsOptions.BodySize" />, else the cluster's nginx <c>proxy-body-size</c>
    ///     annotation, else <see cref="DefaultBodySize" />; a malformed value falls back to the default (fail closed: the
    ///     limit stays, <see cref="Problem" /> names the value for the startup WARN).
    /// </summary>
    public static Settings? Resolve(IngressDefaultsOptions ingress)
    {
        if (ingress.ResolveController() != "traefik" || WorkloadOnDemandIngress.Resolve(ingress) is not null)
        {
            return null;
        }

        var configured = ConfiguredBodySize(ingress);
        var bodySize = ParseBytes(configured) is null ? DefaultBodySize : configured!.Trim();
        var className = string.IsNullOrWhiteSpace(ingress.ClassName) ? null : ingress.ClassName.Trim();
        var maxBytes = ParseBytes(bodySize)!.Value;
        // Fail closed: a malformed, 0 or negative in-memory size takes the default, and the value never exceeds the limit.
        var memBytes = ParseBytes(ingress.MemRequestBodySize) ?? ParseBytes(DefaultMemRequestBodySize)!.Value;
        return new Settings(bodySize, maxBytes, className, Math.Min(memBytes, maxBytes));
    }

    /// <summary>
    ///     The malformed <see cref="IngressDefaultsOptions.MemRequestBodySize" /> setting (name only), or <c>null</c>. Only
    ///     under Traefik without a working activator, like <see cref="Problem" />.
    /// </summary>
    public static string? MemProblem(IngressDefaultsOptions ingress)
    {
        if (ingress.ResolveController() != "traefik" || WorkloadOnDemandIngress.Resolve(ingress) is not null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(ingress.MemRequestBodySize) || ParseBytes(ingress.MemRequestBodySize) is not null
            ? null
            : "Operator:Ingress:MemRequestBodySize is no size such as 1m";
    }

    /// <summary>
    ///     The malformed body size setting (name only), or <c>null</c>. Only under Traefik without a working activator.
    /// </summary>
    public static string? Problem(IngressDefaultsOptions ingress)
    {
        if (ingress.ResolveController() != "traefik" || WorkloadOnDemandIngress.Resolve(ingress) is not null)
        {
            return null;
        }

        var configured = ConfiguredBodySize(ingress);
        if (configured is null || ParseBytes(configured) is not null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(ingress.BodySize)
            ? $"the Operator:Ingress:Annotations entry {NginxBodySizeAnnotation} is no size such as 25m"
            : "Operator:Ingress:BodySize is no size such as 25m";
    }

    /// <summary>The configured size text: <see cref="IngressDefaultsOptions.BodySize" />, else the nginx annotation.</summary>
    private static string? ConfiguredBodySize(IngressDefaultsOptions ingress)
    {
        if (!string.IsNullOrWhiteSpace(ingress.BodySize))
        {
            return ingress.BodySize;
        }

        return ingress.Annotations
            .Where(annotation => annotation.Name is not null && !string.IsNullOrWhiteSpace(annotation.Value) &&
                                 annotation.Name.Trim().Equals(NginxBodySizeAnnotation, StringComparison.OrdinalIgnoreCase))
            .Select(annotation => annotation.Value)
            .LastOrDefault();
    }

    /// <summary>
    ///     Bytes of a size such as <c>25m</c> (k, m, g 1024-based, as nginx), or <c>null</c> for anything else, also for
    ///     <c>0</c>, which nginx reads as no limit.
    /// </summary>
    public static long? ParseBytes(string? value)
    {
        var match = Size.Match(value?.Trim() ?? string.Empty);
        if (!match.Success)
        {
            return null;
        }

        var number = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        return match.Groups[2].Value.ToLowerInvariant() switch
        {
            "k" => number * 1024,
            "m" => number * 1024 * 1024,
            "g" => number * 1024 * 1024 * 1024,
            _ => number,
        };
    }

    /// <summary>Name of the release's Middleware.</summary>
    public static string MiddlewareName(string release) => release + NameSuffix;

    /// <summary>The <see cref="RouterMiddlewaresAnnotation" /> value of the release's Middleware.</summary>
    public static string MiddlewareReference(string releaseNamespace, string release) =>
        $"{releaseNamespace}-{MiddlewareName(release)}@kubernetescrd";

    /// <summary>
    ///     The values file applied after every workload layer, or <c>null</c> without settings or when the chart's default
    ///     values have no <c>ingress</c> mapping (a chart with a strict schema and no Ingress keeps rendering; an Ingress it
    ///     renders anyway is refused by <see cref="Violations" />).
    /// </summary>
    public static string? PinnedValuesYaml(Settings? settings, string releaseNamespace, string release,
        string? chartDefaultValues)
    {
        if (settings is null || WorkloadOnDemandIngress.ChartIngress(chartDefaultValues) is null)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append("ingress:\n");
        builder.Append("  annotations:\n");
        builder.Append("    ").Append(Quoted(RouterMiddlewaresAnnotation)).Append(": ")
            .Append(Quoted(MiddlewareReference(releaseNamespace, release))).Append('\n');
        return builder.ToString();
    }

    /// <summary>The Middleware object the operator applies (server-side apply) before the install.</summary>
    public static IDictionary<string, object> MiddlewareResource(Settings settings, string releaseNamespace,
        string release, IReadOnlyDictionary<string, string> labels, V1OwnerReference? ownerReference)
    {
        var metadata = new Dictionary<string, object>
        {
            ["name"] = MiddlewareName(release),
            ["namespace"] = releaseNamespace,
            ["labels"] = new Dictionary<string, string>(labels),
        };
        if (settings.IngressClass is not null)
        {
            metadata["annotations"] = new Dictionary<string, string> { [IngressClassAnnotation] = settings.IngressClass };
        }

        if (ownerReference is not null)
        {
            metadata["ownerReferences"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["apiVersion"] = ownerReference.ApiVersion,
                    ["kind"] = ownerReference.Kind,
                    ["name"] = ownerReference.Name,
                    ["uid"] = ownerReference.Uid,
                },
            };
        }

        return new Dictionary<string, object>
        {
            ["apiVersion"] = $"{MiddlewareGroup}/{MiddlewareVersion}",
            ["kind"] = "Middleware",
            ["metadata"] = metadata,
            ["spec"] = new Dictionary<string, object>
            {
                ["buffering"] = new Dictionary<string, object>
                {
                    ["maxRequestBodyBytes"] = settings.MaxRequestBodyBytes,
                    ["memRequestBodyBytes"] = settings.MemRequestBodyBytes,
                    // Without it Traefik holds every response back until its end (downloads, SSE, SignalR).
                    ["disableResponseBuffer"] = true,
                },
            },
        };
    }

    /// <summary>
    ///     Every object of the rendered release - manifest and hooks - that breaks the invariant, by object and annotation
    ///     name; workload values are never quoted. Empty without settings.
    /// </summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, Settings? settings,
        string releaseNamespace, string release)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(release);
        var violations = new List<string>();
        if (rendered is null || settings is null)
        {
            return violations;
        }

        var roots = WorkloadSecretReferences.Documents(rendered.Manifest, "the rendered manifest", violations);
        roots.AddRange(WorkloadSecretReferences.HookDocuments(rendered, violations));
        var reference = MiddlewareReference(releaseNamespace, release);
        var middlewareName = MiddlewareName(release);
        foreach (var obj in roots.SelectMany(RenderedManifestDocuments.CreatedObjects))
        {
            var kind = Scalar(obj, "kind")?.Trim();
            var apiVersion = Scalar(obj, "apiVersion");
            if (kind == "Ingress")
            {
                violations.AddRange(IngressViolations(obj, settings, reference));
            }
            else if (IsTraefikApi(apiVersion))
            {
                violations.AddRange(TraefikObjectViolations(obj, kind, releaseNamespace, middlewareName));
            }
            // Tyr: a Gateway API route is served by Traefik's Gateway provider without the Middleware.
            else if (kind is not null && kind.EndsWith("Route", StringComparison.Ordinal) && IsGatewayApi(apiVersion))
            {
                violations.Add($"{Shown(obj)} is a Gateway API route, which does not carry the body-size Middleware");
            }
        }

        return violations;
    }

    /// <summary>
    ///     A rendered Traefik object (<c>traefik.io</c>, <c>traefik.containo.us</c>): only an IngressRoute whose routes list
    ///     the release's Middleware passes. Every other kind is refused: an IngressRouteTCP/UDP (TLS passthrough, raw TCP)
    ///     is served without any HTTP middleware, and a rendered Middleware, TLSOption, ServersTransport or TraefikService
    ///     is no workload's to set - the body limit comes only from the operator's own Middleware, which helm never renders.
    /// </summary>
    private static IEnumerable<string> TraefikObjectViolations(YamlMappingNode obj, string? kind, string releaseNamespace,
        string middlewareName)
    {
        switch (kind)
        {
            case "IngressRoute":
                return IngressRouteViolations(obj, releaseNamespace, middlewareName);
            // Any release's name, not only this one's: releases share the namespace, and a Middleware another release
            // rendered under this suffix would be co-owned by its helm release (upgrade, uninstall).
            case "Middleware" when Child(obj, "metadata") is YamlMappingNode metadata &&
                                   Scalar(metadata, "name")?.Trim() is { } renderedName &&
                                   renderedName.EndsWith(NameSuffix, StringComparison.OrdinalIgnoreCase):
                return [$"{Shown(obj)} takes the name shape of the operator's body-size Middlewares (*{NameSuffix})"];
            case "Middleware":
                return [$"{Shown(obj)} is a Middleware of the workload; under Traefik only the operator renders Middlewares"];
            default:
                return [$"{Shown(obj)} is a Traefik object other than IngressRoute, which is served without the body-size Middleware"];
        }
    }

    private static IEnumerable<string> IngressViolations(YamlMappingNode ingress, Settings settings, string reference)
    {
        var name = Shown(ingress);
        var metadata = Child(ingress, "metadata") as YamlMappingNode;
        var annotations = metadata is null ? null : Child(metadata, "annotations") as YamlMappingNode;
        var spec = Child(ingress, "spec") as YamlMappingNode;

        // The class: a Traefik cluster may also serve other classes (the octo-ondemand class through its ingress-nginx
        // provider, which ignores router.middlewares and reads nginx body sizes). Only the cluster's class carries the limit.
        // Without Operator:Ingress:ClassName no Ingress can be judged (during a migration ingress-nginx may still serve
        // the default or another class): fail closed.
        if (settings.IngressClass is null)
        {
            yield return $"{name} cannot be judged: Operator:Ingress:ClassName is not set under Traefik";
        }
        else
        {
            var specClass = spec is null ? null : Child(spec, "ingressClassName");
            var legacyClasses = annotations?.Children
                .Where(entry => entry.Key is YamlScalarNode { Value: { } key } &&
                                key.Trim().Equals(IngressClassAnnotation, StringComparison.OrdinalIgnoreCase))
                .Select(entry => entry.Value)
                .ToList() ?? [];
            // The spec field wins where it is set; without it only the legacy annotation names the class.
            var classMatches = specClass is null
                ? legacyClasses.Count > 0
                : specClass is YamlScalarNode { Value: { } specText } &&
                  specText.Trim().Equals(settings.IngressClass, StringComparison.Ordinal);
            if (!classMatches)
            {
                yield return $"{name} does not use the cluster's Ingress class {settings.IngressClass}";
            }

            if (legacyClasses.Any(value => value is not YamlScalarNode { Value: { } legacy } ||
                                           !legacy.Trim().Equals(settings.IngressClass, StringComparison.Ordinal)))
            {
                yield return $"{name} names another class through the legacy annotation {IngressClassAnnotation}";
            }
        }

        var entries = annotations?.Children
            .Where(entry => entry.Key is YamlScalarNode { Value: { } key } &&
                            key.Trim().Equals(RouterMiddlewaresAnnotation, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Value)
            .ToList() ?? [];
        if (entries.Count != 1 || entries[0] is not YamlScalarNode { Value: { } value })
        {
            yield return $"{name} lacks the annotation {RouterMiddlewaresAnnotation} with the body-size Middleware {reference}";
            yield break;
        }

        if (!value.Split(',').Select(part => part.Trim()).Contains(reference, StringComparer.Ordinal))
        {
            yield return $"{name} carries {RouterMiddlewaresAnnotation} without the body-size Middleware {reference}";
        }
    }

    /// <summary>Every route of a Traefik IngressRoute lists the release's Middleware (same namespace).</summary>
    private static IEnumerable<string> IngressRouteViolations(YamlMappingNode route, string releaseNamespace,
        string middlewareName)
    {
        if (!IsTraefikApi(Scalar(route, "apiVersion")))
        {
            yield break;
        }

        var name = Shown(route);
        var spec = Child(route, "spec") as YamlMappingNode;
        if (spec is null || Child(spec, "routes") is not YamlSequenceNode routes)
        {
            yield return $"{name} has spec.routes that are no list";
            yield break;
        }

        foreach (var entry in routes.Children)
        {
            var middlewares = entry is YamlMappingNode mapping ? Child(mapping, "middlewares") as YamlSequenceNode : null;
            var listed = middlewares?.Children.OfType<YamlMappingNode>()
                .Any(middleware => IsOwnMiddleware(middleware, releaseNamespace, middlewareName)) ?? false;
            if (!listed)
            {
                yield return $"{name} has a route without the body-size Middleware {middlewareName}";
            }
        }
    }

    /// <summary>A route middleware entry naming the release's Middleware, without a namespace or in the release's.</summary>
    private static bool IsOwnMiddleware(YamlMappingNode middleware, string releaseNamespace, string middlewareName)
    {
        if (Scalar(middleware, "name")?.Trim() != middlewareName)
        {
            return false;
        }

        var ns = Child(middleware, "namespace");
        return ns is null || (ns is YamlScalarNode { Value: var text } &&
                              (string.IsNullOrWhiteSpace(text) || text.Trim() == releaseNamespace));
    }

    private static bool IsGatewayApi(string? apiVersion) =>
        apiVersion is not null &&
        apiVersion.Trim().StartsWith("gateway.networking.k8s.io/", StringComparison.OrdinalIgnoreCase);

    private static bool IsTraefikApi(string? apiVersion) =>
        apiVersion is not null &&
        (apiVersion.Trim().StartsWith(MiddlewareGroup + "/", StringComparison.OrdinalIgnoreCase) ||
         apiVersion.Trim().StartsWith("traefik.containo.us/", StringComparison.OrdinalIgnoreCase));

    private static string Quoted(string text) =>
        "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string Shown(YamlMappingNode obj) =>
        $"{Scalar(obj, "kind")}/{(Child(obj, "metadata") is YamlMappingNode metadata ? Scalar(metadata, "name") : null)}";
}

/// <summary>A workload breaks the body limit of the workload Ingresses under Traefik (AB#10485).</summary>
public sealed class WorkloadTraefikBodyLimitException(string message) : Exception(message);
