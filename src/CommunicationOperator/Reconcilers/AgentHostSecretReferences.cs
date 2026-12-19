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
///         <item><c>valueFrom.secretKeyRef</c> (env of any container);</item>
///         <item><c>envFrom[].secretRef</c> (and any other <c>secretRef</c>);</item>
///         <item><c>volumes[].secret</c>;</item>
///         <item><c>volumes[].projected.sources[].secret</c>.</item>
///     </list>
///     In each of them every <c>name</c> and <c>secretName</c> present must be allowed, whichever key the kubelet reads.
///     Allowed are the operator-owned <c>{release}-octo-secrets</c> and the Secrets the chart renders itself in this
///     release whose name is the release name or starts with <c>{release}-</c>; a Secret only a hook renders passes here
///     but not in the check of every workload that follows (<see cref="WorkloadSecretReferences" />). A reference without a name, a release
///     that cannot be read as YAML and a missing rendered release are refused too, and so is a rendered document the
///     Kubernetes decoder reads differently than YAMLDotNet (a merge key <c>&lt;&lt;</c> or <c>!!merge</c> tag, another
///     explicit tag, a tagged key, a key text twice in one mapping), which could hide a name. Messages carry object kinds, object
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
                            foreach (var reference in Names(keyRef, "valueFrom.secretKeyRef"))
                            {
                                yield return reference;
                            }

                            break;
                        case "secretRef" when value is YamlMappingNode secretRef:
                            foreach (var reference in Names(secretRef, "secretRef"))
                            {
                                yield return reference;
                            }

                            break;
                        case "secret" when value is YamlMappingNode secret:
                            // A volume names it secretName, a projected volume source name; both are checked.
                            foreach (var reference in Names(secret, "secret"))
                            {
                                yield return reference;
                            }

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

    /// <summary>
    ///     Every <c>name</c> and <c>secretName</c> of one Secret reference, each checked on its own: the kubelet reads the
    ///     key its form defines, and a second key beside it must not slip another release's Secret past the check (a
    ///     projected source with an allowed <c>secretName</c> and a foreign <c>name</c>). A key that holds no plain scalar
    ///     counts as a reference without a name; neither key at all is one reference without a name.
    /// </summary>
    private static IEnumerable<(string Form, string? Secret)> Names(YamlMappingNode reference, string form)
    {
        var found = false;
        foreach (var key in NameKeys)
        {
            if (Child(reference, key) != null)
            {
                found = true;
                yield return ($"{form}.{key}", Scalar(reference, key));
            }
        }

        if (!found)
        {
            yield return ($"{form}.name", null);
        }
    }

    private static readonly string[] NameKeys = ["name", "secretName"];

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
            // Fail closed on anything the Kubernetes decoder (sigs.k8s.io/yaml) reads differently than YAMLDotNet: a
            // merge key (`<<`, also via an alias) or a `!!merge` tag, which it applies and YAMLDotNet does not
            // ({secretName: <own>, <<: {name: <foreign>}} would mount the foreign name), any other explicit tag, a
            // tagged key, and a key text twice in one mapping (there the last one wins).
            if (!WorkloadAllowList.IsPlainTree(document.RootNode))
            {
                violations.Add(
                    $"the rendered {source} uses a YAML merge key, an explicit tag, a non-text or repeated key, or is too large or deep to check");
                continue;
            }

            if (document.RootNode is YamlMappingNode root)
            {
                objects.Add((source, root));
            }
        }
    }

    // By key text, not by YamlScalarNode equality (which includes the tag: a quoted "name" would be missed);
    // IsPlainTree has refused tagged and repeated keys before any lookup.
    private static YamlNode? Child(YamlMappingNode mapping, string key) =>
        mapping.Children.FirstOrDefault(c =>
            c.Key is YamlScalarNode k && string.Equals(k.Value, key, StringComparison.Ordinal)).Value;

    private static string? Scalar(YamlMappingNode mapping, string key) =>
        Child(mapping, key) is YamlScalarNode scalar ? scalar.Value : null;
}

/// <summary>An agent host release references a Secret that is not its own (AB#11118).</summary>
public sealed class AgentHostSecretReferenceException(string message) : Exception(message);
