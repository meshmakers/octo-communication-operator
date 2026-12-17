using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     AB#10093: proves on the rendered release that the lower bound of the default writer mode took effect. The operator
///     passes the bound with <c>--set</c>, but a chart version that does not read <c>dataPermissions.minimumWriteMode</c>
///     (any octo-mesh-adapter chart released before AB#10093, which a workload can pin) drops the key without an error.
///     So, after the dry run and before the install, every container of the release's workload objects must run the
///     engine with a mode at least as high as the bound:
///     <list type="bullet">
///         <item>bound <c>Off</c>: nothing to prove;</item>
///         <item>
///             bound <c>AuditOnly</c>: a container without the variable runs the engine default <c>AuditOnly</c> and
///             passes, unless it also reads <c>envFrom</c> (which could set it lower); an explicit <c>Off</c>, a
///             <c>valueFrom</c> or an unknown value is refused;
///         </item>
///         <item>bound <c>Enforce</c>: every container must carry the literal value <c>Enforce</c>.</item>
///     </list>
///     Containers of hooks are judged the same way, but prove nothing for a manifest without containers. Init containers
///     run no engine and are not judged. A refused release is never installed.
/// </summary>
public static class WorkloadWriteModeBound
{
    /// <summary>The variable the engine reads its mode from (octo-construction-kit-engine DataPermissions:DefaultWriters:Mode).</summary>
    public const string EnvironmentVariable = "OCTO_DATAPERMISSIONS__DEFAULTWRITERS__MODE";

    private static readonly HashSet<string> PodTemplateKinds = new(StringComparer.Ordinal)
    {
        "Deployment", "StatefulSet", "DaemonSet", "ReplicaSet", "Job"
    };

    /// <summary>Rank of a mode name (Off &lt; AuditOnly &lt; Enforce), -1 for anything else.</summary>
    public static int Rank(string? mode) => mode switch
    {
        "Off" => 0,
        "AuditOnly" => 1,
        "Enforce" => 2,
        _ => -1
    };

    /// <summary>The variable of the per-type writer sets' mode (AB#10577, DataPermissions:DefaultWriters:TypeRolesMode).</summary>
    public const string TypeRolesEnvironmentVariable = "OCTO_DATAPERMISSIONS__DEFAULTWRITERS__TYPEROLESMODE";

    /// <summary>
    ///     The reasons the rendered release does not run at least <paramref name="bound" /> of the default writer mode;
    ///     empty when it does.
    /// </summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string bound) =>
        Violations(rendered, bound, EnvironmentVariable, "dataPermissions.minimumWriteMode");

