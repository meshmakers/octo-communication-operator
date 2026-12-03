using Meshmakers.Octo.Communication.Operator.Common;
using Meshmakers.Octo.Communication.Operator.Options;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
///     Logs one WARN at startup when <c>Operator:AssetRepositoryServiceUri</c> is set but breaks the invariant of
///     <see cref="AssetRepositoryUriPolicy" /> (AB#10404). The operator chart refuses such a value at render time; this
///     covers a value set outside the chart (env, kustomize, an older chart). The value is then not projected into the
///     workloads (<see cref="Reconcilers.WorkloadContextValuesBuilder" />), so <c>DeployPipeline@1</c> keeps the REST call.
///     The line names the setting and the reason, never the value (it may carry user info).
/// </summary>
public sealed class AssetRepositoryUriStartupCheck(
    IOptions<OperatorOptions> options,
    ILogger<AssetRepositoryUriStartupCheck> logger) : IHostedService
{
    /// <summary>Start of the WARN line (followed by the reason).</summary>
    public const string NotProjectedMessagePrefix =
        "Operator:AssetRepositoryServiceUri is refused and not projected into the workloads (value not shown, AB#10404); DeployPipeline@1 keeps the REST call: ";

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var verdict = AssetRepositoryUriPolicy.Evaluate(options.Value.AssetRepositoryServiceUri?.Trim());
        var reason = AssetRepositoryUriPolicy.ReasonOf(verdict);
        if (reason != null)
        {
            logger.LogWarning("{Message}{Reason}", NotProjectedMessagePrefix, reason);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
///     The registration of <see cref="AssetRepositoryUriStartupCheck" />. Program.cs calls it; the tests resolve the hosted
///     services it registers, and a source guard fails when Program.cs stops calling it (AB#10420): without the check a
///     refused value is silently not projected and nobody sees why.
/// </summary>
public static class AssetRepositoryUriStartupCheckRegistration
{
    /// <summary>Registers <see cref="AssetRepositoryUriStartupCheck" /> as a hosted service.</summary>
    public static IServiceCollection AddAssetRepositoryUriStartupCheck(this IServiceCollection services)
    {
        services.AddHostedService<AssetRepositoryUriStartupCheck>();
        return services;
    }
}
