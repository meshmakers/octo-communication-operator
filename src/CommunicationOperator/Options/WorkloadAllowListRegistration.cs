using System.Text.RegularExpressions;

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
        "__REPOSITORY): every entry needs a tenant id and a repository without registry host or tag, " +
        "e.g. meshmakers/fda-seen-adapter";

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
            .Validate(options => options.ClusterSecretTenantImages.All(IsValidTenantImage), InvalidTenantImageMessage)
            .ValidateOnStart();
        return services;
    }

    /// <summary>True for an entry with a plain tenant id and a repository path without registry host or tag.</summary>
    public static bool IsValidTenantImage(WorkloadAllowListTenantImageOptions entry) =>
        TenantIdForm.IsMatch(entry.TenantId ?? string.Empty) && (entry.Repository ?? string.Empty).Length <= 255 &&
        RepositoryForm.IsMatch(entry.Repository ?? string.Empty);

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
