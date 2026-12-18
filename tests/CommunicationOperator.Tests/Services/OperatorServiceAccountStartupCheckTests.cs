using System.Diagnostics;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
///     With an older operator chart the operator runs as <c>default</c>, the account every workload may use. The
///     operator starts all the same and says so once.
/// </summary>
internal class OperatorServiceAccountStartupCheckTests
{
    private readonly IDeploymentSiteKubernetesGateway _gateway = Substitute.For<IDeploymentSiteKubernetesGateway>();
    private readonly CapturingLogger<OperatorServiceAccountStartupCheck> _logger = new();

    private async Task<IReadOnlyList<(LogLevel Level, string Message)>> Start(CancellationToken cancellationToken = default)
    {
        await new OperatorServiceAccountStartupCheck(_gateway, _logger).StartAsync(cancellationToken);
        return _logger.Entries;
    }

    private void OwnAccountIs(string? accountName) =>
        _gateway.GetOwnServiceAccountAsync(Arg.Any<CancellationToken>()).Returns(accountName);

    [Test]
    [Arguments("default", "runs as ServiceAccount 'default'")]
    [Arguments(null, "cannot tell its own ServiceAccount")]
    public async Task DefaultOrUnknown_WarnsOnce(string? accountName, string expectedText)
    {
        OwnAccountIs(accountName);

        var entries = await Start();

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).Contains(expectedText);
        await Assert.That(entries[0].Message).Contains("octo-mesh-communication-operator");
    }

    [Test]
    public async Task AnAccountOfItsOwn_LogsNothing()
    {
        OwnAccountIs("communication-operator");

        await Assert.That(await Start()).IsEmpty();
    }

    [Test]
    public async Task AFailedOrSlowAnswer_WarnsAndDoesNotStopTheStart()
    {
        _gateway.GetOwnServiceAccountAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TaskCanceledException());

        var entries = await Start();

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task AnAnswerThatNeverComes_EndsAtTheLimitWithAWarning()
    {
        _gateway.GetOwnServiceAccountAsync(Arg.Any<CancellationToken>())
            .Returns(call => WaitUntilCancelled(call.Arg<CancellationToken>()));
        var check = new OperatorServiceAccountStartupCheck(_gateway, _logger, TimeSpan.FromMilliseconds(200));

        var duration = Stopwatch.StartNew();
        await check.StartAsync(CancellationToken.None);
        duration.Stop();

        await Assert.That(duration.Elapsed).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(_logger.Entries.Single().Level).IsEqualTo(LogLevel.Warning);
    }

    [Test]
    public async Task TheDefaultLimit_IsTenSeconds() =>
        await Assert.That(OperatorServiceAccountStartupCheck.DefaultAnswerTimeLimit).IsEqualTo(TimeSpan.FromSeconds(10));

    private static async Task<string?> WaitUntilCancelled(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        return null;
    }

    [Test]
    public async Task TheRequest_HasATimeLimit()
    {
        OwnAccountIs("communication-operator");

        await Start();

        await _gateway.Received(1).GetOwnServiceAccountAsync(Arg.Is<CancellationToken>(token => token.CanBeCanceled));
    }

    [Test]
    public async Task AStoppedHost_IsNoWarning()
    {
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        _gateway.GetOwnServiceAccountAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(call => new OperationCanceledException(call.Arg<CancellationToken>()));

        await Assert.That(async () => await Start(stopping.Token)).Throws<OperationCanceledException>();
        await Assert.That(_logger.Entries).IsEmpty();
    }

    [Test]
    public async Task TheRegistration_IsAHostedService_AndProgramCsCallsItOnce()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(_gateway);
        services.AddOperatorServiceAccountStartupCheck();
        await using var provider = services.BuildServiceProvider();
        await Assert.That(provider.GetServices<IHostedService>().OfType<OperatorServiceAccountStartupCheck>().Count())
            .IsEqualTo(1);

        var program = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "src", "CommunicationOperator",
            "Program.cs"));
        var calls = Regex.Matches(program, @"^\s*builder\.Services\.AddOperatorServiceAccountStartupCheck\(\);",
            RegexOptions.Multiline);
        await Assert.That(calls.Count).IsEqualTo(1);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "CommunicationOperator")))
        {
            directory = directory.Parent;
        }

        return directory!.FullName;
    }
}
