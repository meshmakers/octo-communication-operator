using Meshmakers.Octo.Communication.Operator.Common;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
///     AB#10404: a refused <c>Operator:AssetRepositoryServiceUri</c> (set outside the chart) gives one WARN at startup that
///     names the setting and the reason, never the value; an accepted or unset value logs nothing.
/// </summary>
internal class AssetRepositoryUriStartupCheckTests
{
    private static async Task<IReadOnlyList<(LogLevel Level, string Message)>> RunAsync(string? value)
    {
        var logger = new CapturingLogger<AssetRepositoryUriStartupCheck>();
        var check = new AssetRepositoryUriStartupCheck(
            Microsoft.Extensions.Options.Options.Create(new OperatorOptions { AssetRepositoryServiceUri = value }), logger);
        await check.StartAsync(CancellationToken.None);
        return logger.Entries;
    }

    [Test]
    public async Task PublicPlainHttp_WarnsWithReason_WithoutTheValue()
    {
        var entries = await RunAsync("http://leakhost.example.com/");

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).StartsWith(AssetRepositoryUriStartupCheck.NotProjectedMessagePrefix);
        await Assert.That(entries[0].Message).Contains(AssetRepositoryUriPolicy.PlainHttpReason);
        await Assert.That(entries[0].Message).DoesNotContain("leakhost");
    }

    [Test]
    public async Task UserInfo_WarnsWithReason_WithoutUserOrPassword()
    {
        var entries = await RunAsync("https://leakuser:leakpw@assets.example.com/");

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).Contains(AssetRepositoryUriPolicy.MalformedReason);
        await Assert.That(entries[0].Message).DoesNotContain("leakuser");
        await Assert.That(entries[0].Message).DoesNotContain("leakpw");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("http://octo-mesh-asset-rep-services.octo.svc.cluster.local/")]
    [Arguments(" https://assets.example.com/ ")]
    public async Task UnsetOrAccepted_LogsNothing(string? value)
    {
        var entries = await RunAsync(value);

        await Assert.That(entries.Count).IsEqualTo(0);
    }
}
