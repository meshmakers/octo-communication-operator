using Meshmakers.Octo.Communication.Operator.Helm;
using Meshmakers.Octo.Communication.Operator.Options;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Helm;

internal class HelmRunnerTests
{
    private readonly IHelmProcessInvoker _invoker = Substitute.For<IHelmProcessInvoker>();
    private readonly OperatorOptions _options = new();
    private readonly HelmRunner _runner;

    public HelmRunnerTests()
    {
        _runner = new HelmRunner(_invoker, NullLogger<HelmRunner>.Instance, new OptionsWrapper<OperatorOptions>(_options));
        // Default: success.
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, string.Empty, string.Empty));
        // A dry run prints the release as JSON (-o json, AB#10274).
        _invoker.InvokeAsync(Arg.Is<IReadOnlyList<string>>(a => a.Contains("--dry-run=server")), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, MinimalReleaseJson, string.Empty));
    }

    private const string MinimalReleaseJson = """{"name":"rel","manifest":"","hooks":[]}""";

    /// <summary>AB#6471: the desired-state stamp travels as <c>--description</c> on the real install only.</summary>
    [Test]
    public async Task UpgradeInstallAsync_WithDescription_PassesItToHelm()
    {
        await _runner.UpgradeInstallAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), "octo-deploy:abc", CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => a.Zip(a.Skip(1)).Any(p => p.First == "--description" && p.Second == "octo-deploy:abc")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallDryRunAsync_NeverCarriesADescription()
    {
        await _runner.UpgradeInstallDryRunAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => !a.Contains("--description")), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ParseLatestRevision_ReadsTheDescription()
    {
        const string json = """
            [{"revision":1,"status":"superseded","description":"Install complete"},
             {"revision":2,"status":"deployed","description":"octo-deploy:abc"}]
            """;

        var latest = _runner.ParseLatestRevision(json, "rel");

        await Assert.That(latest!.Revision).IsEqualTo(2);
        await Assert.That(latest.IsDeployed).IsTrue();
        await Assert.That(latest.Description).IsEqualTo("octo-deploy:abc");
    }

    /// <summary>
    ///     🔴 AB#5325 — <c>--force-conflicts</c> is opt-in. It overwrites whatever a person set on the
    ///     object by hand, on every deploy from then on, so the default must not carry it.
    /// </summary>
    [Test]
    public async Task UpgradeInstallAsync_ByDefault_DoesNotForceConflicts()
    {
        await _runner.UpgradeInstallAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), null, CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => !a.Contains("--force-conflicts")), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_WithTheOptionOn_ForcesConflicts()
    {
        _options.Helm.ForceConflicts = true;

        await _runner.UpgradeInstallAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), null, CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => a.Contains("--force-conflicts")), Arg.Any<CancellationToken>());
    }

    /// <summary>
    ///     The pre-flight answers "would this apply". Forcing its way past an ownership conflict would
    ///     answer a question nobody asked, so the flag never reaches the dry run — even when it is on.
    /// </summary>
    [Test]
    public async Task UpgradeInstallDryRunAsync_NeverForcesConflicts()
    {
        _options.Helm.ForceConflicts = true;

        await _runner.UpgradeInstallDryRunAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => !a.Contains("--force-conflicts")), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task EnsureRepoAsync_WithoutAuth_RunsRepoAddAndUpdate()
    {
        await _runner.EnsureRepoAsync("acme", "https://acme.github.io/charts", null, null, CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[] { "repo", "add", "acme", "https://acme.github.io/charts", "--force-update" })),
            Arg.Any<CancellationToken>());
        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[] { "repo", "update", "acme" })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task EnsureRepoAsync_WithCredentials_AddsUsernamePasswordFlags()
    {
        await _runner.EnsureRepoAsync("priv", "https://priv.example.com/charts", "octo-bot", "secret-pat",
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "repo", "add", "priv", "https://priv.example.com/charts", "--force-update",
                    "--username", "octo-bot", "--password", "secret-pat",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task EnsureRepoAsync_RepoAddFails_ThrowsHelmException()
    {
        _invoker.InvokeAsync(Arg.Is<IReadOnlyList<string>>(a => a[0] == "repo" && a[1] == "add"),
                Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, "stdout", "Error: failed to fetch"));

        await Assert.That(async () => await _runner.EnsureRepoAsync("acme", "https://nope", null, null,
            CancellationToken.None))
            .Throws<HelmException>();
    }

    [Test]
    public async Task UpgradeInstallAsync_BuildsExpectedArgs()
    {
        await _runner.UpgradeInstallAsync("acme-app", "acme/voest-app", "1.2.3", "octo",
            valuesFiles: new[] { "/tmp/values-a.yaml", "/tmp/values-b.yaml" },
            setValues: new Dictionary<string, string> { ["image.tag"] = "dev" },
            description: null,
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "upgrade", "--install", "acme-app", "acme/voest-app",
                    "--version", "1.2.3",
                    "--namespace", "octo",
                    "--rollback-on-failure",
                    "-f", "/tmp/values-a.yaml",
                    "-f", "/tmp/values-b.yaml",
                    "--set", "image.tag=dev",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_EmptySetValue_IsPassedAsAnEmptyAssignment()
    {
        // AB#11745: `--set image.privateRegistry=` makes helm render the key as "", over the chart's own default.
        await _runner.UpgradeInstallAsync("rel", "acme/app", "1.2.3", "octo",
            valuesFiles: Array.Empty<string>(),
            setValues: new Dictionary<string, string> { ["image.privateRegistry"] = string.Empty },
            description: null,
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "upgrade", "--install", "rel", "acme/app",
                    "--version", "1.2.3",
                    "--namespace", "octo",
                    "--rollback-on-failure",
                    "--set", "image.privateRegistry=",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_EmptyVersion_OmitsVersionFlag()
    {
        // System.Communication.MainLatest seeds an empty ChartVersion on dev/test
        // tenants so the first Deploy resolves to the newest chart in the configured
        // repo. helm rejects --version with an empty value, so the flag is dropped
        // entirely; helm's default behaviour then picks the highest semver tag.
        await _runner.UpgradeInstallAsync("rel", "acme/app", string.Empty, "octo",
            valuesFiles: Array.Empty<string>(),
            setValues: new Dictionary<string, string>(),
            description: null,
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "upgrade", "--install", "rel", "acme/app",
                    "--namespace", "octo",
                    "--rollback-on-failure",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_WhitespaceVersion_OmitsVersionFlag()
    {
        // Defensive: a CK attribute carrying "  " (e.g. a yaml >- block that collapsed
        // to whitespace) should be treated the same as empty rather than passed to helm
        // verbatim, which would fail with "invalid version constraint".
        await _runner.UpgradeInstallAsync("rel", "acme/app", "   ", "octo",
            valuesFiles: Array.Empty<string>(),
            setValues: new Dictionary<string, string>(),
            description: null,
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => !a.Contains("--version")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_EscapesCommasAndEquals()
    {
        // helm uses comma and = as --set separators; characters in the value
        // need backslash escaping so the entire payload reaches the chart.
        await _runner.UpgradeInstallAsync("rel", "acme/app", "1.0.0", "octo",
            valuesFiles: Array.Empty<string>(),
            setValues: new Dictionary<string, string>
            {
                ["env.RAW"] = "a=b,c",
                ["env.BACKSLASH"] = "back\\slash",
            },
            description: null,
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.Contains("env.RAW=a\\=b\\,c") && a.Contains("env.BACKSLASH=back\\\\slash")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallAsync_NonZeroExit_ThrowsHelmException()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(2, "", "Error: chart not found"));

        var ex = await Assert.That(async () => await _runner.UpgradeInstallAsync("r", "c", "1", "n",
                Array.Empty<string>(), new Dictionary<string, string>(), null, CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(ex!.ExitCode).IsEqualTo(2);
        await Assert.That(ex!.StdErr).Contains("chart not found");
    }

    [Test]
    public async Task UpgradeInstallDryRunAsync_AddsDryRunServerAndOmitsRollbackOnFailure()
    {
        await _runner.UpgradeInstallDryRunAsync("acme-app", "acme/voest-app", "1.2.3", "octo",
            valuesFiles: new[] { "/tmp/values-a.yaml" },
            setValues: new Dictionary<string, string>(),
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "upgrade", "--install", "acme-app", "acme/voest-app",
                    "--version", "1.2.3",
                    "--namespace", "octo",
                    "--dry-run=server",
                    "-o", "json",
                    "-f", "/tmp/values-a.yaml",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UpgradeInstallDryRunAsync_NonZeroExit_ThrowsHelmExceptionTaggedAsDryRun()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, "", "Error: admission webhook denied"));

        var ex = await Assert.That(async () => await _runner.UpgradeInstallDryRunAsync("r", "c", "1", "n",
                Array.Empty<string>(), new Dictionary<string, string>(), CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(ex!.Operation).Contains("--dry-run=server");
        await Assert.That(ex!.StdErr).Contains("admission webhook denied");
    }

    /// <summary>AB#10274: the dry run's JSON carries what the allow-list checks - chart version, manifest, hooks.</summary>
    [Test]
    public async Task UpgradeInstallDryRunAsync_ReturnsTheRenderedRelease()
    {
        const string json = """
            {"name":"rel","chart":{"metadata":{"name":"app","version":"2.4.0"}},
             "manifest":"---\napiVersion: v1\nkind: Service\n",
             "hooks":[{"name":"h","kind":"Job","path":"app/templates/hook.yaml","manifest":"kind: Job\n","events":["pre-install","post-upgrade"]},
                      {"name":"t","kind":"Pod","path":"app/templates/tests/t.yaml","manifest":"kind: Pod\n","events":["test"]}]}
            """;
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, json, string.Empty));

        var rendered = await _runner.UpgradeInstallDryRunAsync("rel", "repo/app", "", "octo", [],
            new Dictionary<string, string>(), CancellationToken.None);

        await Assert.That(rendered.ChartVersion).IsEqualTo("2.4.0");
        await Assert.That(rendered.Manifest).Contains("kind: Service");
        await Assert.That(rendered.Hooks.Count).IsEqualTo(2);
        await Assert.That(rendered.Hooks[0].Path).IsEqualTo("app/templates/hook.yaml");
        await Assert.That(rendered.Hooks[0].IsTestOnly).IsFalse();
        await Assert.That(rendered.Hooks[1].IsTestOnly).IsTrue();
    }

    /// <summary>AB#10274: output that is no release fails the deploy instead of passing an empty manifest.</summary>
    [Test]
    [Arguments("")]
    [Arguments("Release \"rel\" has been upgraded. Happy Helming!")]
    [Arguments("[]")]
    [Arguments("{\"info\":{}}")]
    [Arguments("{\"name\":\"rel\",\"manifest\":5}")]
    [Arguments("{\"name\":\"rel\",\"hooks\":{}}")]
    [Arguments("{\"manifest\":\"\",\"hooks\":[\"not an object\"]}")]
    public async Task UpgradeInstallDryRunAsync_OutputThatIsNoRelease_Throws(string stdout)
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, stdout, string.Empty));

        var ex = await Assert.That(async () => await _runner.UpgradeInstallDryRunAsync("r", "c", "1", "n",
                Array.Empty<string>(), new Dictionary<string, string>(), CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(ex!.StdErr).Contains("no readable release");
    }

    /// <summary>
    /// AB#10274 (Kassandra round 1): helm leaves out an empty manifest and an empty hooks list, so a chart that renders
    /// nothing is an empty release, not a failure - also in Audit. The crds/ files of the chart are read from chart.files.
    /// </summary>
    [Test]
    public async Task UpgradeInstallDryRunAsync_ReleaseWithoutManifestOrHooks_IsEmpty_AndCrdFilesAreRead()
    {
        const string json = """
            {"name":"rel","chart":{"metadata":{"version":"1.0.0"},
             "files":[{"name":"crds/thing.yaml","data":"eA=="},{"name":"README.md","data":"eA=="},{"name":5}]}}
            """;
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, json, string.Empty));

        var rendered = await _runner.UpgradeInstallDryRunAsync("rel", "repo/app", "", "octo", [],
            new Dictionary<string, string>(), CancellationToken.None);

        await Assert.That(rendered.Manifest).IsEmpty();
        await Assert.That(rendered.Hooks).IsEmpty();
        await Assert.That(rendered.CrdFileNames).IsEquivalentTo(["crds/thing.yaml"]);
    }

    [Test]
    [Arguments("1.2.3", true)]
    [Arguments("", false)]
    public async Task PullAsync_ReturnsTheDownloadedArchive(string version, bool passesVersion)
    {
        var destinationDirectory = Directory.CreateTempSubdirectory("pull-test-").FullName;
        try
        {
            IReadOnlyList<string>? pullArguments = null;
            _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>()).Returns(call =>
            {
                pullArguments = call.ArgAt<IReadOnlyList<string>>(0);
                File.WriteAllText(Path.Combine(pullArguments[^1], "chart-1.2.3.tgz"), string.Empty);
                return new HelmProcessResult(0, string.Empty, string.Empty);
            });

            var firstArchive = await _runner.PullAsync("repo/chart", version, destinationDirectory, CancellationToken.None);
            var secondArchive = await _runner.PullAsync("repo/chart", version, destinationDirectory, CancellationToken.None);

            await Assert.That(pullArguments!.Take(2)).IsEquivalentTo(["pull", "repo/chart"]);
            await Assert.That(pullArguments!.Contains("--version")).IsEqualTo(passesVersion);
            await Assert.That(File.Exists(firstArchive)).IsTrue();
            await Assert.That(Path.GetFileName(firstArchive)).IsEqualTo("chart-1.2.3.tgz");
            await Assert.That(secondArchive).IsNotEqualTo(firstArchive);
        }
        finally
        {
            Directory.Delete(destinationDirectory, recursive: true);
        }
    }

    [Test]
    public async Task PullAsync_WithoutAnArchive_Fails()
    {
        var destinationDirectory = Directory.CreateTempSubdirectory("pull-test-").FullName;
        try
        {
            await Assert.That(async () =>
                    await _runner.PullAsync("repo/chart", "1.0.0", destinationDirectory, CancellationToken.None))
                .Throws<HelmException>();
        }
        finally
        {
            Directory.Delete(destinationDirectory, recursive: true);
        }
    }

    [Test]
    public async Task ShowCrdsAsync_ReturnsWhatHelmPrints()
    {
        _invoker.InvokeAsync(Arg.Is<IReadOnlyList<string>>(arguments =>
                arguments.SequenceEqual(new[] { "show", "crds", "/charts/chart.tgz" })), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, "---\nkind: X\n", string.Empty));

        await Assert.That(await _runner.ShowCrdsAsync("/charts/chart.tgz", CancellationToken.None))
            .IsEqualTo("---\nkind: X\n");
    }

    [Test]
    public async Task ShowCrdsAsync_Failure_NeverCarriesTheOutput()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, "never-shown-value", "broken chart"));

        var failure = await Assert.That(async () =>
                await _runner.ShowCrdsAsync("/charts/chart.tgz", CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(failure!.StdOut).IsEmpty();
        await Assert.That(failure.StdErr).Contains("broken chart");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UpgradeInstallAsync_SkipCrds_AddsTheFlagOnlyWhenAsked(bool skip)
    {
        await _runner.UpgradeInstallAsync("rel", "repo/chart", "1.0.0", "octo", [],
            new Dictionary<string, string>(), null, CancellationToken.None, skip);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a => a.Contains("--skip-crds") == skip), Arg.Any<CancellationToken>());
    }

    /// <summary>AB#10274: a failed dry run never carries its stdout (the rendered release, Secrets included).</summary>
    [Test]
    public async Task UpgradeInstallDryRunAsync_Failure_DropsStdOut()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, "{\"manifest\":\"kind: Secret\\ndata: {password: c2VjcmV0}\"}", "Error: boom"));

        var ex = await Assert.That(async () => await _runner.UpgradeInstallDryRunAsync("r", "c", "1", "n",
                Array.Empty<string>(), new Dictionary<string, string>(), CancellationToken.None))
            .Throws<HelmException>();

        await Assert.That(ex!.StdOut).IsEmpty();
        await Assert.That(ex.Message).DoesNotContain("c2VjcmV0");
    }

    [Test]
    public async Task UninstallAsync_BuildsExpectedArgsAndPassesIgnoreNotFound()
    {
        await _runner.UninstallAsync("acme-app", "octo", CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "uninstall", "acme-app",
                    "--namespace", "octo",
                    "--ignore-not-found",
                })),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task UninstallAsync_NonZeroExit_ThrowsHelmException()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, "", "Error: release pinned"));

        await Assert.That(async () => await _runner.UninstallAsync("r", "n", CancellationToken.None))
            .Throws<HelmException>();
    }

    [Test]
    public async Task GetLatestReleaseRevisionAsync_BuildsHistoryArgs_AndParsesNewestEntry()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0,
                """[{"revision":10,"status":"superseded"},{"revision":11,"status":"pending-upgrade"}]""",
                string.Empty));

        var latest = await _runner.GetLatestReleaseRevisionAsync("acme-app", "octo", CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "history", "acme-app", "--namespace", "octo", "-o", "json", "--max", "1",
                })),
            Arg.Any<CancellationToken>());
        await Assert.That(latest).IsNotNull();
        await Assert.That(latest!.Revision).IsEqualTo(11);
        await Assert.That(latest.IsPending).IsTrue();
    }

    [Test]
    public async Task GetLatestReleaseRevisionAsync_ReleaseNotFound_ReturnsNull()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, string.Empty, "Error: release: not found"));

        var latest = await _runner.GetLatestReleaseRevisionAsync("nope", "octo", CancellationToken.None);

        await Assert.That(latest).IsNull();
    }

    [Test]
    public async Task GetLatestReleaseRevisionAsync_UnparsableOutput_ReturnsNull()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, "WARNING: not json", string.Empty));

        var latest = await _runner.GetLatestReleaseRevisionAsync("acme-app", "octo", CancellationToken.None);

        await Assert.That(latest).IsNull();
    }

    [Test]
    public async Task GetInstalledChartVersionAsync_BuildsListArgs_AndSplitsTheVersionOffTheChart()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0,
                """[{"name":"acme-app","status":"deployed","chart":"octo-mesh-app-1.0.71"}]""",
                string.Empty));

        var version = await _runner.GetInstalledChartVersionAsync("acme-app", "octo-mesh-app", "octo",
            CancellationToken.None);

        await _invoker.Received(1).InvokeAsync(
            Arg.Is<IReadOnlyList<string>>(a =>
                a.SequenceEqual(new[]
                {
                    "list", "--namespace", "octo", "--filter", "^acme-app$", "-o", "json",
                })),
            Arg.Any<CancellationToken>());
        // The chart name itself contains dashes, so the split only works against the known name.
        await Assert.That(version).IsEqualTo("1.0.71");
    }

    [Test]
    public async Task GetInstalledChartVersionAsync_NothingInstalled_ReturnsNull()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, "[]", string.Empty));

        var version = await _runner.GetInstalledChartVersionAsync("nope", "octo-mesh-app", "octo",
            CancellationToken.None);

        await Assert.That(version).IsNull();
    }

    [Test]
    public async Task GetInstalledChartVersionAsync_ForeignChart_ReturnsNullRatherThanGuessing()
    {
        // A release whose chart was swapped underneath us: deriving a version from an unrelated
        // chart name would pin the deploy to something that does not exist in this repository.
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0,
                """[{"name":"acme-app","status":"deployed","chart":"other-chart-9.9.9"}]""",
                string.Empty));

        var version = await _runner.GetInstalledChartVersionAsync("acme-app", "octo-mesh-app", "octo",
            CancellationToken.None);

        await Assert.That(version).IsNull();
    }

    [Test]
    public async Task GetInstalledChartVersionAsync_HelmFails_ReturnsNull()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(1, string.Empty, "Error: Kubernetes cluster unreachable"));

        var version = await _runner.GetInstalledChartVersionAsync("acme-app", "octo-mesh-app", "octo",
            CancellationToken.None);

        await Assert.That(version).IsNull();
    }

    [Test]
    public async Task GetInstalledChartVersionAsync_UnparsableOutput_ReturnsNull()
    {
        _invoker.InvokeAsync(Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(new HelmProcessResult(0, "WARNING: not json", string.Empty));

        var version = await _runner.GetInstalledChartVersionAsync("acme-app", "octo-mesh-app", "octo",
            CancellationToken.None);

        await Assert.That(version).IsNull();
    }

    [Test]
    public async Task HelmReleaseRevision_IsPending_MatchesOnlyPendingStates()
    {
        await Assert.That(new HelmReleaseRevision(1, "pending-install").IsPending).IsTrue();
        await Assert.That(new HelmReleaseRevision(2, "pending-upgrade").IsPending).IsTrue();
        await Assert.That(new HelmReleaseRevision(3, "pending-rollback").IsPending).IsTrue();
        await Assert.That(new HelmReleaseRevision(4, "deployed").IsPending).IsFalse();
        await Assert.That(new HelmReleaseRevision(5, "failed").IsPending).IsFalse();
    }
}
