using Meshmakers.Octo.Communication.Operator.Options;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
///     Logs at startup what the ingress controller setting does to the workload Ingresses (AB#10485):
///     <list type="bullet">
///         <item>
///             one WARN when <c>Operator:Ingress:Controller</c> names neither <c>nginx</c> nor <c>traefik</c> (a typo
///             such as <c>traefk</c>, set outside the chart, which refuses it): the operator then projects every
///             annotation as with ingress-nginx;
///         </item>
///         <item>
///             with Traefik, one WARN naming the ingress-nginx annotations it leaves out of every workload, and one
///             more when the HTTP activator's <c>default-backend</c> is among them while
///             <c>Operator:Ingress:OnDemand:ActivatorService</c> is not set: hibernated OnDemand workloads then answer
///             Traefik's 503 and are not woken;
///         </item>
///         <item>
///             with Traefik, one WARN when an <c>Operator:Ingress:OnDemand</c> value is malformed (the activator is then
///             off and every <c>octo-ondemand</c> Ingress is refused), else one INFO when the activator runs on the class
///             <c>octo-ondemand</c>;
///         </item>
///         <item>
///             with Traefik and no working activator, one WARN when the body size is malformed (the default applies) and
///             one when <c>Operator:Ingress:ClassName</c> is empty (every workload Ingress is refused).
///         </item>
///     </list>
///     The lines carry annotation names only, never values.
/// </summary>
public sealed class IngressControllerStartupCheck(
    IOptions<OperatorOptions> options,
    ILogger<IngressControllerStartupCheck> logger) : IHostedService
{
    /// <summary>The ingress-nginx annotation that wires the HTTP activator (AB#4923).</summary>
    public const string DefaultBackendAnnotation = IngressDefaultsOptions.NginxAnnotationPrefix + "default-backend";

    /// <summary>The WARN line for an unknown controller.</summary>
    public const string UnknownControllerMessage =
        "Operator:Ingress:Controller is neither nginx nor traefik (AB#10485); every ingress annotation is projected into the workloads as with ingress-nginx";

    /// <summary>The WARN line for the left-out annotations; the argument lists their names.</summary>
    public const string DroppedAnnotationsMessage =
        "Ingress controller traefik (AB#10485): these ingress-nginx annotations are left out of every workload: {Annotations}";

    /// <summary>The WARN line when the activator's default-backend is left out.</summary>
    public const string ActivatorUnavailableMessage =
        "Ingress controller traefik (AB#10485): the HTTP activator's nginx default-backend is left out, so hibernated OnDemand workloads are not woken by a request; set Operator:Ingress:OnDemand:ActivatorService to run the activator on the Ingress class octo-ondemand";

    /// <summary>The WARN line for a malformed onDemand setting; the argument names it.</summary>
    public const string OnDemandProblemMessage =
        "Ingress controller traefik (AB#10485): {Problem}; the HTTP activator is off and every octo-ondemand Ingress is refused";

    /// <summary>The INFO line when the activator runs on the octo-ondemand class.</summary>
    public const string OnDemandActiveMessage =
        "Ingress controller traefik (AB#10485): the HTTP activator runs on the Ingress class octo-ondemand for every workload";

    /// <summary>The WARN line when Operator:Ingress:ClassName is empty under Traefik (every workload Ingress is refused).</summary>
    public const string BodyLimitNoClassMessage =
        "Ingress controller traefik (AB#10485): Operator:Ingress:ClassName is not set, so every workload Ingress is refused until it is";

    /// <summary>The WARN line for a malformed body size; the arguments name the setting and the size used instead.</summary>
    public const string BodyLimitProblemMessage =
        "Ingress controller traefik (AB#10485): {Problem}; every workload Ingress is limited to {DefaultBodySize}";

    /// <summary>The WARN line for a malformed in-memory request body size; the arguments name the setting and the size used.</summary>
    public const string MemRequestBodyProblemMessage =
        "Ingress controller traefik (AB#10485): {Problem}; every workload Middleware keeps at most {DefaultMemSize} (or the body limit, if lower) of a request body in memory";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var ingress = options.Value.Ingress;
        var controller = ingress.ResolveController();
        if (controller == null)
        {
            logger.LogWarning("{Message}", UnknownControllerMessage);
            return Task.CompletedTask;
        }

        var prefix = ingress.ForeignAnnotationPrefix();
        if (prefix == null)
        {
            return Task.CompletedTask;
        }

        var onDemandProblem = Reconcilers.WorkloadOnDemandIngress.Problem(ingress);
        var onDemandActive = Reconcilers.WorkloadOnDemandIngress.Resolve(ingress) is not null;
        if (onDemandProblem is not null)
        {
            logger.LogWarning(OnDemandProblemMessage, onDemandProblem);
        }
        else if (onDemandActive)
        {
            logger.LogInformation("{Message}", OnDemandActiveMessage);
        }

        if (Reconcilers.WorkloadTraefikBodyLimit.Problem(ingress) is { } bodyLimitProblem)
        {
            logger.LogWarning(BodyLimitProblemMessage, bodyLimitProblem, Reconcilers.WorkloadTraefikBodyLimit.DefaultBodySize);
        }

        if (Reconcilers.WorkloadTraefikBodyLimit.MemProblem(ingress) is { } memProblem)
        {
            logger.LogWarning(MemRequestBodyProblemMessage, memProblem,
                Reconcilers.WorkloadTraefikBodyLimit.DefaultMemRequestBodySize);
        }

        if (Reconcilers.WorkloadTraefikBodyLimit.Resolve(ingress) is { IngressClass: null })
        {
            logger.LogWarning("{Message}", BodyLimitNoClassMessage);
        }

        var dropped = ingress.Annotations
            .Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.Value))
            .Select(a => a.Name!.Trim())
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (dropped.Count == 0)
        {
            return Task.CompletedTask;
        }

        logger.LogWarning(DroppedAnnotationsMessage, string.Join(", ", dropped));
        if (!onDemandActive && dropped.Contains(DefaultBackendAnnotation, StringComparer.OrdinalIgnoreCase))
        {
            logger.LogWarning("{Message}", ActivatorUnavailableMessage);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
///     The registration of <see cref="IngressControllerStartupCheck" />. Program.cs calls it; a test resolves the hosted
///     services it registers, and a source guard fails when Program.cs stops calling it.
/// </summary>
public static class IngressControllerStartupCheckRegistration
{
    /// <summary>Registers <see cref="IngressControllerStartupCheck" /> as a hosted service.</summary>
    public static IServiceCollection AddIngressControllerStartupCheck(this IServiceCollection services)
    {
        services.AddHostedService<IngressControllerStartupCheck>();
        return services;
    }
}
