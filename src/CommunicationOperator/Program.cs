using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using k8s;
using KubeOps.Abstractions.Builder;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using KubeOps.Operator.Web.Builder;
using KubeOps.Operator.Web.Certificates;
using Meshmakers.Octo.Communication.Operator.Diagnostics;
using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Meshmakers.Octo.Communication.Operator.Services;
using Meshmakers.Octo.Communication.Operator.Watching;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NLog;
using NLog.Web;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

// Needed if config directory needs to be created newly
//Environment.SetEnvironmentVariable("CFSSL_EXECUTABLES_PATH", "/Users/gerald/RiderProjects/meshmakers/octo-communication-operator/tools");

// NLog: set up the logger first to catch all errors
var nLogFactory = LogManager.Setup().RegisterNLogWeb().LoadConfigurationFromFile("nlog.config").LogFactory;
var logger = nLogFactory.GetCurrentClassLogger();

#if DEBUG || DEBUGL
// Bootstrap configuration just to read OperatorOptions before the DI graph
// exists — Kestrel and KubeOps need the dev webhook host/port up front so
// they can bind and so KubeOps can register the MutatingWebhookConfiguration
// with the right URL.
var bootstrapConfig = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true)
    .AddJsonFile($"appsettings.{Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? "Production"}.json", optional: true)
    .AddEnvironmentVariables(prefix: "OCTO_")
    .Build();
var bootstrapOperatorOptions = bootstrapConfig.GetSection("Operator").Get<OperatorOptions>() ?? new OperatorOptions();

string ip = !string.IsNullOrWhiteSpace(bootstrapOperatorOptions.DevWebhookHost)
    ? bootstrapOperatorOptions.DevWebhookHost
    : GetFirstNonLoopbackIPv4()
        ?? throw new InvalidOperationException(
            "Could not auto-detect a non-loopback IPv4 address. Set Operator:DevWebhookHost in appsettings.Development.json or via OCTO_OPERATOR__DEVWEBHOOKHOST.");
ushort port = bootstrapOperatorOptions.DevWebhookPort;
logger.Info("Dev webhook endpoint: https://{Ip}:{Port}", ip, port);

using CertificateGenerator generator = new CertificateGenerator(ip);
using X509Certificate2 cert = generator.Server.CopyServerCertWithPrivateKey();

