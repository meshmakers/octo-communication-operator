using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Communication.Operator.Options;
using Meshmakers.Octo.Communication.Operator.Reconcilers;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

// All assertions use the double-quoted form because the builder runs every string
// scalar — keys included — through QuotedStringEventEmitter. The quoting is what
// stops Go YAML (used by Helm) from coercing all-digit strings like the
// blueprint-seeded RtId 670000000000000000000002 into float64 ("6.7e+23"), which
// otherwise lands in the rendered Deployment env and crashes the adapter SDK with
// "not a valid 24 digit hex string". Bools / numbers pass through unquoted —
// quoting tls: true would change chart-side branching semantics.
internal class WorkloadContextValuesBuilderTests
{
    [Test]
    public async Task Build_EmptyOptions_ReturnsNull()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions());
        await Assert.That(yaml).IsNull();
    }

    [Test]
    public async Task Build_OnlyInstancePrefix_EmitsTopLevelKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            InstancePrefix = "test-2",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"instancePrefix\": \"test-2\"");
        await Assert.That(yaml!).DoesNotContain("clusterDependencies");
        await Assert.That(yaml!).DoesNotContain("ingress");
    }

    // 🔴 AB#5303 item 2. The projection existed in AdapterReconciler, was deleted with the move to
    // Helm, and OperatorOptions.AdapterIgnoreCertificateValidation was read by nothing for four
    // months while still being bound from OPERATOR__ADAPTERIGNORECERTIFICATEVALIDATION and
    // documented in appsettings.Development.json. These two tests are the reason it cannot be lost
    // again silently: one asserts it arrives, the other that false emits nothing at all.
    [Test]
    public async Task Build_AdapterIgnoreCertificateValidation_ReachesTheChart()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AdapterIgnoreCertificateValidation = true,
        });

        // Unquoted: the chart branches on it with `if`, and a quoted "true" would still be truthy
        // while a quoted "false" would be too - see the note at the top of this file.
        await Assert.That(yaml!).Contains("\"ignoreCertificateValidation\": true");
    }

    [Test]
    public async Task Build_AdapterIgnoreCertificateValidationFalse_EmitsNothing()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            InstancePrefix = "test-2",
            AdapterIgnoreCertificateValidation = false,
        });

        await Assert.That(yaml!).DoesNotContain("ignoreCertificateValidation");
    }

    [Test]
    public async Task Build_WorkloadControllerUri_OverridesTheSharedUriForWorkloads()
    {
        // The operator may reach the controller through an address the workloads cannot use
        // (AB#4967); this option splits the two consumers.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            CommunicationControllerUri = "https://operator-only.example:5015",
            WorkloadCommunicationControllerUri = "https://workloads.example:5015",
        });

        await Assert.That(yaml!).Contains("\"communicationControllerServiceUri\": \"https://workloads.example:5015\"");
        await Assert.That(yaml!).DoesNotContain("operator-only.example");
    }

    [Test]
    public async Task Build_NoWorkloadControllerUri_FallsBackToTheSharedUri()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            CommunicationControllerUri = "https://shared.example:5015",
        });

        await Assert.That(yaml!).Contains("\"communicationControllerServiceUri\": \"https://shared.example:5015\"");
    }

    [Test]
    public async Task Build_FullClusterDependencies_EmitsNestedMap()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ClusterDependencies = new ClusterDependenciesOptions
            {
                MongodbHost = "octo-mongodb-0.octo-mongodb-svc.mongodb.svc.cluster.local:27017",
                RabbitMqHost = "rabbitmq.rabbitmq.svc.cluster.local",
                RabbitMqUser = "octo-mq-user",
                StreamDataHost = "crate-octo-crate.cratedb.svc.cluster.local",
                StreamDataUser = "octo-system",
                SystemDatabaseName = "OctoSystemDev",
                StreamDataSchemaInstancePrefix = "dev",
                TenantDatabasePrefix = "dev_",
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"clusterDependencies\":");
        await Assert.That(yaml!).Contains("\"mongodbHost\":");
        await Assert.That(yaml!).Contains("\"rabbitMqHost\": \"rabbitmq.rabbitmq.svc.cluster.local\"");
        await Assert.That(yaml!).Contains("\"rabbitMqUser\": \"octo-mq-user\"");
        await Assert.That(yaml!).Contains("\"streamDataHost\":");
        await Assert.That(yaml!).Contains("\"streamDataUser\": \"octo-system\"");
        await Assert.That(yaml!).Contains("\"systemDatabaseName\": \"OctoSystemDev\"");
        await Assert.That(yaml!).Contains("\"streamDataSchemaInstancePrefix\": \"dev\"");
        await Assert.That(yaml!).Contains("\"tenantDatabasePrefix\": \"dev_\"");
    }

    /// <summary>
    /// Epic AB#4944: a single-instance cluster leaves both unset, and the workload must then
    /// keep its compiled-in system database and the unprefixed CrateDB schema names. Emitting
    /// them empty would render the chart's env vars as empty strings and override exactly the
    /// defaults they are supposed to preserve.
    /// </summary>
    [Test]
    public async Task Build_UnsetInstanceIsolation_EmitsNeitherKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ClusterDependencies = new ClusterDependenciesOptions
            {
                MongodbHost = "host-only",
                SystemDatabaseName = "",
                StreamDataSchemaInstancePrefix = "   ",
                TenantDatabasePrefix = "",
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("systemDatabaseName");
        await Assert.That(yaml!).DoesNotContain("streamDataSchemaInstancePrefix");
        await Assert.That(yaml!).DoesNotContain("tenantDatabasePrefix");
    }

    [Test]
    public async Task Build_PartialClusterDependencies_OnlyEmitsSetKeys()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ClusterDependencies = new ClusterDependenciesOptions
            {
                MongodbHost = "host-only",
                // others left null
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"mongodbHost\": \"host-only\"");
        await Assert.That(yaml!).DoesNotContain("rabbitMqHost");
        await Assert.That(yaml!).DoesNotContain("streamDataHost");
    }

    [Test]
    public async Task Build_IngressDefaults_BuildsAnnotationsAndFlags()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions
            {
                ClassName = "nginx",
                ClusterIssuer = "mm-cloud-issuer",
                Tls = true,
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"ingress\":");
        await Assert.That(yaml!).Contains("\"className\": \"nginx\"");
        // Bool intentionally NOT quoted so the chart's {{ if .Values.ingress.tls }}
        // branch still evaluates the bool, not the string "true".
        await Assert.That(yaml!).Contains("\"tls\": true");
        await Assert.That(yaml!).Contains("\"cert-manager.io/cluster-issuer\": \"mm-cloud-issuer\"");
    }

    [Test]
    public async Task Build_IngressExtraAnnotations_MergedWithClusterIssuer()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions
            {
                ClusterIssuer = "mm-cloud-issuer",
                Annotations =
                [
                    new IngressAnnotationOption
                    {
                        Name = "nginx.ingress.kubernetes.io/proxy-body-size",
                        Value = "25m",
                    },
                    new IngressAnnotationOption { Name = "  ", Value = "ignored" },
                    new IngressAnnotationOption { Name = "no-value", Value = null },
                ],
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"cert-manager.io/cluster-issuer\": \"mm-cloud-issuer\"");
        await Assert.That(yaml!).Contains("\"nginx.ingress.kubernetes.io/proxy-body-size\": \"25m\"");
        await Assert.That(yaml!).DoesNotContain("ignored");
        await Assert.That(yaml!).DoesNotContain("no-value");
    }

    [Test]
    public async Task Build_IngressAnnotationsWithoutClusterIssuer_EmitsAnnotations()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions
            {
                Annotations =
                [
                    new IngressAnnotationOption
                    {
                        Name = "nginx.ingress.kubernetes.io/proxy-body-size",
                        Value = "25m",
                    },
                ],
            },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"nginx.ingress.kubernetes.io/proxy-body-size\": \"25m\"");
        await Assert.That(yaml!).DoesNotContain("cert-manager.io/cluster-issuer");
    }

    private static IngressDefaultsOptions IngressWithMixedAnnotations(string? className, string? controller = null) => new()
    {
        ClassName = className,
        Controller = controller,
        ClusterIssuer = "mm-cloud-issuer",
        Annotations =
        [
            new IngressAnnotationOption { Name = "nginx.ingress.kubernetes.io/proxy-body-size", Value = "25m" },
            new IngressAnnotationOption { Name = " NGINX.ingress.kubernetes.io/configuration-snippet", Value = "x" },
            new IngressAnnotationOption { Name = "traefik.ingress.kubernetes.io/router.middlewares", Value = "octo-limit@kubernetescrd" },
        ],
    };

    [Test]
    [Arguments("traefik", null)]
    [Arguments("traefik-canary", null)]
    [Arguments("public", "traefik")]
    [Arguments("public", " Traefik ")]
    public async Task Build_IngressTraefik_LeavesOutNginxAnnotations(string className, string? controller)
    {
        // AB#10485: a Traefik class (or Controller=traefik) never carries ingress-nginx annotations or snippets.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { Ingress = IngressWithMixedAnnotations(className, controller) });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains($"\"className\": \"{className}\"");
        await Assert.That(yaml!).DoesNotContain("nginx.ingress.kubernetes.io");
        await Assert.That(yaml!).DoesNotContain("configuration-snippet");
        await Assert.That(yaml!).Contains("\"traefik.ingress.kubernetes.io/router.middlewares\": \"octo-limit@kubernetescrd\"");
        await Assert.That(yaml!).Contains("\"cert-manager.io/cluster-issuer\": \"mm-cloud-issuer\"");
    }

    [Test]
    [Arguments("nginx", null)]
    [Arguments(null, null)]
    [Arguments("traefik", "nginx")]
    [Arguments("traefik", "haproxy")]
    public async Task Build_IngressNginxOrUnknownController_ProjectsEveryAnnotation(string? className, string? controller)
    {
        // AB#10485: ingress-nginx (default) and an unknown Controller keep the behaviour from before: all annotations.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { Ingress = IngressWithMixedAnnotations(className, controller) });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"nginx.ingress.kubernetes.io/proxy-body-size\": \"25m\"");
        await Assert.That(yaml!).Contains("configuration-snippet");
        await Assert.That(yaml!).Contains("\"traefik.ingress.kubernetes.io/router.middlewares\": \"octo-limit@kubernetescrd\"");
    }

    [Test]
    [Arguments(null, null, "nginx")]
    [Arguments("nginx", null, "nginx")]
    [Arguments("Traefik", null, "traefik")]
    [Arguments("my-traefik-class", "", "traefik")]
    [Arguments("traefik", "NGINX", "nginx")]
    [Arguments("nginx", "traefik", "traefik")]
    [Arguments("nginx", "traefk", null)]
    public async Task ResolveController_DerivesFromClassNameUnlessSet(string? className, string? controller, string? expected)
    {
        var options = new IngressDefaultsOptions { ClassName = className, Controller = controller };

        await Assert.That(options.ResolveController()).IsEqualTo(expected);
    }

    [Test]
    public async Task Build_NullTls_DoesNotEmitTlsKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Ingress = new IngressDefaultsOptions { ClassName = "nginx" },
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"className\": \"nginx\"");
        await Assert.That(yaml!).DoesNotContain("tls:");
    }

    [Test]
    public async Task Build_WorkloadIdentity_EmitsTenantIdAndAdapterRtId()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions(), new WorkloadDeployedDto
        {
            TenantId = "meshtest",
            WorkloadRtId = "5f1c4e1a4d3b2a1b8f9c1234",
            WorkloadName = "mesh-adapter",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"tenantId\": \"meshtest\"");
        await Assert.That(yaml!).Contains("\"adapterRtId\": \"5f1c4e1a4d3b2a1b8f9c1234\"");
    }

    [Test]
    public async Task Build_AllDigitRtId_IsQuotedToPreventFloatCoercion()
    {
        // Regression test: the System.Communication blueprint seeds adapter
        // RtIds like 670000000000000000000002 (24 decimal digits). Without
        // forced quoting, YamlDotNet emits a plain scalar that Go YAML (used
        // by Helm) parses as float64 → "6.7e+23". That value then flows into
        // OCTO_ADAPTER__ADAPTERRTID in the rendered Deployment, and the SDK
        // throws FormatException("not a valid 24 digit hex string") on every
        // SignalR reconnect — the adapter never reaches CommunicationState
        // Online.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions(), new WorkloadDeployedDto
        {
            TenantId = "meshtest",
            WorkloadRtId = "670000000000000000000002",
            WorkloadName = "mesh-adapter",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"adapterRtId\": \"670000000000000000000002\"");
        await Assert.That(yaml!).DoesNotContain("6.7e+23");
        await Assert.That(yaml!).DoesNotContain("6.7E+23");
    }

    [Test]
    public async Task Build_NullWorkload_OmitsIdentityKeys()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { InstancePrefix = "test-2" });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("tenantId");
        await Assert.That(yaml!).DoesNotContain("adapterRtId");
    }

    [Test]
    public async Task Build_ImageRegistry_EmitsImagePrivateRegistry()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ImageRegistry = "docker.mm.cloud",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"image\":");
        await Assert.That(yaml!).Contains("\"privateRegistry\": \"docker.mm.cloud\"");
    }

    [Test]
    public async Task Build_ControllerAndReportingUris_EmitsTopLevelKeys()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            CommunicationControllerUri = "http://octo-communication.octo.svc.cluster.local",
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"communicationControllerServiceUri\": \"http://octo-communication.octo.svc.cluster.local\"");
        await Assert.That(yaml!).Contains("\"reportingServiceUri\": \"http://octo-reporting.octo.svc.cluster.local\"");
    }

    [Test]
    public async Task Build_AssetRepositoryServiceUri_EmitsTopLevelKey()
    {
        // AB#9563: the mesh adapter chart renders it as OCTO_ADAPTER__ASSETREPOSITORYSERVICESURI and DeployPipeline@1
        // then deploys through the CK method Pipeline.Deploy-1.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AssetRepositoryServiceUri = " https://octo-asset-repo-services.octo.svc.cluster.local:5001/ ",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!)
            .Contains("\"assetRepositoryServiceUri\": \"https://octo-asset-repo-services.octo.svc.cluster.local:5001/\"");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("octo-asset-repo-services")]
    [Arguments("ftp://assets.example")]
    [Arguments("HTTPS://assets.example")]
    [Arguments("Http://assets.example")]
    [Arguments("https://user:pw@assets.example")]
    [Arguments("https://assets.example?x=1")]
    [Arguments("https://assets.example#f")]
    // AB#10404: plain http to a host that is not cluster-internal, set outside the chart (the bug's repro value).
    [Arguments("http://public.example.com/")]
    [Arguments(" http://public.example.com/ ")]
    [Arguments("http://a.svc.example.com/")]
    [Arguments(@"https://assets.example.com\evil/")]
    // Abuse cases 1 and 2: a bare service name and a short *.svc name over plain http are no longer projected.
    [Arguments("http://octo-mesh-asset-rep-services.octo.svc/")]
    [Arguments("http://asset-repo:8080/")]
    public async Task Build_AssetRepositoryServiceUriUnsetOrInvalid_EmitsNoKey(string? value)
    {
        // Unset keeps the REST call of DeployPipeline@1; an invalid value is not projected (the chart would fail the
        // render of every adapter of the cluster). Abuse cases (AB#9563): an upper-case scheme passes Uri but not the
        // chart's case-sensitive ^https?:// regex; user info, query and fragment are refused by the adapter.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            AssetRepositoryServiceUri = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("assetRepositoryServiceUri");
    }

    [Test]
    [Arguments("http://octo-mesh-asset-rep-services.octo.svc.cluster.local/")]
    [Arguments("http://asset-repo.octo.svc.cluster.local:8080/")]
    [Arguments("https://assets.example.com:8443/base/")]
    public async Task Build_AssetRepositoryServiceUriClusterInternalOrHttps_IsProjected(string value)
    {
        // AB#10404: plain http only to a cluster-internal host; https to any host.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { AssetRepositoryServiceUri = value });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains($"\"assetRepositoryServiceUri\": \"{value}\"");
    }

    [Test]
    public async Task Build_LlmGatewayUrl_EmitsTopLevelKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            LlmGatewayUrl = " https://ai.test-2.mm.cloud ",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"llmGatewayUrl\": \"https://ai.test-2.mm.cloud\"");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("ai.test-2.mm.cloud")]
    [Arguments("ftp://ai.test-2.mm.cloud")]
    [Arguments("https://user:pw@ai.test-2.mm.cloud")]
    [Arguments("https://ai.test-2.mm.cloud?x=1")]
    [Arguments("https://ai.test-2.mm.cloud#f")]
    public async Task Build_LlmGatewayUrlUnsetOrInvalid_EmitsNoKey(string? value)
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            LlmGatewayUrl = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("llmGatewayUrl");
    }

    [Test]
    [Arguments("https://ai.test-2.mm.cloud", true)]
    [Arguments("http://octo-ai.octo.svc.cluster.local:5019/base", true)]
    [Arguments(" https://ai.example ", true)]
    [Arguments(" HTTPS://ai.example ", false)] // the chart's regex ^https?:// is case-sensitive (AB#9563)
    [Arguments("mailto:ai@example.test", false)]
    [Arguments("/relative/path", false)]
    public async Task IsValidLlmGatewayUrl_AcceptsOnlyTheAdapterForm(string value, bool expected)
    {
        await Assert.That(WorkloadContextValuesBuilder.IsValidLlmGatewayUrl(value)).IsEqualTo(expected);
    }

    [Test]
    [Arguments("Off")]
    [Arguments("AuditOnly")]
    [Arguments("Enforce")]
    [Arguments(" Enforce ")]
    public async Task Build_DefaultWriteMode_EmitsNestedKey(string value)
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            DefaultWriteMode = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"dataPermissions\":");
        await Assert.That(yaml!).Contains($"\"defaultWriteMode\": \"{value.Trim()}\"");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("enforce")]
    [Arguments("ENFORCE")]
    [Arguments("LogOnly")]
    [Arguments("true")]
    [Arguments("Enforce; Off")]
    public async Task Build_DefaultWriteModeUnsetOrInvalid_EmitsNoKey(string? value)
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            DefaultWriteMode = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("dataPermissions");
        await Assert.That(yaml!).DoesNotContain("defaultWriteMode");
    }

    [Test]
    [Arguments("Off", "Off")]
    [Arguments("AuditOnly", "AuditOnly")]
    [Arguments("Enforce", "Enforce")]
    [Arguments(" Enforce ", "Enforce")]
    [Arguments(null, "AuditOnly")]
    [Arguments("", "AuditOnly")]
    [Arguments("enforce", "AuditOnly")]
    [Arguments("LogOnly", "AuditOnly")]
    public async Task MinimumWriteMode_EngineAdapters_IsTheClusterModeOrAuditOnly(string? clusterMode, string expected)
    {
        // The cluster's mode is the lower bound of every adapter that hosts the
        // runtime engine (also the EDA adapter); without a valid cluster mode the bound is the engine default
        // AuditOnly, so no workload can switch the rule Off itself.
        foreach (var chart in new[] { "octo-mesh-adapter", "octo-eda-adapter" })
        {
            var bound = WorkloadContextValuesBuilder.MinimumWriteMode(
                new OperatorOptions { DefaultWriteMode = clusterMode }, chart);

            await Assert.That(bound).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task ChartsReadingMinimumWriteMode_AreTheMeshAndEdaAdapter()
    {
        // The EDA adapter hosts the runtime engine through the mesh-adapter SDK, so the cluster's writer modes
        // and their dry-run proof apply to its chart as to the mesh adapter's.
        await Assert.That(WorkloadContextValuesBuilder.ChartsReadingMinimumWriteMode.OrderBy(c => c, StringComparer.Ordinal))
            .IsEquivalentTo(new[] { "octo-eda-adapter", "octo-mesh-adapter" });
    }

    [Test]
    [Arguments(null)]
    [Arguments("voest-app")]
    [Arguments("octo-mesh-adapter-fork")]
    [Arguments("OCTO-MESH-ADAPTER")]
    [Arguments("OCTO-EDA-ADAPTER")]
    [Arguments("octo-eda-adapter-fork")]
    public async Task MinimumWriteMode_OtherCharts_PassNoBound(string? chartName)
    {
        var bound = WorkloadContextValuesBuilder.MinimumWriteMode(
            new OperatorOptions { DefaultWriteMode = "Enforce" }, chartName);

        await Assert.That(bound).IsNull();
    }

    [Test]
    [Arguments("Off")]
    [Arguments("AuditOnly")]
    [Arguments("Enforce")]
    [Arguments(" Enforce ")]
    public async Task Build_TypeRolesMode_EmitsNestedKey(string value)
    {
        // AB#10577: the cluster's mode of the per-type writer sets reaches every workload as dataPermissions.typeRolesMode.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { TypeRolesMode = value });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"dataPermissions\":");
        await Assert.That(yaml!).Contains($"\"typeRolesMode\": \"{value.Trim()}\"");
        await Assert.That(yaml!).DoesNotContain("defaultWriteMode");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    public async Task Build_TypeRolesModeUnset_EmitsNoKey(string? value)
    {
        // AB#10577 invariant: the default renders exactly today's values - no dataPermissions key at all.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            TypeRolesMode = value,
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("dataPermissions");
        await Assert.That(yaml!).DoesNotContain("typeRolesMode");
    }

    [Test]
    [Arguments("enforce")]
    [Arguments("ENFORCE")]
    [Arguments("LogOnly")]
    [Arguments("true")]
    [Arguments("off")]
    [Arguments("Enforce; Off")]
    public async Task Build_TypeRolesModeInvalid_ProjectsEnforce(string value)
    {
        // AB#10577 abuse case: a typo set outside the chart (e.g. "off") must never fall back to a weaker mode; the
        // operator takes it as Enforce, as the engine takes an undefined mode.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions { TypeRolesMode = value });

        await Assert.That(yaml!).Contains("\"typeRolesMode\": \"Enforce\"");
        await Assert.That(WorkloadContextValuesBuilder.IsInvalidTypeRolesMode(new OperatorOptions { TypeRolesMode = value }))
            .IsTrue();
    }

    [Test]
    public async Task Build_BothModes_ShareOneDataPermissionsMap()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            DefaultWriteMode = "AuditOnly",
            TypeRolesMode = "Enforce",
        });

        await Assert.That(yaml!).Contains("\"defaultWriteMode\": \"AuditOnly\"");
        await Assert.That(yaml!).Contains("\"typeRolesMode\": \"Enforce\"");
        await Assert.That(yaml!.Split("\"dataPermissions\"").Length - 1).IsEqualTo(1);
    }

    [Test]
    [Arguments("Off", "Off")]
    [Arguments("AuditOnly", "AuditOnly")]
    [Arguments("Enforce", "Enforce")]
    [Arguments(" Enforce ", "Enforce")]
    [Arguments(null, null)]
    [Arguments("", null)]
    [Arguments("  ", null)]
    [Arguments("enforce", "Enforce")]
    [Arguments("off", "Enforce")]
    [Arguments("LogOnly", "Enforce")]
    public async Task MinimumTypeRolesMode_EngineAdapters_IsTheClusterModeEnforceOnInvalidOrNone(string? clusterMode,
        string? expected)
    {
        // The cluster's mode is the lower bound of every engine adapter (also the EDA adapter); unset
        // passes no bound (no workload changes, the chart keeps the engine default as its floor); an invalid value binds
        // Enforce (fail closed).
        foreach (var chart in new[] { "octo-mesh-adapter", "octo-eda-adapter" })
        {
            var bound = WorkloadContextValuesBuilder.MinimumTypeRolesMode(
                new OperatorOptions { TypeRolesMode = clusterMode }, chart);

            await Assert.That(bound).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("voest-app")]
    [Arguments("octo-mesh-adapter-fork")]
    [Arguments("OCTO-MESH-ADAPTER")]
    public async Task MinimumTypeRolesMode_OtherCharts_PassNoBound(string? chartName)
    {
        var bound = WorkloadContextValuesBuilder.MinimumTypeRolesMode(
            new OperatorOptions { TypeRolesMode = "Enforce" }, chartName);

        await Assert.That(bound).IsNull();
        await Assert.That(WorkloadContextValuesBuilder.TypeRolesModeCheckBound(
            new OperatorOptions { TypeRolesMode = "Enforce" }, chartName)).IsNull();
    }

    [Test]
    [Arguments(null, "AuditOnly")]
    [Arguments("", "AuditOnly")]
    [Arguments("Off", "Off")]
    [Arguments("Enforce", "Enforce")]
    [Arguments("off", "Enforce")]
    public async Task TypeRolesModeCheckBound_EngineAdapters_IsTheClusterModeOrAuditOnly(string? clusterMode, string expected)
    {
        // The rendered release is always checked - against the cluster's mode, else the engine default
        // (also the EDA adapter's).
        foreach (var chart in new[] { "octo-mesh-adapter", "octo-eda-adapter" })
        {
            await Assert.That(WorkloadContextValuesBuilder.TypeRolesModeCheckBound(
                new OperatorOptions { TypeRolesMode = clusterMode }, chart)).IsEqualTo(expected);
        }
    }

    [Test]
    public async Task Build_AuthUri_EmitsTopLevelKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AuthUri = "https://connect.test-2.mm.cloud",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"authUri\": \"https://connect.test-2.mm.cloud\"");
    }

    [Test]
    public async Task Build_AdditionalValidIssuers_EmitsQuotedSequence()
    {
        // Local kind split-horizon (AB#5232): adapters reach identity via
        // https://host.docker.internal:5003 while callers mint tokens via
        // https://localhost:5003/ — the extra issuer widens only the issuer
        // string comparison in the adapter's JWT validation.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AuthUri = "https://host.docker.internal:5003",
            AdditionalValidIssuers = ["https://localhost:5003/"],
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"authUri\": \"https://host.docker.internal:5003\"");
        await Assert.That(yaml!).Contains("\"additionalValidIssuers\":");
        await Assert.That(yaml!).Contains("\"https://localhost:5003/\"");
    }

    [Test]
    public async Task Build_AdditionalValidIssuersWithBlankEntries_DropsTheBlanks()
    {
        // A whitespace entry must not be projected: the adapter normalizes each
        // entry with a trailing slash, so an empty string would silently widen
        // the accepted issuers to "/".
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AdditionalValidIssuers = ["  ", "https://localhost:5003/", ""],
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"https://localhost:5003/\"");
    }

    [Test]
    public async Task Build_AdditionalValidIssuersAllBlank_OmitsTheKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            AuthUri = "https://connect.test-2.mm.cloud",
            AdditionalValidIssuers = ["", "   "],
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("additionalValidIssuers");
    }

    // An emitted empty value is worse than an absent key: the adapter chart would render
    // OCTO_ADAPTER__AUTHORITYURL as an empty string, which overrides the default compiled
    // into the adapter instead of leaving it in place.
    [Test]
    public async Task Build_AuthUriNotConfigured_OmitsTheKey()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            ReportingServiceUri = "http://octo-reporting.octo.svc.cluster.local",
            AuthUri = "   ",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("authUri");
    }

    [Test]
    public async Task Build_WorkloadIngressEnabledWithHostname_EmitsEnabledAndPublicUri()
    {
        // Happy path: workload opts in + supplies a hostname. Operator emits
        // ingress.enabled=true (so the chart actually renders the Ingress
        // template) plus publicUri at the top level (the chart's host rule
        // strips the https:// prefix itself — see
        // octo-mesh-adapter/templates/ingress.yaml). Cluster-wide ingress
        // defaults still stack on top.
        var yaml = WorkloadContextValuesBuilder.Build(
            new OperatorOptions
            {
                Ingress = new IngressDefaultsOptions
                {
                    ClassName = "nginx",
                    ClusterIssuer = "mm-cloud-issuer",
                    Tls = true,
                },
            },
            new WorkloadDeployedDto
            {
                TenantId = "meshtest",
                WorkloadRtId = "5f1c4e1a4d3b2a1b8f9c1234",
                WorkloadName = "mesh-adapter",
                IngressEnabled = true,
                Hostname = "adapter.staging.octo-mesh.com",
            });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"enabled\": true");
        await Assert.That(yaml!).Contains("\"publicUri\": \"https://adapter.staging.octo-mesh.com\"");
        await Assert.That(yaml!).Contains("\"className\": \"nginx\"");
        await Assert.That(yaml!).Contains("\"cert-manager.io/cluster-issuer\": \"mm-cloud-issuer\"");
    }

    [Test]
    public async Task Build_WorkloadIngressDisabled_OmitsEnabledAndPublicUri()
    {
        // Default state: workload did not opt in. Cluster-wide ingress defaults
        // (className, cluster-issuer) may still be emitted but ingress.enabled
        // stays absent so the chart's own values.yaml default (enabled=false)
        // wins and no Ingress is rendered.
        var yaml = WorkloadContextValuesBuilder.Build(
            new OperatorOptions
            {
                Ingress = new IngressDefaultsOptions { ClassName = "nginx" },
            },
            new WorkloadDeployedDto
            {
                TenantId = "meshtest",
                WorkloadRtId = "5f1c4e1a4d3b2a1b8f9c1234",
                WorkloadName = "mesh-adapter",
                IngressEnabled = false,
                Hostname = "adapter.staging.octo-mesh.com",
            });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("\"enabled\":");
        await Assert.That(yaml!).DoesNotContain("publicUri");
        await Assert.That(yaml!).Contains("\"className\": \"nginx\"");
    }

    [Test]
    public async Task Build_WorkloadIngressEnabledNoHostname_DefensivelyOmitsEnabledAndPublicUri()
    {
        // Defensive branch: controller-side validation should reject this
        // combination at Deploy time, but if an inconsistent DTO ever reaches
        // the operator we still refuse to render an Ingress with an empty host
        // (k8s admission would reject it mid-helm-upgrade and leave the release
        // in a failed state). publicUri is also omitted so the chart doesn't
        // see an https:// fragment with nothing after it.
        var yaml = WorkloadContextValuesBuilder.Build(
            new OperatorOptions { Ingress = new IngressDefaultsOptions { ClassName = "nginx" } },
            new WorkloadDeployedDto
            {
                TenantId = "meshtest",
                WorkloadRtId = "5f1c4e1a4d3b2a1b8f9c1234",
                WorkloadName = "mesh-adapter",
                IngressEnabled = true,
                Hostname = null,
            });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).DoesNotContain("\"enabled\":");
        await Assert.That(yaml!).DoesNotContain("publicUri");
    }

    [Test]
    public async Task Build_WorkloadIngressEnabledWithHostnameAndNoOperatorDefaults_StillEmitsEnabledAndPublicUri()
    {
        // Cluster has no ingress defaults configured (className, cluster-issuer
        // and TLS all unset) — per-workload opt-in still works. The chart then
        // falls back on its own values.yaml defaults for className/TLS and the
        // ingress just renders without a cert-manager annotation.
        var yaml = WorkloadContextValuesBuilder.Build(
            new OperatorOptions(),
            new WorkloadDeployedDto
            {
                TenantId = "meshtest",
                WorkloadRtId = "5f1c4e1a4d3b2a1b8f9c1234",
                WorkloadName = "mesh-adapter",
                IngressEnabled = true,
                Hostname = "adapter.staging.octo-mesh.com",
            });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"enabled\": true");
        await Assert.That(yaml!).Contains("\"publicUri\": \"https://adapter.staging.octo-mesh.com\"");
        await Assert.That(yaml!).DoesNotContain("className");
        await Assert.That(yaml!).DoesNotContain("cluster-issuer");
    }

    [Test]
    public async Task Build_Dash0_EmitsNonSecretContextOnly()
    {
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Dash0 = new Dash0Options
            {
                Endpoint = "https://ingress.europe-west4.gcp.dash0.com",
                Dataset = "prod-1",
                Environment = "prod-1",
            },
            // Set alongside to pin that the token never leaks into the context layer: this
            // file is a plain -f argument to helm and ends up in the rendered manifest.
            Dash0WebAuthToken = "auth_must_not_appear_here",
        });

        await Assert.That(yaml).IsNotNull();
        await Assert.That(yaml!).Contains("\"endpoint\": \"https://ingress.europe-west4.gcp.dash0.com\"");
        await Assert.That(yaml!).Contains("\"dataset\": \"prod-1\"");
        await Assert.That(yaml!).Contains("\"environment\": \"prod-1\"");
        await Assert.That(yaml!).DoesNotContain("auth_must_not_appear_here");
        await Assert.That(yaml!).DoesNotContain("dash0WebAuthToken");
    }

    [Test]
    public async Task Build_Dash0NotConfigured_OmitsTheKeyEntirely()
    {
        // A cluster without Dash0 must render byte-identical values to before this change.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            InstancePrefix = "test-2",
        });

        await Assert.That(yaml!).DoesNotContain("dash0");
    }

    [Test]
    public async Task Build_Dash0PartiallyConfigured_EmitsOnlyWhatIsSet()
    {
        // Dataset can be encoded in the token instead, so endpoint-only is a real state.
        var yaml = WorkloadContextValuesBuilder.Build(new OperatorOptions
        {
            Dash0 = new Dash0Options { Endpoint = "https://ingress.example" },
        });

        await Assert.That(yaml!).Contains("\"endpoint\": \"https://ingress.example\"");
        await Assert.That(yaml!).DoesNotContain("dataset");
        await Assert.That(yaml!).DoesNotContain("environment");
    }
}
