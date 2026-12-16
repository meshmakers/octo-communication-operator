using Meshmakers.Octo.Communication.Operator.Helm;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Communication.Operator.Reconcilers;

/// <summary>
///     Every workload shares its namespace with the platform's Secrets (database, broker, identity signing key, the
///     operator's cluster secrets) and with the operator Secrets of the other releases, and their names are
///     predictable. A pod of a workload may therefore reference only the Secrets its own release renders and its own
///     operator Secret, through env, envFrom, a secret volume or a projected volume. Image pull secrets give the pod
///     nothing to read and are not judged.
/// </summary>
public static class WorkloadSecretReferences
{
    private static readonly string[] ContainerListKeys = ["containers", "initContainers", "ephemeralContainers"];

    /// <summary>Each reference to a Secret outside the release, by object and Secret name; empty when none.</summary>
    public static IReadOnlyList<string> Violations(HelmRenderedRelease? rendered, string ownOperatorSecretName)
    {
        var violations = new List<string>();
        if (rendered is null)
        {
            violations.Add("no rendered release to check the Secret references of");
            return violations;
        }

        var manifests = new List<string> { rendered.Manifest };
        manifests.AddRange(rendered.Hooks.Where(hook => !hook.IsTestOnly).Select(hook => hook.Manifest));

        var allowedSecretNames = new HashSet<string>(StringComparer.Ordinal) { ownOperatorSecretName };
        foreach (var manifest in manifests)
        {
            allowedSecretNames.UnionWith(RenderedSecretNames(manifest));
        }

        foreach (var manifest in manifests)
        {
            foreach (var (kind, objectName, podSpec) in WorkloadWriteModeBound.PodSpecs(manifest, violations))
            {
                foreach (var secretName in ReferencedSecretNames(podSpec).Where(name => !allowedSecretNames.Contains(name)))
                {
                    violations.Add($"{kind} '{objectName}' references Secret '{secretName}', which its release does not render");
                }
            }
        }

        return violations;
    }

    private static IEnumerable<string> RenderedSecretNames(string manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest))
        {
            yield break;
        }

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(manifest));
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var document in stream.Documents)
        {
            if (document.RootNode is YamlMappingNode root &&
                WorkloadWriteModeBound.Scalar(root, "kind") == "Secret" &&
                WorkloadWriteModeBound.Child(root, "metadata") is YamlMappingNode metadata &&
                WorkloadWriteModeBound.Scalar(metadata, "name") is { Length: > 0 } secretName)
            {
                yield return secretName;
            }
        }
    }

    private static IEnumerable<string> ReferencedSecretNames(YamlMappingNode podSpec)
    {
        foreach (var containerListKey in ContainerListKeys)
        {
            foreach (var container in MappingItems(podSpec, containerListKey))
            {
                foreach (var environmentEntry in MappingItems(container, "env"))
                {
                    if (WorkloadWriteModeBound.Child(environmentEntry, "valueFrom") is YamlMappingNode valueFrom &&
                        WorkloadWriteModeBound.Child(valueFrom, "secretKeyRef") is YamlMappingNode secretKeyRef)
                    {
                        yield return WorkloadWriteModeBound.Scalar(secretKeyRef, "name") ?? string.Empty;
                    }
                }

                foreach (var environmentSource in MappingItems(container, "envFrom"))
                {
                    if (WorkloadWriteModeBound.Child(environmentSource, "secretRef") is YamlMappingNode secretRef)
                    {
                        yield return WorkloadWriteModeBound.Scalar(secretRef, "name") ?? string.Empty;
                    }
                }
            }
        }

        foreach (var volume in MappingItems(podSpec, "volumes"))
        {
            if (WorkloadWriteModeBound.Child(volume, "secret") is YamlMappingNode secretVolume)
            {
                yield return WorkloadWriteModeBound.Scalar(secretVolume, "secretName") ?? string.Empty;
            }

            if (WorkloadWriteModeBound.Child(volume, "projected") is YamlMappingNode projected)
            {
                foreach (var source in MappingItems(projected, "sources"))
                {
                    if (WorkloadWriteModeBound.Child(source, "secret") is YamlMappingNode projectedSecret)
                    {
                        yield return WorkloadWriteModeBound.Scalar(projectedSecret, "name") ?? string.Empty;
                    }
                }
            }
        }
    }

    private static IEnumerable<YamlMappingNode> MappingItems(YamlMappingNode parent, string key) =>
        WorkloadWriteModeBound.Child(parent, key) is YamlSequenceNode sequence
            ? sequence.Children.OfType<YamlMappingNode>()
            : [];
}

/// <summary>A pod of the workload references a Secret its release does not render.</summary>
public sealed class WorkloadSecretReferenceException(string message) : Exception(message);