    /// <summary>
    ///     The reasons the rendered release does not run at least <paramref name="bound" /> in
    ///     <paramref name="environmentVariable" /> (AB#10577: the same proof for the mode of the per-type writer sets, whose
    ///     engine default is AuditOnly too); <paramref name="boundPath" /> names the Helm value of the bound in the reasons.
    /// </summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string bound,
        string environmentVariable, string boundPath) =>
        Violations(rendered, bound, environmentVariable, boundPath, Rank, "AuditOnly");

    /// <summary>The variable the node read guard reads its mode from (octo-construction-kit-engine RuntimeReadGuard:Mode).</summary>
    public const string ReadGuardEnvironmentVariable = "OCTO_RUNTIMEREADGUARD__MODE";

    /// <summary>
    ///     Rank of a node read guard mode as the engine reads it: <c>Off</c> &lt; <c>Warn</c> &lt;
    ///     <c>Enforce</c>, case ignored, surrounding blanks ignored; any other text runs as the engine default <c>Warn</c>
    ///     (RuntimeReadGuardOptions logs it and runs Warn), so it ranks as Warn.
    /// </summary>
    public static int ReadGuardRank(string? mode)
    {
        var text = mode?.Trim();
        if (string.Equals(text, "Off", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return string.Equals(text, "Enforce", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
    }

    /// <summary>
    ///     The reasons the rendered release does not run at least <paramref name="bound" /> of the node read
    ///     guard mode (<see cref="ReadGuardEnvironmentVariable" />, engine default Warn); empty when it does. A bound
    ///     <c>Warn</c> refuses an explicit <c>Off</c> (and a <c>valueFrom</c>/<c>envFrom</c> it cannot read), a bound
    ///     <c>Enforce</c> also a container without the variable.
    /// </summary>
    public static IReadOnlyList<string> ReadGuardViolations(HelmRenderedRelease? rendered, string bound) =>
        Violations(rendered, bound, ReadGuardEnvironmentVariable, "runtimeReadGuard.minimumMode", ReadGuardRank, "Warn");

    private static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string bound,
        string environmentVariable, string boundPath, Func<string?, int> rank, string engineDefault)
    {
        var boundRank = rank(bound);
        if (boundRank <= 0)
        {
            return [];
        }

        var violations = new List<string>();
        if (rendered == null)
        {
            // Without a manifest only the engine default can be assumed - enough for a bound below Enforce.
            if (boundRank >= 2)
            {
                violations.Add("helm returned no rendered release, so the lower bound Enforce cannot be proven");
            }

            return violations;
        }

        var manifestContainerCount = 0;
        foreach (var (kind, name, podSpec, isHook) in PodSpecs(rendered, violations))
        {
            if (Child(podSpec, "containers") is not YamlSequenceNode list)
            {
                continue;
            }

            foreach (var container in list.Children.OfType<YamlMappingNode>())
            {
                manifestContainerCount += isHook ? 0 : 1;
                var containerName = Scalar(container, "name") ?? "?";
                var where = $"{kind} '{name}', container '{containerName}'";
                var verdict = Judge(container, boundRank, environmentVariable, rank, engineDefault);
                if (verdict != null)
                {
                    violations.Add($"{where} {verdict}; the cluster's lower bound is {bound} (a chart version without " +
                                   $"{boundPath}, or a mode the workload set lower)");
                }
            }
        }

        if (manifestContainerCount == 0 && boundRank >= 2)
        {
            violations.Add($"the release renders no container that carries {environmentVariable}, so the lower bound " +
                           $"{bound} cannot be proven");
        }

        return violations;
    }

    private static string? Judge(YamlMappingNode container, int boundRank, string environmentVariable,
        Func<string?, int> rank, string engineDefault)
    {
        YamlMappingNode? entry = null;
        if (Child(container, "env") is YamlSequenceNode env)
        {
            entry = env.Children.OfType<YamlMappingNode>()
                .LastOrDefault(e => Scalar(e, "name") == environmentVariable);
        }

        if (entry == null)
        {
            if (boundRank >= 2)
            {
                return $"has no {environmentVariable} and runs the engine default {engineDefault}";
            }

            return Child(container, "envFrom") != null
                ? $"has no {environmentVariable} but reads envFrom, which could set it lower"
                : null;
        }

        if (Child(entry, "valueFrom") != null)
        {
            return $"takes {environmentVariable} from valueFrom, which the operator cannot read";
        }

        var value = Scalar(entry, "value");
        return rank(value) >= boundRank ? null : $"runs {environmentVariable}='{value}'";
    }

    internal static IEnumerable<(string Kind, string Name, YamlMappingNode PodSpec, bool IsHook)> PodSpecs(
        HelmRenderedRelease rendered, List<string> violations)
    {
        foreach (var (kind, name, podSpec) in PodSpecs(rendered.Manifest, "manifest", violations))
        {
            yield return (kind, name, podSpec, false);
        }

        foreach (var hook in rendered.DeployedHooks)
        {
            foreach (var (kind, name, podSpec) in PodSpecs(hook.Manifest, $"hook {hook.Path}", violations))
            {
                yield return (kind, name, podSpec, true);
            }
        }
    }

    private static IEnumerable<(string Kind, string Name, YamlMappingNode PodSpec)> PodSpecs(string manifest,
        string label, List<string> violations)
    {
        var documents = RenderedManifestDocuments.Read(manifest);
        if (documents.Problem is not null)
        {
            violations.Add($"the rendered {label} {documents.Problem}");
        }

        if (!documents.Roots.All(WorkloadAllowList.IsPlainTree))
        {
            violations.Add($"the rendered {label} holds a document that is no plain tree (merge key, tag, repeated key or too large)");
        }

        foreach (var root in documents.Roots.Where(WorkloadAllowList.IsPlainTree)
                     .SelectMany(RenderedManifestDocuments.CreatedObjects))
        {
            var kind = Scalar(root, "kind") ?? string.Empty;
            var name = Child(root, "metadata") is YamlMappingNode meta ? Scalar(meta, "name") ?? "?" : "?";
            YamlMappingNode? podSpec = kind switch
            {
                "Pod" => Child(root, "spec") as YamlMappingNode,
                "CronJob" => Path(root, "spec", "jobTemplate", "spec", "template", "spec"),
                _ when PodTemplateKinds.Contains(kind) => Path(root, "spec", "template", "spec"),
                _ => null
            };
            if (podSpec != null)
            {
                yield return (kind, name, podSpec);
            }
        }
    }

    private static YamlMappingNode? Path(YamlMappingNode node, params string[] keys)
    {
        YamlMappingNode? current = node;
        foreach (var key in keys)
        {
            current = current == null ? null : Child(current, key) as YamlMappingNode;
        }

        return current;
    }

    internal static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    internal static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}

/// <summary>The rendered release does not run the cluster's lower bound of the default writer mode (AB#10093).</summary>
public sealed class WorkloadWriteModeBoundException(string message) : Exception(message);
