using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
///     Logs one WARN at startup when <c>Operator:TypeRolesMode</c> is set but is not <c>Off</c>, <c>AuditOnly</c> or
///     <c>Enforce</c> (AB#10577). The operator chart refuses such a value at render time; this covers a value set outside
///     the chart (env, kustomize). The operator then projects <c>Enforce</c> and passes it as every mesh adapter's lower
///     bound (fail closed, as the engine takes an undefined mode) - the WARN says why the adapters enforce.
/// </summary>
public sealed class TypeRolesModeStartupCheck(
    IOptions<OperatorOptions> options,
    ILogger<TypeRolesModeStartupCheck> logger) : IHostedService
{
    /// <summary>The WARN line.</summary>
    public const string InvalidModeMessage =
        "Operator:TypeRolesMode is not Off, AuditOnly or Enforce (AB#10577); the mesh adapters get Enforce as their mode and lower bound (fail closed)";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (WorkloadContextValuesBuilder.IsInvalidTypeRolesMode(options.Value))
        {
            logger.LogWarning("{Message}", InvalidModeMessage);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
///     The registration of <see cref="TypeRolesModeStartupCheck" />. Program.cs calls it; a test resolves the hosted
///     services it registers, and a source guard fails when Program.cs stops calling it.
/// </summary>
public static class TypeRolesModeStartupCheckRegistration
{
    /// <summary>Registers <see cref="TypeRolesModeStartupCheck" /> as a hosted service.</summary>
    public static IServiceCollection AddTypeRolesModeStartupCheck(this IServiceCollection services)
    {
        services.AddHostedService<TypeRolesModeStartupCheck>();
        return services;
    }
}
