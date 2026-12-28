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
///             more when the HTTP activator's <c>default-backend</c> is among them: hibernated OnDemand workloads then
///             answer Traefik's 503 and are not woken, because the activator works only with ingress-nginx for now.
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
        "Ingress controller traefik (AB#10485): the HTTP activator's nginx default-backend is left out, so hibernated OnDemand workloads are not woken by a request; the activator works only with ingress-nginx for now";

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
        if (dropped.Contains(DefaultBackendAnnotation, StringComparer.OrdinalIgnoreCase))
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
