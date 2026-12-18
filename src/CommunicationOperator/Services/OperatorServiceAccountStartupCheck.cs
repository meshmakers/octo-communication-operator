using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
///     Warns once at startup when the operator runs as <c>default</c> or cannot tell its account: every workload may run
///     as <c>default</c> and would then share the operator's rights.
/// </summary>
public sealed class OperatorServiceAccountStartupCheck : IHostedService
{
    internal static readonly TimeSpan DefaultAnswerTimeLimit = TimeSpan.FromSeconds(10);

    private readonly IDeploymentSiteKubernetesGateway _gateway;
    private readonly ILogger<OperatorServiceAccountStartupCheck> _logger;
    private readonly TimeSpan _answerTimeLimit;

    public OperatorServiceAccountStartupCheck(IDeploymentSiteKubernetesGateway gateway,
        ILogger<OperatorServiceAccountStartupCheck> logger) : this(gateway, logger, DefaultAnswerTimeLimit)
    {
    }

    internal OperatorServiceAccountStartupCheck(IDeploymentSiteKubernetesGateway gateway,
        ILogger<OperatorServiceAccountStartupCheck> logger, TimeSpan answerTimeLimit)
    {
        _gateway = gateway;
        _logger = logger;
        _answerTimeLimit = answerTimeLimit;
    }

    private const string Consequence =
        "Every workload may run as 'default', so it shares the operator's rights when these are bound to that account. " +
        "Install the current octo-mesh-communication-operator chart, which gives the operator an account of its own";

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        using var answerLimit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        answerLimit.CancelAfter(_answerTimeLimit);
        try
        {
            var accountName = await _gateway.GetOwnServiceAccountAsync(answerLimit.Token);
            if (accountName is null)
            {
                _logger.LogWarning("The operator cannot tell its own ServiceAccount: its login is none. {Consequence}",
                    Consequence);
            }
            else if (accountName == WorkloadServiceAccounts.DefaultAccount)
            {
                _logger.LogWarning("The operator runs as ServiceAccount 'default'. {Consequence}", Consequence);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The operator cannot tell its own ServiceAccount. {Consequence}", Consequence);
        }
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>The registration of <see cref="OperatorServiceAccountStartupCheck" />, called by Program.cs.</summary>
public static class OperatorServiceAccountStartupCheckRegistration
{
    /// <summary>Registers <see cref="OperatorServiceAccountStartupCheck" /> as a hosted service.</summary>
    public static IServiceCollection AddOperatorServiceAccountStartupCheck(this IServiceCollection services) =>
        services.AddHostedService<OperatorServiceAccountStartupCheck>();
}
