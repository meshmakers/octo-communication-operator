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

    /// <summary>Binds the section and validates the mode text at start.</summary>
    public static IServiceCollection AddWorkloadAllowList(this IServiceCollection services,
        IConfiguration configuration)
    {
        var section = configuration.GetSection(WorkloadAllowListOptions.SectionName);
        services.AddOptions<WorkloadAllowListOptions>()
            .Bind(section)
            .Validate(_ => IsValidModeText(section[nameof(WorkloadAllowListOptions.Mode)]), InvalidModeMessage)
            .ValidateOnStart();
        return services;
    }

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
