using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Communication.Operator.Tests.Services;

/// <summary>
///     AB#10485: an unknown <c>Operator:Ingress:Controller</c> logs one WARN; under Traefik the ingress-nginx annotations
///     left out of the workloads are named (names only, never values), and a left-out activator default-backend gets its
///     own WARN. ingress-nginx, or Traefik without nginx annotations, logs nothing.
/// </summary>
internal class IngressControllerStartupCheckTests
{
    private static Task<IReadOnlyList<(LogLevel Level, string Message)>> RunAsync(string? className,
        string? controller, params (string Name, string Value)[] annotations) =>
        RunAsync(new IngressOnDemandOptions(), className, controller, annotations);

    private static async Task<IReadOnlyList<(LogLevel Level, string Message)>> RunAsync(IngressOnDemandOptions onDemand,
        string? className, string? controller, params (string Name, string Value)[] annotations)
    {
        var logger = new CapturingLogger<IngressControllerStartupCheck>();
        var operatorOptions = new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions
            {
                ClassName = className,
                Controller = controller,
                Annotations = annotations.Select(a => new IngressAnnotationOption { Name = a.Name, Value = a.Value })
                    .ToList(),
                OnDemand = onDemand,
            }
        };
        var check = new IngressControllerStartupCheck(Microsoft.Extensions.Options.Options.Create(operatorOptions),
            logger);
        await check.StartAsync(CancellationToken.None);
        return logger.Entries;
    }

    [Test]
    [Arguments("traefik", "traefk")]
    [Arguments("nginx", "haproxy")]
    [Arguments(null, "nginx,traefik")]
    public async Task UnknownController_WarnsOnce(string? className, string controller)
    {
        var entries = await RunAsync(className, controller,
            ("nginx.ingress.kubernetes.io/default-backend", "octo-communication-controller-services"));

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).IsEqualTo(IngressControllerStartupCheck.UnknownControllerMessage);
    }

    [Test]
    [Arguments("nginx", null)]
    [Arguments(null, null)]
    [Arguments("traefik", "nginx")]
    public async Task IngressNginx_LogsNothing(string? className, string? controller)
    {
        var entries = await RunAsync(className, controller,
            ("nginx.ingress.kubernetes.io/default-backend", "octo-communication-controller-services"),
            ("nginx.ingress.kubernetes.io/proxy-read-timeout", "300"));

        await Assert.That(entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Traefik_WithoutNginxAnnotations_LogsNothing()
    {
        var entries = await RunAsync("traefik", null, ("cert-manager.io/cluster-issuer", "letsencrypt"));

        await Assert.That(entries.Count).IsEqualTo(0);
    }

    /// <summary>AB#10485 F1: a malformed body size (here the cluster's nginx annotation) warns by name, never by value.</summary>
    [Test]
    public async Task Traefik_AMalformedBodySize_WarnsWithoutTheValue()
    {
        var entries = await RunAsync("traefik", null, ("nginx.ingress.kubernetes.io/proxy-body-size", "9999mb"));

        var warning = entries.Single(entry =>
            entry.Message.Contains("is no size such as 25m", StringComparison.Ordinal));
        await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(warning.Message).Contains("limited to 25m");
        await Assert.That(warning.Message).DoesNotContain("9999mb");
    }

    /// <summary>AB#10485 (Tyr prod-1 condition 2): a malformed in-memory size warns by name, never by value.</summary>
    [Test]
    [Arguments("12x")]
    [Arguments("-5m")]
    [Arguments("9999mb")]
    public async Task Traefik_AMalformedMemRequestBodySize_WarnsWithoutTheValue(string mem)
    {
        var logger = new CapturingLogger<IngressControllerStartupCheck>();
        var options = new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions { ClassName = "traefik", Controller = "traefik", MemRequestBodySize = mem },
        };
        await new IngressControllerStartupCheck(Microsoft.Extensions.Options.Options.Create(options), logger)
            .StartAsync(CancellationToken.None);

        var warning = logger.Entries.Single(entry =>
            entry.Message.Contains("MemRequestBodySize is no size such as 1m", StringComparison.Ordinal));
        await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(warning.Message).Contains("at most 1m");
        await Assert.That(warning.Message).DoesNotContain(mem);
    }

    [Test]
    public async Task Traefik_WithoutAClassName_WarnsThatEveryWorkloadIngressIsRefused()
    {
        var entries = await RunAsync(null, "traefik");
        var withClass = await RunAsync("traefik", "traefik");

        var warning = entries.Single(entry => entry.Message == IngressControllerStartupCheck.BodyLimitNoClassMessage);
        await Assert.That(warning.Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(withClass.Any(entry => entry.Message == IngressControllerStartupCheck.BodyLimitNoClassMessage))
            .IsFalse();
    }

    [Test]
    public async Task Traefik_NamesTheLeftOutAnnotations_WithoutTheirValues()
    {
        var entries = await RunAsync("traefik", null,
            ("nginx.ingress.kubernetes.io/proxy-read-timeout", "secret-looking-value-300"),
            ("NGINX.ingress.kubernetes.io/proxy-body-size", "25m"),
            ("cert-manager.io/cluster-issuer", "letsencrypt"));

        await Assert.That(entries.Count).IsEqualTo(1);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).Contains("NGINX.ingress.kubernetes.io/proxy-body-size, nginx.ingress.kubernetes.io/proxy-read-timeout");
        await Assert.That(entries[0].Message).DoesNotContain("secret-looking-value-300");
        await Assert.That(entries[0].Message).DoesNotContain("cert-manager");
    }

    [Test]
    [Arguments("traefik", null)]
    [Arguments("public", "traefik")]
    [Arguments("public", " TRAEFIK ")]
    public async Task Traefik_WithTheActivatorDefaultBackend_WarnsThatTheActivatorIsUnavailable(string className,
        string? controller)
    {
        var entries = await RunAsync(className, controller,
            (" nginx.ingress.kubernetes.io/default-backend ", "octo-communication-controller-services"));

        await Assert.That(entries.Count).IsEqualTo(2);
        await Assert.That(entries[0].Message).Contains("nginx.ingress.kubernetes.io/default-backend");
        await Assert.That(entries[1].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[1].Message).IsEqualTo(IngressControllerStartupCheck.ActivatorUnavailableMessage);
    }

    [Test]
    public async Task Traefik_WithTheOnDemandActivator_SaysSo_AndDoesNotWarnThatTheActivatorIsUnavailable()
    {
        var entries = await RunAsync(new IngressOnDemandOptions { ActivatorService = "octo-communication-controller-services" },
            "traefik", null, ("nginx.ingress.kubernetes.io/default-backend", "octo-communication-controller-services"));

        await Assert.That(entries.Count).IsEqualTo(2);
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Information);
        await Assert.That(entries[0].Message).IsEqualTo(IngressControllerStartupCheck.OnDemandActiveMessage);
        await Assert.That(entries[1].Message).Contains("nginx.ingress.kubernetes.io/default-backend");
    }

    [Test]
    public async Task Traefik_WithAMalformedOnDemandSetting_WarnsWithoutTheValue()
    {
        var entries = await RunAsync(
            new IngressOnDemandOptions { ActivatorService = "octo-communication-controller-services", ProxyBodySize = "lots-of-mb" },
            "traefik", null);

        await Assert.That(entries).HasSingleItem();
        await Assert.That(entries[0].Level).IsEqualTo(LogLevel.Warning);
        await Assert.That(entries[0].Message).Contains("ProxyBodySize");
        await Assert.That(entries[0].Message).DoesNotContain("lots-of-mb");
    }

    [Test]
    public async Task IngressNginx_IgnoresTheOnDemandSettings()
    {
        var entries = await RunAsync(new IngressOnDemandOptions { ActivatorService = "Bad_Name" }, "nginx", null);

        await Assert.That(entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Traefik_EmptyAnnotationEntries_AreIgnored()
    {
        var entries = await RunAsync("traefik", null, ("nginx.ingress.kubernetes.io/default-backend", " "),
            (" ", "x"));

        await Assert.That(entries.Count).IsEqualTo(0);
    }

    [Test]
    public async Task TheRegistration_ResolvesTheStartupCheckAsAHostedService()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<OperatorOptions>();

        services.AddIngressControllerStartupCheck();

        await using var provider = services.BuildServiceProvider();
        await Assert.That(provider.GetServices<IHostedService>().OfType<IngressControllerStartupCheck>().Count())
            .IsEqualTo(1);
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
        var code = string.Join('\n',
            program.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal)));

        await Assert.That(Regex.Matches(code, @"builder\.Services\.AddIngressControllerStartupCheck\(\)").Count)
            .IsEqualTo(1);
    }
}