static string? GetFirstNonLoopbackIPv4()
{
    return NetworkInterface.GetAllNetworkInterfaces()
        .Where(nic => nic.OperationalStatus == OperationalStatus.Up
                      && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
        .Select(ua => ua.Address)
        .Where(a => a.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(a)
                    && !a.ToString().StartsWith("169.254.")) // skip APIPA / link-local
        .Select(a => a.ToString())
        .FirstOrDefault();
}
#endif

try
{
    logger.Debug("init main");

    var builder = WebApplication.CreateBuilder(args);
    // AB#10274 piece C: OCTO_-prefixed variables (OCTO_WORKLOADALLOWLIST__*, the same names the communication
    // controller reads) reach the host configuration with the prefix stripped, as they already do for the
    // bootstrap configuration above.
    builder.Configuration.AddEnvironmentVariables(prefix: "OCTO_");

#if DEBUG || DEBUGL
    builder.WebHost.ConfigureKestrel(serverOptions =>
    {
        serverOptions.Listen(IPAddress.Any, port,
             listenOptions => { listenOptions.UseHttps(cert); });
    });
#endif

    // NLog: Setup NLog for Dependency injection
    builder.Logging.ClearProviders();
    builder.Logging.SetMinimumLevel(LogLevel.Trace);
    builder.Host.UseNLog();
    
    builder.Services
        .AddKubernetesOperator(settings =>
        {
            var watchNamespace = builder.Configuration["Operator:WatchNamespace"];
            if (!string.IsNullOrWhiteSpace(watchNamespace))
            {
                settings.WithNamespace(watchNamespace);
            }
        })
        .RegisterComponents()
#if DEBUG || DEBUGL
        .UseCertificateProvider(port, ip, generator)
#endif
        ;

    builder.Services.AddHealthChecks();

    builder.Services
        .AddControllers();

    builder.Services.Configure<OperatorOptions>(builder.Configuration.GetSection("Operator"));
    // AB#10274 piece C: the operator's own copy of the cluster's workload allow-list; an invalid mode stops the start.
    builder.Services.AddWorkloadAllowList(builder.Configuration);
    builder.Services.AddSingleton<IDeploymentSiteService, DeploymentSiteService>();
    // AB#6898: watch falls back to classic list+watch when the API server refuses the consistent watch start.
    builder.Services.AddSingleton<WatchModeState>();
    builder.Services.AddSingleton<IKubernetesClient, WatchFallbackKubernetesClient>();
    builder.Services.AddSingleton<IKubernetes>(_ =>
    {
        KubernetesClientConfiguration config;
        try
        {
            config = KubernetesClientConfiguration.InClusterConfig();
        }
        catch
        {
            // Fall back to kubeconfig for local development
            config = KubernetesClientConfiguration.BuildConfigFromConfigFile();
        }
        return new Kubernetes(config);
    });
    builder.Services.AddSingleton<IDeploymentSiteKubernetesGateway, DeploymentSiteKubernetesGateway>();
    builder.Services.AddSingleton<IDeploymentSiteManager, DeploymentSiteManager>();
    builder.Services.AddSingleton<IHelmProcessInvoker, HelmProcessInvoker>();
    builder.Services.AddSingleton<IHelmRunner, HelmRunner>();
    builder.Services.AddSingleton<IWorkloadDiagnosticsCollector, WorkloadDiagnosticsCollector>();
    builder.Services.AddSingleton<IWorkloadReconciler, WorkloadReconciler>();
    // AB#5062 - the operator's own service credential for /operatorHub.
    // The access token object is a singleton because the SDK's SignalR client reads it on every
    // (re)connect: OperatorAccessTokenService writes into the very instance
    // OperatorHubClientFactory hands to the hub client, so a refresh reaches the next reconnect
    // without any notification path. Registered as a hosted service BEFORE OperatorHubService so
    // that its StartAsync (which acquires the first token) completes before the hub connects -
    // hosted services are started sequentially.
    // AB#10404 - one WARN at startup (without the value) when Operator:AssetRepositoryServiceUri breaks the
    // https-unless-cluster-internal rule; such a value is not projected into the workloads.
    // The registration lives in AddAssetRepositoryUriStartupCheck; a source guard test pins this call.
    builder.Services.AddAssetRepositoryUriStartupCheck();
    // AB#10577 - one WARN at startup when Operator:TypeRolesMode is set to an unknown value, which the operator takes as
    // Enforce (fail closed). A source guard test pins this call.
    builder.Services.AddTypeRolesModeStartupCheck();
    // AB#10485 - WARN at startup for an unknown Operator:Ingress:Controller and, under Traefik, for the ingress-nginx
    // annotations left out of the workloads (the activator's default-backend included). A source guard test pins this call.
    builder.Services.AddIngressControllerStartupCheck();
    builder.Services.AddOperatorServiceAccountStartupCheck();
    builder.Services.AddSingleton<IServiceClientAccessToken, ServiceClientAccessToken>();
    builder.Services
        .AddSingleton<IConfigureOptions<AuthenticatorOptions>, ConfigureOperatorAuthenticatorOptions>();
    builder.Services.AddSingleton<IAuthenticatorClient, AuthenticatorClient>();
    builder.Services.AddSingleton<OperatorAccessTokenService>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorAccessTokenService>());
    builder.Services.AddSingleton<IOperatorHubClientFactory, OperatorHubClientFactory>();
    // OperatorHubService is the SignalR client lifecycle owner AND the
    // IOperatorHubInvoker implementation that other services (DeploymentSiteService)
    // call into. Register as a concrete singleton, then expose both
    // interface forwards + the hosted-service registration.
    builder.Services.AddSingleton<OperatorHubService>();
    builder.Services.AddSingleton<IOperatorHubInvoker>(sp => sp.GetRequiredService<OperatorHubService>());
    builder.Services.AddHostedService(sp => sp.GetRequiredService<OperatorHubService>());
    builder.Services.AddScoped<IDiagnosticsService, DiagnosticsService>();

    var app = builder.Build();

    app.UseRouting();
    app.UseDeveloperExceptionPage();
    app.MapControllers();


    app.MapHealthChecks("/health/ready", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("ready")
    });

    app.MapHealthChecks("/health/live", new HealthCheckOptions
    {
        Predicate = check => check.Tags.Contains("live")
    });

    await app.RunAsync();
}
catch (Exception ex)
{
    //NLog: catch setup errors
    logger.Error(ex, "Stopped program because of exception");
    throw;
}
finally
{
    // Ensure to flush and stop internal timers/threads before application-exit (Avoid segmentation fault on Linux)
    LogManager.Shutdown();
}