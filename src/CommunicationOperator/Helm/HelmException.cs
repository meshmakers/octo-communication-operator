using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Helm;

/// <summary>
/// Thrown when a <c>helm</c> CLI invocation fails. Carries the full stdout
/// and stderr so the caller can decide whether to log, surface or swallow,
/// without the random part of an operator Secret name: both reach logs and
/// the workload status.
/// </summary>
public sealed class HelmException : Exception
{
    public HelmException(string operation, int exitCode, string stdOut, string stdErr)
        : base($"helm {operation} failed with exit code {exitCode}. stderr: {OperatorSecretName.Redact(stdErr.TrimEnd())}")
    {
        Operation = operation;
        ExitCode = exitCode;
        StdOut = OperatorSecretName.Redact(stdOut);
        StdErr = OperatorSecretName.Redact(stdErr);
    }

    public string Operation { get; }
    public int ExitCode { get; }
    public string StdOut { get; }
    public string StdErr { get; }
}
