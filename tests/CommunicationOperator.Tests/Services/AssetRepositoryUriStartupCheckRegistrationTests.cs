using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
///     AB#10420 (abuse case 4): the startup check is the only signal that a refused <c>Operator:AssetRepositoryServiceUri</c>
///     is silently not projected. Invariant: the operator's host registers <see cref="AssetRepositoryUriStartupCheck" /> as a
///     hosted service. The first test resolves <see cref="IHostedService" /> from the registration Program.cs uses; the
///     second fails when Program.cs stops calling that registration (the host itself needs a Kubernetes API and webhook
///     certificates, so it is not started in a unit test).
/// </summary>
internal class AssetRepositoryUriStartupCheckRegistrationTests
{
    [Test]
    public async Task TheRegistration_ResolvesTheStartupCheckAsAHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<OperatorOptions>();

        services.AddAssetRepositoryUriStartupCheck();

        await using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToList();
        await Assert.That(hosted.OfType<AssetRepositoryUriStartupCheck>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task ProgramCs_CallsTheRegistrationExactlyOnce()
    {
        var program = await File.ReadAllTextAsync(Path.Combine(FindRepositoryRoot(), "src", "CommunicationOperator",
            "Program.cs"));
        // Comments do not count: only a real call of the registration.
        var code = string.Join('\n', program.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        await Assert.That(Regex.Matches(code, @"builder\.Services\.AddAssetRepositoryUriStartupCheck\(\)").Count)
            .IsEqualTo(1);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "CommunicationOperator")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ??
               throw new InvalidOperationException("src/CommunicationOperator not found above the test output directory.");
    }
}
