using System.Net;
using k8s.Autorest;
using Meshmakers.Octo.Communication.Operator.Services;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Removes the operator Secrets a release no longer needs. After a successful deploy that is every one that existed
///     before it; after a failed one only Secrets of failed deploys that no live pod or Deployment names, so the Secret
///     of the revision helm rolled back to always stays.
/// </summary>
internal sealed class OperatorSecretCleanup(IDeploymentSiteKubernetesGateway gateway, ILogger logger)
{
    internal const string FailedDeployLabel = "octo-mesh.meshmakers.io/deploy-failed";
    private const string FailedDeployValue = "true";

    private static readonly TimeSpan FailedDeployCleanupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     The operator Secrets of the release other than <paramref name="currentSecretName" />. Read before the current
    ///     one is written, so a Secret an overlapping deploy writes later is never among them.
    /// </summary>
    public async Task<IReadOnlyList<string>> FindEarlierAsync(string @namespace, string release, string workloadRtId,
        string? currentSecretName, CancellationToken cancellationToken)
    {
        try
        {
            var earlierNames = (await ListRandomNamesAsync(@namespace, release, OperatorLabelSelector(workloadRtId),
                cancellationToken)).ToList();
            earlierNames.Remove(currentSecretName ?? string.Empty);
            var fixedName = OperatorSecretName.Fixed(release);
            if (fixedName != currentSecretName &&
                await IsFixedSecretOfTheWorkloadAsync(@namespace, fixedName, workloadRtId, cancellationToken))
            {
                earlierNames.Add(fixedName);
            }

            return earlierNames;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Redacted($"The operator Secrets of release '{release}' could not be listed", ex);
        }
    }

    /// <exception cref="OperatorSecretException">At least one of them is still there; the others were removed.</exception>
    public async Task RemoveAsync(string @namespace, string release, IReadOnlyList<string> secretNames,
        string failureText, CancellationToken cancellationToken)
    {
        Exception? firstFailure = null;
        foreach (var secretName in secretNames)
        {
            try
            {
                await DeleteIfPresentAsync(@namespace, secretName, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                firstFailure ??= ex;
            }
        }

        if (firstFailure is not null)
        {
            throw Redacted(failureText, firstFailure);
        }

        if (secretNames.Count > 0)
        {
            logger.LogInformation("Removed {Count} earlier operator Secret(s) of release '{Release}'",
                secretNames.Count, release);
        }
    }

    /// <summary>
    ///     Marks the Secret of a failed deploy and removes every marked one nothing live names. Never throws: the error
    ///     of the deploy is what has to be reported, and the next deploy tries again.
    /// </summary>
    public async Task RemoveFailedAsync(string @namespace, string release, string workloadRtId, string failedSecretName)
    {
        using var timeout = new CancellationTokenSource(FailedDeployCleanupTimeout);
        try
        {
            await gateway.SetSecretLabelAsync(@namespace, failedSecretName, FailedDeployLabel, FailedDeployValue,
                timeout.Token);
            var failedSelector = $"{OperatorLabelSelector(workloadRtId)},{FailedDeployLabel}={FailedDeployValue}";
            var failedNames = await ListRandomNamesAsync(@namespace, release, failedSelector, timeout.Token);
            var namesInUse = await gateway.GetSecretNamesInUseAsync(@namespace, failedNames, timeout.Token);
            foreach (var unusedName in failedNames.Where(name => !namesInUse.Contains(name)))
            {
                await DeleteIfPresentAsync(@namespace, unusedName, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "The operator Secrets of failed deploys of release '{Release}' could not be removed; the next deploy tries again: {Reason}",
                release, OperatorSecretName.Redact(ex.Message));
        }
    }

    /// <summary>The failure without its exception, whose text names the Secret.</summary>
    public static OperatorSecretException Redacted(string failureText, Exception cause) =>
        new($"{failureText}: {OperatorSecretName.Redact(cause.Message)}");

    private async Task<bool> IsFixedSecretOfTheWorkloadAsync(string @namespace, string fixedName, string workloadRtId,
        CancellationToken cancellationToken)
    {
        var fixedSecret = await gateway.ReadSecretAsync(@namespace, fixedName, cancellationToken);
        if (fixedSecret is null)
        {
            return false;
        }

        var isOfTheWorkload = WorkloadReconciler.IsOperatorSecretOf(fixedSecret, workloadRtId);
        if (!isOfTheWorkload)
        {
            logger.LogWarning(
                "Secret '{Secret}' in namespace '{Namespace}' is not the operator Secret of workload rtId {WorkloadRtId}; left in place",
                fixedName, @namespace, workloadRtId);
        }

        return isOfTheWorkload;
    }

    private async Task<IReadOnlyList<string>> ListRandomNamesAsync(string @namespace, string release,
        string labelSelector, CancellationToken cancellationToken)
    {
        var secrets = await gateway.ListSecretMetadataAsync(@namespace, labelSelector, cancellationToken);
        return secrets.Select(metadata => metadata.Name)
            .Where(name => OperatorSecretName.IsRandomOf(release, name))
            .ToArray();
    }

    private async Task DeleteIfPresentAsync(string @namespace, string secretName, CancellationToken cancellationToken)
    {
        try
        {
            await gateway.DeleteSecretAsync(@namespace, secretName, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response?.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug("An operator Secret in namespace '{Namespace}' was removed already", @namespace);
        }
    }

    private static string OperatorLabelSelector(string workloadRtId) =>
        $"{WorkloadReconciler.ManagedByLabel}={WorkloadReconciler.OperatorManagerName}," +
        $"{WorkloadReconciler.WorkloadRtIdLabel}={workloadRtId}";
}
