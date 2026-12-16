using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     AB#11118: an agent host runs AI agent sessions - code the platform does not control - in the deployment site's
///     namespace, next to the other releases and their <c>{release}-octo-secrets</c>. Its <c>ValuesYaml</c> or a value
///     override could make the chart reference one of those Secrets. So, after the dry run and before any Secret is
///     written or helm installs anything, every Secret reference in the rendered release (manifest and hooks, every
///     object, at any depth) must name one of the release's own Secrets:
///     <list type="bullet">
///         <item><c>valueFrom.secretKeyRef.name</c> (env of any container);</item>
///         <item><c>envFrom[].secretRef.name</c> (and any other <c>secretRef.name</c>);</item>
///         <item><c>volumes[].secret.secretName</c>;</item>
///         <item><c>volumes[].projected.sources[].secret.name</c>.</item>
///     </list>
///     Allowed are the operator-owned <c>{release}-octo-secrets</c> and the Secrets the chart renders itself in this
///     release whose name is the release name or starts with <c>{release}-</c>. A reference without a name, a release
///     that cannot be read as YAML and a missing rendered release are refused too. Messages carry object kinds, object
///     names and Secret names only - never a value.
/// </summary>
public static class AgentHostSecretReferences
{
    /// <summary>The violations of <paramref name="rendered"/>; empty when every Secret reference is the release's own.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string release, string operatorSecretName)
    {
        var violations = new List<string>();
        if (rendered == null)
        {
            violations.Add("helm returned no rendered release, so its Secret references cannot be checked");
            return violations;
        }

        var objects = new List<(string Source, YamlMappingNode Root)>();
        Read(rendered.Manifest, "manifest", objects, violations);
        foreach (var hook in rendered.Hooks)
        {
            Read(hook.Manifest, $"hook {hook.Path}", objects, violations);
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal) { operatorSecretName };
        foreach (var (_, root) in objects)
        {
            if (Scalar(root, "kind") == "Secret" && Child(root, "metadata") is YamlMappingNode meta &&
                Scalar(meta, "name") is { } name &&
                (name == release || name.StartsWith(release + "-", StringComparison.Ordinal)))
            {
                allowed.Add(name);
            }
        }

        foreach (var (source, root) in objects)
        {
            var kind = Scalar(root, "kind") ?? "?";
            var objectName = Child(root, "metadata") is YamlMappingNode meta ? Scalar(meta, "name") ?? "?" : "?";
            var where = $"{kind} '{objectName}' ({source})";
            foreach (var (form, secret) in References(root))
            {
                if (string.IsNullOrEmpty(secret))
                {
                    violations.Add($"{where}: {form} names no Secret");
                }
                else if (!allowed.Contains(secret))
                {
                    violations.Add($"{where}: {form} references Secret '{secret}', which is not this release's own");
                }
            }
        }

        return violations;
    }

    private static IEnumerable<(string Form, string? Secret)> References(YamlNode node)
    {
        switch (node)
        {
            case YamlMappingNode mapping:
                foreach (var (keyNode, value) in mapping.Children)
                {
                    var key = (keyNode as YamlScalarNode)?.Value;
                    switch (key)
                    {
                        case "secretKeyRef" when value is YamlMappingNode keyRef:
                            yield return ("valueFrom.secretKeyRef", Scalar(keyRef, "name"));
                            break;
                        case "secretRef" when value is YamlMappingNode secretRef:
                            yield return ("secretRef", Scalar(secretRef, "name"));
                            break;
                        case "secret" when value is YamlMappingNode secret:
                            // A volume names it secretName, a projected volume source name.
                            yield return Child(secret, "secretName") != null
                                ? ("volume secret.secretName", Scalar(secret, "secretName"))
                                : ("projected secret", Scalar(secret, "name"));
                            break;
                    }

                    foreach (var reference in References(value))
                    {
                        yield return reference;
                    }
                }

                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                {
                    foreach (var reference in References(child))
                    {
                        yield return reference;
                    }
                }

                break;
        }
    }

    private static void Read(string manifest, string source, List<(string, YamlMappingNode)> objects,
        List<string> violations)
    {
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return;
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(manifest));
        }
        catch (Exception)
        {
            violations.Add($"the rendered {source} cannot be read as YAML");
            return;
        }

        foreach (var document in stream.Documents)
        {
            if (document.RootNode is YamlMappingNode root)
            {
                objects.Add((source, root));
            }
        }
    }

    private static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}

/// <summary>An agent host release references a Secret that is not its own (AB#11118).</summary>
public sealed class AgentHostSecretReferenceException(string message) : Exception(message);
