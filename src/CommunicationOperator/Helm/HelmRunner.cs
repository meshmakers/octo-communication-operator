using Meshmakers.Octo.Communication.Operator.Options;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Helm;

/// <summary>
/// Builds <c>helm</c> CLI argument lists and delegates execution to an
/// <see cref="IHelmProcessInvoker"/>. Translates non-zero exit codes into
/// <see cref="HelmException"/> (with one well-defined exception: a
/// <c>helm uninstall</c> against a non-existent release is success).
/// </summary>
public sealed class HelmRunner(IHelmProcessInvoker invoker, ILogger<HelmRunner> logger,
    IOptions<OperatorOptions> options) : IHelmRunner
{
    // AB#10423: deploys of different releases now run in parallel. `helm repo add` / `repo update`
    // rewrite the shared repositories file and index cache, so they run one at a time.
    private readonly SemaphoreSlim _repoGate = new(1, 1);

    public async Task EnsureRepoAsync(string alias, string url, string? username, string? password,
        CancellationToken cancellationToken)
    {
        await _repoGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureRepoCoreAsync(alias, url, username, password, cancellationToken);
        }
        finally
        {
            _repoGate.Release();
        }
    }

    private async Task EnsureRepoCoreAsync(string alias, string url, string? username, string? password,
        CancellationToken cancellationToken)
    {
        var addArgs = new List<string> { "repo", "add", alias, url, "--force-update" };
        if (!string.IsNullOrEmpty(username))
        {
            addArgs.Add("--username");
            addArgs.Add(username);
        }
        if (!string.IsNullOrEmpty(password))
        {
            addArgs.Add("--password");
            addArgs.Add(password);
        }

        var addResult = await invoker.InvokeAsync(addArgs, cancellationToken);
        if (addResult.ExitCode != 0)
        {
            throw new HelmException($"repo add {alias}", addResult.ExitCode, addResult.StdOut, addResult.StdErr);
        }

        var updateArgs = new List<string> { "repo", "update", alias };
        var updateResult = await invoker.InvokeAsync(updateArgs, cancellationToken);
        if (updateResult.ExitCode != 0)
        {
            throw new HelmException($"repo update {alias}", updateResult.ExitCode, updateResult.StdOut,
                updateResult.StdErr);
        }

        logger.LogInformation("Helm repo '{Alias}' registered ({Url})", alias, url);
    }

    public async Task<string> PullAsync(string chart, string version, string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var downloadDirectory = Path.Combine(destinationDirectory, $"chart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(downloadDirectory);

        var args = new List<string> { "pull", chart };
        if (!string.IsNullOrWhiteSpace(version))
        {
            args.Add("--version");
            args.Add(version);
        }

        args.Add("--destination");
        args.Add(downloadDirectory);

        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new HelmException($"pull {chart}", result.ExitCode, result.StdOut, result.StdErr);
        }

        var archives = Directory.GetFiles(downloadDirectory, "*.tgz");
        if (archives.Length != 1)
        {
            throw new HelmException($"pull {chart}", 0, string.Empty,
                $"helm left {archives.Length} chart archives (expected one)");
        }

        logger.LogInformation("Helm chart '{Chart}' downloaded as {Archive}", chart, Path.GetFileName(archives[0]));
        return archives[0];
    }

    public async Task<string> ShowCrdsAsync(string chartArchive, CancellationToken cancellationToken)
    {
        var result = await invoker.InvokeAsync(["show", "crds", chartArchive], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new HelmException($"show crds {Path.GetFileName(chartArchive)}", result.ExitCode, string.Empty,
                result.StdErr);
        }

        return result.StdOut;
    }

    public async Task<string> ShowValuesAsync(string chartArchive, CancellationToken cancellationToken)
    {
        var result = await invoker.InvokeAsync(["show", "values", chartArchive], cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new HelmException($"show values {Path.GetFileName(chartArchive)}", result.ExitCode, string.Empty,
                result.StdErr);
        }

        return result.StdOut;
    }

    public async Task UpgradeInstallAsync(string release, string chart, string version, string @namespace,
        IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues, string? description,
        CancellationToken cancellationToken, bool skipCrds = false)
    {
        var args = BuildUpgradeArgs(release, chart, version, @namespace, valuesFiles, setValues, dryRunServer: false,
            forceConflicts: options.Value.Helm.ForceConflicts, description);
        if (skipCrds)
        {
            // The files of crds/ directories (the chart's and its sub-charts') are installed outside the manifest the
            // checks judged; the operator never installs them for an unlisted chart.
            args.Add("--skip-crds");
        }

        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new HelmException($"upgrade --install {release}", result.ExitCode, result.StdOut, result.StdErr);
        }

        logger.LogInformation("Helm release '{Release}' (chart {Chart} {Version}) installed/upgraded in namespace '{Namespace}'",
            release, chart, version, @namespace);
    }

    public async Task<HelmRenderedRelease> UpgradeInstallDryRunAsync(string release, string chart, string version,
        string @namespace, IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues,
        CancellationToken cancellationToken)
    {
        // 🔴 AB#5325: the dry run deliberately does NOT force conflicts, even when the option is on.
        // Its job is to answer "would this apply", and a pre-flight that forces its way past an
        // ownership conflict would answer yes to a question nobody asked.
        var args = BuildUpgradeArgs(release, chart, version, @namespace, valuesFiles, setValues, dryRunServer: true,
            forceConflicts: false, description: null);

        var operation = $"upgrade --install --dry-run=server {release}";
        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            // AB#10274: stdout is the rendered release (rendered Secrets included) - never carried into an
            // exception, whose text reaches logs and the workload status.
            throw new HelmException(operation, result.ExitCode, string.Empty, result.StdErr);
        }

        var rendered = ParseRenderedRelease(result.StdOut)
                       ?? throw new HelmException(operation, 0, string.Empty,
                           "helm printed no readable release (expected the JSON of -o json)");

        logger.LogDebug("Helm release '{Release}' pre-flight (dry-run=server) succeeded", release);
        return rendered;
    }

    /// <summary>
    /// Reads the release JSON of <c>helm upgrade --dry-run=server -o json</c>: <c>chart.metadata.version</c>,
    /// <c>manifest</c>, <c>hooks[]</c> (<c>path</c>, <c>manifest</c>, <c>events</c>) and the <c>crds/</c> entries of
    /// <c>chart.files</c>. Helm leaves out an empty manifest and an empty hooks list, so a release object (one with a
    /// <c>name</c>, <c>manifest</c> or <c>hooks</c>) without them is an empty release. <c>null</c> when the text is
    /// not a JSON object, is no release, or has a manifest, hooks list or hook entry of the wrong type. Internal so
    /// the contract is testable without a helm binary.
    /// </summary>
    internal static HelmRenderedRelease? ParseRenderedRelease(string releaseJson)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(releaseJson);
            var root = doc.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return null;
            }

            var manifestPresent = root.TryGetProperty("manifest", out var manifestElement);
            var hooksPresent = root.TryGetProperty("hooks", out var hooksElement);
            var hasManifest = manifestPresent && manifestElement.ValueKind == System.Text.Json.JsonValueKind.String;
            var hasHooks = hooksPresent && hooksElement.ValueKind == System.Text.Json.JsonValueKind.Array;
            if ((manifestPresent && !hasManifest && manifestElement.ValueKind != System.Text.Json.JsonValueKind.Null) ||
                (hooksPresent && !hasHooks && hooksElement.ValueKind != System.Text.Json.JsonValueKind.Null) ||
                !(root.TryGetProperty("name", out _) || manifestPresent || hooksPresent))
            {
                return null;
            }

            string? chartVersion = null;
            if (root.TryGetProperty("chart", out var chartElement) &&
                chartElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                chartElement.TryGetProperty("metadata", out var metadata) &&
                metadata.ValueKind == System.Text.Json.JsonValueKind.Object &&
                metadata.TryGetProperty("version", out var versionElement) &&
                versionElement.ValueKind == System.Text.Json.JsonValueKind.String)
            {
                chartVersion = versionElement.GetString();
            }

            var crdFiles = new List<string>();
            if (root.TryGetProperty("chart", out var chartForFiles) &&
                chartForFiles.ValueKind == System.Text.Json.JsonValueKind.Object &&
                chartForFiles.TryGetProperty("files", out var files) &&
                files.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var file in files.EnumerateArray())
                {
                    if (file.ValueKind == System.Text.Json.JsonValueKind.Object &&
                        file.TryGetProperty("name", out var fileName) &&
                        fileName.ValueKind == System.Text.Json.JsonValueKind.String &&
                        (fileName.GetString() ?? string.Empty).StartsWith("crds/", StringComparison.Ordinal))
                    {
                        crdFiles.Add(fileName.GetString()!);
                    }
                }
            }

            var hooks = new List<HelmRenderedHook>();
            if (hasHooks)
            {
                foreach (var hook in hooksElement.EnumerateArray())
                {
                    if (hook.ValueKind != System.Text.Json.JsonValueKind.Object)
                    {
                        // A hook entry that is no object cannot be checked: the whole output counts as unreadable.
                        return null;
                    }

                    var path = hook.TryGetProperty("path", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String
                        ? p.GetString() ?? string.Empty
                        : string.Empty;
                    var manifest = hook.TryGetProperty("manifest", out var m) && m.ValueKind == System.Text.Json.JsonValueKind.String
                        ? m.GetString() ?? string.Empty
                        : string.Empty;
                    var events = new List<string>();
                    if (hook.TryGetProperty("events", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        events.AddRange(e.EnumerateArray()
                            .Where(x => x.ValueKind == System.Text.Json.JsonValueKind.String)
                            .Select(x => x.GetString() ?? string.Empty));
                    }

                    hooks.Add(new HelmRenderedHook(path, manifest, events));
                }
            }

            return new HelmRenderedRelease(chartVersion,
                hasManifest ? manifestElement.GetString() ?? string.Empty : string.Empty, hooks, crdFiles);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static List<string> BuildUpgradeArgs(string release, string chart, string version, string @namespace,
        IReadOnlyList<string> valuesFiles, IReadOnlyDictionary<string, string> setValues, bool dryRunServer,
        bool forceConflicts, string? description)
    {
        // Note: no `--create-namespace` — the deployment site namespace is owned by the
        // operator's namespace-scoped service account, which cannot create
        // cluster-scoped resources. The deployment site's namespace is guaranteed to
        // exist before any workload deploy: DeploymentSiteManager creates
        // it (or asserts it) when the DeploymentSite CR is created.
        var args = new List<string>
        {
            "upgrade", "--install", release, chart,
        };

        // Pass --version only when the workload entity carries a concrete chart version.
        // The System.Communication.MainLatest blueprint deliberately seeds an empty
        // ChartVersion on dev/test clusters so the first Deploy resolves to the newest
        // chart in the configured repo (the rolling dev channel); helm rejects an empty
        // value for --version, so we have to omit the flag entirely in that case. Once
        // the CD rollout pipeline writes a concrete version onto the workload, every
        // subsequent deploy goes back through the pinned-version path below.
        if (!string.IsNullOrWhiteSpace(version))
        {
            args.Add("--version");
            args.Add(version);
        }

        args.Add("--namespace");
        args.Add(@namespace);

        if (dryRunServer)
        {
            // --rollback-on-failure is meaningless for a dry-run (nothing to roll
            // back) and its implied --wait would make helm wait for resources
            // that will never exist.
            args.Add("--dry-run=server");
            // AB#10274: the release as JSON - manifest, hooks and chart version - for the allow-list check of
            // exactly what the real install applies.
            args.Add("-o");
            args.Add("json");
        }
        else
        {
            // Helm 4: --rollback-on-failure replaces the deprecated --atomic. It
            // implies --wait (watcher strategy) and rolls the release back when
            // the upgrade fails, so a failed deploy never leaves a half-applied
            // release behind.
            args.Add("--rollback-on-failure");

            // AB#5325: opt-in only. Helm 4 applies server-side, so a field another manager owns
            // (a hand-written kubectl set / patch) refuses the apply — and helm's rollback refuses
            // for the same reason, leaving the release 'failed'. This takes ownership instead.
            // Off by default on purpose: it silently overwrites whatever a human set, which is a
            // standing decision an operator makes once, not something a deploy path decides.
            if (forceConflicts)
            {
                args.Add("--force-conflicts");
            }

            // AB#6471: the desired-state stamp. Helm stores it with the revision, so it is exactly as
            // durable as the release itself and needs no operator-side state that a pod restart loses.
            if (!string.IsNullOrEmpty(description))
            {
                args.Add("--description");
                args.Add(description);
            }
        }

        foreach (var file in valuesFiles)
        {
            args.Add("-f");
            args.Add(file);
        }
        foreach (var (path, value) in setValues)
        {
            args.Add("--set");
            args.Add($"{path}={EscapeSetValue(value)}");
        }

        return args;
    }

    public async Task UninstallAsync(string release, string @namespace, CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "uninstall", release,
            "--namespace", @namespace,
            "--ignore-not-found",
        };

        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new HelmException($"uninstall {release}", result.ExitCode, result.StdOut, result.StdErr);
        }

        logger.LogInformation("Helm release '{Release}' uninstalled from namespace '{Namespace}'",
            release, @namespace);
    }

    public async Task<HelmReleaseRevision?> GetLatestReleaseRevisionAsync(string release, string @namespace,
        CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "history", release,
            "--namespace", @namespace,
            "-o", "json",
            "--max", "1",
        };

        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            // "release: not found" is the common case (fresh install) — not an error for callers.
            logger.LogDebug("helm history for release '{Release}' returned exit code {ExitCode}: {StdErr}",
                release, result.ExitCode, result.StdErr);
            return null;
        }

        return ParseLatestRevision(result.StdOut, release);
    }

    public async Task<string?> GetInstalledChartVersionAsync(string release, string chartName, string @namespace,
        CancellationToken cancellationToken)
    {
        // `helm list` reports the release as it currently stands (one row, newest revision),
        // which is exactly the question here — unlike `helm history`, whose newest entry may be
        // a failed or still-pending attempt rather than what is running.
        var args = new List<string>
        {
            "list",
            "--namespace", @namespace,
            "--filter", $"^{System.Text.RegularExpressions.Regex.Escape(release)}$",
            "-o", "json",
        };

        var result = await invoker.InvokeAsync(args, cancellationToken);
        if (result.ExitCode != 0)
        {
            logger.LogDebug("helm list for release '{Release}' returned exit code {ExitCode}: {StdErr}",
                release, result.ExitCode, result.StdErr);
            return null;
        }

        return ParseInstalledChartVersion(result.StdOut, release, chartName);
    }

    /// <summary>
    /// Parses the <c>helm list -o json</c> output (a JSON array of release entries) and returns the
    /// chart version of the first entry, provided its <c>chart</c> field belongs to
    /// <paramref name="chartName"/>. Internal so the parsing contract is unit-testable without a
    /// helm binary.
    /// </summary>
    internal string? ParseInstalledChartVersion(string listJson, string release, string chartName)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(listJson);
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                if (!entry.TryGetProperty("chart", out var chartProperty))
                {
                    continue;
                }

                var chart = chartProperty.GetString();
                if (string.IsNullOrEmpty(chart))
                {
                    continue;
                }

                // helm reports "{chartName}-{version}", and chart names routinely contain dashes
                // (octo-mesh-adapter), so the split is only unambiguous against the known name.
                var prefix = $"{chartName}-";
                if (!chart.StartsWith(prefix, StringComparison.Ordinal))
                {
                    logger.LogWarning(
                        "Release '{Release}' reports chart '{Chart}', which does not belong to expected chart '{ChartName}' — not deriving a version from it",
                        release, chart, chartName);
                    return null;
                }

                var version = chart[prefix.Length..];
                return string.IsNullOrWhiteSpace(version) ? null : version;
            }

            return null;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not parse helm list output for release '{Release}'", release);
            return null;
        }
    }

    /// <summary>
    /// Parses the <c>helm history -o json</c> output (a JSON array of revision entries) and
    /// returns the newest one. Internal so the parsing contract is unit-testable without a
    /// helm binary.
    /// </summary>
    internal HelmReleaseRevision? ParseLatestRevision(string historyJson, string release)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(historyJson);
            HelmReleaseRevision? latest = null;
            foreach (var entry in doc.RootElement.EnumerateArray())
            {
                var revision = entry.GetProperty("revision").GetInt32();
                var status = entry.GetProperty("status").GetString() ?? string.Empty;
                if (latest == null || revision > latest.Revision)
                {
                    var description = entry.TryGetProperty("description", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.String
                        ? d.GetString()
                        : null;
                    latest = new HelmReleaseRevision(revision, status, description);
                }
            }

            return latest;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Could not parse helm history output for release '{Release}'", release);
            return null;
        }
    }

    /// <summary>
    /// Escapes commas and equals signs in <c>--set</c> values. Helm uses these
    /// as separators, so any value containing them needs each character
    /// backslash-escaped. Backslash itself is doubled.
    /// </summary>
    private static string EscapeSetValue(string value) =>
        value.Replace("\\", "\\\\").Replace(",", "\\,").Replace("=", "\\=");
}
