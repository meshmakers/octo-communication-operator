using System.Text.RegularExpressions;
using Meshmakers.Octo.Communication.Operator.Reconcilers;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Options;

/// <summary>Registers <see cref="WorkloadAllowListOptions"/> with its start-up validation.</summary>
/// <remarks>
/// Only a missing <c>Mode</c> means Audit. Any other value than <c>Audit</c> or <c>Enforce</c> (a typo, an empty
/// text, <c>0</c>, <c>false</c>) stops the operator at start with a configuration error naming the key, so a
/// mistyped switch shows at deploy time instead of quietly auditing. Same rule as the controller.
/// </remarks>
public static class WorkloadAllowListRegistration
{
    /// <summary>The start-up error for an invalid mode.</summary>
    public const string InvalidModeMessage =
        "WorkloadAllowList:Mode (OCTO_WORKLOADALLOWLIST__MODE) must be Audit or Enforce; leave it unset for Audit";

    /// <summary>The start-up error for an invalid tenant image entry.</summary>
    public const string InvalidTenantImageMessage =
        "WorkloadAllowList:ClusterSecretTenantImages (OCTO_WORKLOADALLOWLIST__CLUSTERSECRETTENANTIMAGES__<i>__TENANTID / " +
        "__REPOSITORY): every entry needs a tenant id and a repository without tag or digest, e.g. " +
        "meshmakers/fda-seen-adapter; a repository with a registry host (e.g. registry.example.com/meshmakers/adapter) " +
        "only when that host is an ImageRegistries entry without a path and Operator:ImageRegistry is empty";

    private static readonly Regex TenantIdForm = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant);

    /// <summary>
    ///     A repository path below the cluster's registry: lower-case path components, at least two, and a first one
    ///     without a dot or a port, so it can never name a registry host.
    /// </summary>
    private static readonly Regex RepositoryForm = new(
        @"^[a-z0-9]+(?:[_-][a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|-+)[a-z0-9]+)*)+\z", RegexOptions.CultureInvariant);

    /// <summary>Binds the section and validates the mode text and the tenant image entries at start.</summary>
    public static IServiceCollection AddWorkloadAllowList(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(WorkloadAllowListOptions.SectionName);
        services.AddOptions<WorkloadAllowListOptions>()
            .Bind(section)
            .Validate(_ => IsValidModeText(section[nameof(WorkloadAllowListOptions.Mode)]), InvalidModeMessage)
            .Validate<IOptions<OperatorOptions>>(
                (options, operatorOptions) => options.ClusterSecretTenantImages.All(entry =>
                    IsValidTenantImage(entry, options.ImageRegistries, operatorOptions.Value.ImageRegistry)),
                InvalidTenantImageMessage)
            .ValidateOnStart();
        return services;
    }

    /// <summary>True for an entry with a plain tenant id and a repository path without registry host or tag.</summary>
    public static bool IsValidTenantImage(WorkloadAllowListTenantImageOptions entry) =>
        TenantIdForm.IsMatch(entry.TenantId ?? string.Empty) && (entry.Repository ?? string.Empty).Length <= 255 &&
        RepositoryForm.IsMatch(entry.Repository ?? string.Empty);

    /// <summary>
    ///     A lower-case registry host: DNS labels with an optional port. It names a registry only with a dot, a port or
    ///     as <c>localhost</c> (<see cref="IsRegistryHost" />).
    /// </summary>
    private static readonly Regex RegistryHostForm = new(
        @"^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*(?::[0-9]{1,5})?\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    ///     True for a valid entry under the cluster's configuration (AB#11745). A repository without registry host is
    ///     judged as by <see cref="IsValidTenantImage(WorkloadAllowListTenantImageOptions)" />. A repository with one,
    ///     <c>&lt;host&gt;[:port]/&lt;path&gt;</c>, is valid only when the host is written in lower case, the path is a
    ///     repository path of that form, <paramref name="operatorImageRegistry" /> is empty (the chart would put a
    ///     second registry in front) and the host, normalized like <see cref="WorkloadAllowList.NormalizeRegistryEntry" />,
    ///     equals an entry of <paramref name="imageRegistries" /> that has no path: an entry with a namespace path, a
    ///     prefix of the host or a longer host never qualifies it.
    /// </summary>
    public static bool IsValidTenantImage(WorkloadAllowListTenantImageOptions entry,
        IReadOnlyCollection<string> imageRegistries, string? operatorImageRegistry)
    {
        if (IsValidTenantImage(entry))
        {
            return true;
        }

        var repository = entry.Repository ?? string.Empty;
        var slash = repository.IndexOf('/');
        if (!TenantIdForm.IsMatch(entry.TenantId ?? string.Empty) || repository.Length > 255 || slash <= 0 ||
            !string.IsNullOrWhiteSpace(operatorImageRegistry))
        {
            return false;
        }

        var host = repository[..slash];
        if (!IsRegistryHost(host) || !RepositoryForm.IsMatch(repository[(slash + 1)..]))
        {
            return false;
        }

        var canonicalHost = WorkloadAllowList.NormalizeRegistryEntry(host);
        return canonicalHost != null && imageRegistries
            .Select(WorkloadAllowList.NormalizeRegistryEntry)
            .Any(registry => registry != null && !registry.Contains('/') &&
                             string.Equals(registry, canonicalHost, StringComparison.Ordinal));
    }

    private static bool IsRegistryHost(string host) =>
        RegistryHostForm.IsMatch(host) && (host.Contains('.') || host.Contains(':') || host == "localhost");

    /// <summary>True for a missing value and for the names Audit and Enforce (any case, surrounding blanks).</summary>
    public static bool IsValidModeText(string? raw)
    {
        if (raw == null)
        {
            return true;
        }

        var text = raw.Trim();
        return text.Equals(nameof(WorkloadAllowListMode.Audit), StringComparison.OrdinalIgnoreCase) ||
               text.Equals(nameof(WorkloadAllowListMode.Enforce), StringComparison.OrdinalIgnoreCase);
    }
}
