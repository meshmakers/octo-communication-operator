using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
///     AB#10577: an unknown <c>Operator:TypeRolesMode</c> (set outside the chart) is taken as Enforce; one WARN at startup
///     says so. A valid or unset value logs nothing. The registration is pinned in Program.cs like the other startup checks.
/// </summary>
internal class TypeRolesModeStartupCheckTests
{
    private static async Task<IReadOnlyList<(LogLevel Level, string Message)>> RunAsync(string? value)
    {
        var logger = new CapturingLogger<TypeRolesModeStartupCheck>();
        var check = new TypeRolesModeStartupCheck(
            Microsoft.Extensions.Options.Options.Create(new OperatorOptions { TypeRolesMode = value }), logger);
        await check.StartAsync(CancellationToken.None);
        return logger.Entries;
    }

    [Test]
    [Arguments("off")]
    [Arguments("LogOnly")]
    [Arguments("2")]
    public async Task InvalidValue_WarnsOnce(string value)
    {
        var entries = await RunAsync(value);

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).IsEqualTo(TypeRolesModeStartupCheck.InvalidModeMessage);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("Off")]
    [Arguments("AuditOnly")]
    [Arguments(" Enforce ")]
    public async Task UnsetOrValid_LogsNothing(string? value)
    {
        await Assert.That((await RunAsync(value)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task TheRegistration_ResolvesTheStartupCheckAsAHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<OperatorOptions>();

        services.AddTypeRolesModeStartupCheck();

        await using var provider = services.BuildServiceProvider();
        await Assert.That(provider.GetServices<IHostedService>().OfType<TypeRolesModeStartupCheck>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task ProgramCs_CallsTheRegistrationExactlyOnce()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "CommunicationOperator")))
        {
            directory = directory.Parent;
        }

        var program = await File.ReadAllTextAsync(Path.Combine(directory!.FullName, "src", "CommunicationOperator",
            "Program.cs"));
        var code = string.Join('\n', program.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        await Assert.That(Regex.Matches(code, @"builder\.Services\.AddTypeRolesModeStartupCheck\(\)").Count).IsEqualTo(1);
    }
}
