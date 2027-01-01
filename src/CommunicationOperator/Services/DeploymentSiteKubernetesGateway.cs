using System.Net;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Entities;

namespace Meshmakers.Octo.Communication.Operator.Services;

public class DeploymentSiteKubernetesGateway : IDeploymentSiteKubernetesGateway
{
    private const string CrdGroup = "octo-mesh.meshmakers.io";
    private const string CrdVersion = "v1";
    private const string CrdPlural = "deploymentsites";

    private readonly IKubernetes _kubernetesClient;

    public DeploymentSiteKubernetesGateway(IKubernetes kubernetesClient)
    {
        _kubernetesClient = kubernetesClient;
    }

    public async Task<bool> DeploymentSiteExistsAsync(string @namespace, string name, CancellationToken cancellationToken = default)
    {
        try
        {
            await _kubernetesClient.CustomObjects.GetNamespacedCustomObjectAsync(
                CrdGroup, CrdVersion, @namespace, CrdPlural, name, cancellationToken);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public Task CreateDeploymentSiteAsync(string @namespace, object resource, CancellationToken cancellationToken = default) =>
        _kubernetesClient.CustomObjects.CreateNamespacedCustomObjectAsync(
            resource, CrdGroup, CrdVersion, @namespace, CrdPlural, cancellationToken: cancellationToken);

    public Task DeleteDeploymentSiteAsync(string @namespace, string name, CancellationToken cancellationToken = default) =>
        _kubernetesClient.CustomObjects.DeleteNamespacedCustomObjectAsync(
            CrdGroup, CrdVersion, @namespace, CrdPlural, name, cancellationToken: cancellationToken);

    public async Task<bool> SecretExistsAsync(string @namespace, string name, CancellationToken cancellationToken = default)
    {
        try
        {
            await _kubernetesClient.CoreV1.ReadNamespacedSecretAsync(name, @namespace, cancellationToken: cancellationToken);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task<V1Secret?> ReadSecretAsync(string @namespace, string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _kubernetesClient.CoreV1.ReadNamespacedSecretAsync(name, @namespace,
                cancellationToken: cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public Task CreateSecretAsync(string @namespace, V1Secret secret, CancellationToken cancellationToken = default) =>
        _kubernetesClient.CoreV1.CreateNamespacedSecretAsync(secret, @namespace, cancellationToken: cancellationToken);

    public Task DeleteSecretAsync(string @namespace, string name, CancellationToken cancellationToken = default) =>
        _kubernetesClient.CoreV1.DeleteNamespacedSecretAsync(name, @namespace, cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<V1ObjectMeta>> ListSecretMetadataAsync(string @namespace, string labelSelector,
        CancellationToken cancellationToken = default)
    {
        var secrets = await _kubernetesClient.CoreV1.ListNamespacedSecretAsync(@namespace,
            labelSelector: labelSelector, cancellationToken: cancellationToken);
        return secrets.Items.Select(secret => secret.Metadata).ToArray();
    }

    public Task SetSecretLabelAsync(string @namespace, string name, string label, string value,
        CancellationToken cancellationToken = default)
    {
        var labelPatch = new
        {
            metadata = new { labels = new Dictionary<string, string> { [label] = value } },
        };
        var patch = new V1Patch(KubernetesJson.Serialize(labelPatch), V1Patch.PatchType.MergePatch);
        return _kubernetesClient.CoreV1.PatchNamespacedSecretAsync(patch, name, @namespace,
            fieldManager: FieldManagerName, cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlySet<string>> GetSecretNamesInUseAsync(string @namespace,
        IReadOnlyCollection<string> secretNames, CancellationToken cancellationToken = default)
    {
        var deployments = await _kubernetesClient.AppsV1.ListNamespacedDeploymentAsync(@namespace,
            cancellationToken: cancellationToken);
        var pods = await _kubernetesClient.CoreV1.ListNamespacedPodAsync(@namespace,
            cancellationToken: cancellationToken);
        return SecretNamesIn(deployments.Items, pods.Items, secretNames);
    }

    internal static IReadOnlySet<string> SecretNamesIn(IEnumerable<V1Deployment> deployments, IEnumerable<V1Pod> pods,
        IReadOnlyCollection<string> secretNames)
    {
        var deploymentSpecs = deployments.Select(deployment => KubernetesJson.Serialize(deployment.Spec));
        var livePodSpecs = pods
            .Where(pod => pod.Metadata?.DeletionTimestamp is null)
            .Select(pod => KubernetesJson.Serialize(pod.Spec));
        var liveSpecs = deploymentSpecs.Concat(livePodSpecs).ToArray();

        return secretNames
            .Where(secretName => liveSpecs.Any(spec => spec.Contains(secretName, StringComparison.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    ///     Field manager this operator writes under when it patches an object outside helm (AB#5325).
    /// </summary>
    /// <remarks>
    ///     Naming it is not cosmetic: an unnamed write is recorded as the manager <c>unknown</c>, which
    ///     is both unattributable and indistinguishable from a person's <c>kubectl patch</c>.
    /// </remarks>
    public const string FieldManagerName = "octo-communication-operator";

    public async Task<int> ScaleDeploymentsByInstanceAsync(string @namespace, string instance, int replicas,
        CancellationToken cancellationToken = default)
    {
        var deployments = await _kubernetesClient.AppsV1.ListNamespacedDeploymentAsync(@namespace,
            labelSelector: $"app.kubernetes.io/instance={instance}", cancellationToken: cancellationToken);

        var patch = new V1Patch($"{{\"spec\":{{\"replicas\":{replicas}}}}}", V1Patch.PatchType.MergePatch);
        var patched = 0;
        foreach (var deployment in deployments.Items)
        {
            // 🔴 AB#5325: name the field manager. Without one the apiserver records this write under
            // the manager "unknown", and Helm 4's server-side apply then reports a conflict with
            // "unknown" on .spec.replicas on the NEXT deploy of the same workload — measured on
            // 2026-09-23, where a pool scale-up at 08:58 made the following deploy fail. An
            // anonymous manager also makes the conflict unattributable: the operator's own scale
            // path is indistinguishable from a person's kubectl patch, and the diagnosis then
            // blames a human who never touched it. The conflict itself is AB#5350.
            await _kubernetesClient.AppsV1.PatchNamespacedDeploymentAsync(patch,
                deployment.Metadata.Name, @namespace, fieldManager: FieldManagerName,
                cancellationToken: cancellationToken);
            patched++;
        }

        return patched;
    }

    public async Task<string?> GetPodTemplateServiceAccountAsync(string @namespace, string kind, string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var podTemplate = kind switch
            {
                "Deployment" => (await _kubernetesClient.AppsV1.ReadNamespacedDeploymentAsync(name, @namespace,
                    cancellationToken: cancellationToken)).Spec?.Template,
                "StatefulSet" => (await _kubernetesClient.AppsV1.ReadNamespacedStatefulSetAsync(name, @namespace,
                    cancellationToken: cancellationToken)).Spec?.Template,
                "ReplicaSet" => (await _kubernetesClient.AppsV1.ReadNamespacedReplicaSetAsync(name, @namespace,
                    cancellationToken: cancellationToken)).Spec?.Template,
                _ => null,
            };
            var accountName = podTemplate?.Spec?.ServiceAccountName;
            return string.IsNullOrEmpty(accountName) ? podTemplate?.Spec?.ServiceAccount : accountName;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<string?> GetOwnServiceAccountAsync(CancellationToken cancellationToken = default)
    {
        const string serviceAccountPrefix = "system:serviceaccount:";
        var question = new V1SelfSubjectReview
        {
            ApiVersion = "authentication.k8s.io/v1",
            Kind = "SelfSubjectReview",
        };
        var review = await _kubernetesClient.AuthenticationV1.CreateSelfSubjectReviewAsync(question,
            cancellationToken: cancellationToken);
        var userName = review.Status?.UserInfo?.Username;
        if (userName?.StartsWith(serviceAccountPrefix, StringComparison.Ordinal) != true)
        {
            return null;
        }

        var namespaceAndAccount = userName[serviceAccountPrefix.Length..].Split(':');
        return namespaceAndAccount.Length == 2 ? namespaceAndAccount[1] : null;
    }

    public async Task<IReadOnlyList<int>> GetDeploymentReplicasByInstanceAsync(string @namespace, string instance,
        CancellationToken cancellationToken = default)
    {
        // Same label selector as the scale patch above, on purpose: the question this answers is
        // "what did the scale verb leave behind", and deriving the Deployment name from the release
        // would be wrong for Application charts that render {release}-{chart}.
        var deployments = await _kubernetesClient.AppsV1.ListNamespacedDeploymentAsync(@namespace,
            labelSelector: $"app.kubernetes.io/instance={instance}", cancellationToken: cancellationToken);

        // Spec.Replicas is nullable in the generated model but defaulted by the apiserver on write,
        // so a null here means the object could not be read as expected — skip it rather than
        // reporting the API default as if it had been observed.
        return deployments.Items
            .Select(d => d.Spec?.Replicas)
            .Where(r => r.HasValue)
            .Select(r => r!.Value)
            .ToArray();
    }

    public async Task<V1OwnerReference?> TryGetDeploymentSiteOwnerReferenceAsync(string @namespace, string name,
        CancellationToken cancellationToken = default)
    {
        object raw;
        try
        {
            raw = await _kubernetesClient.CustomObjects.GetNamespacedCustomObjectAsync(
                CrdGroup, CrdVersion, @namespace, CrdPlural, name, cancellationToken);
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        // The custom-objects API is untyped; round-trip through the Kubernetes serializer rather
        // than poking at the raw JSON so the metadata shape stays owned by the client library.
        var entity = KubernetesJson.Deserialize<V1DeploymentSiteEntity>(KubernetesJson.Serialize(raw));
        var uid = entity?.Metadata?.Uid;
        if (string.IsNullOrEmpty(uid))
        {
            return null;
        }

        return new V1OwnerReference
        {
            ApiVersion = $"{CrdGroup}/{CrdVersion}",
            Kind = "DeploymentSite",
            Name = name,
            Uid = uid,
            // Not a controller reference: the deployment site's resources are created by helm, and claiming
            // controller ownership would make this operator the single controlling owner of
            // objects another component manages.
            Controller = false,
            // Blocking owner deletion needs `update` on the owner's finalizers subresource and
            // turns a tenant delete into a wait on every dependent. Garbage collection is a
            // safety net here, not a transaction.
            BlockOwnerDeletion = false,
        };
    }

    public async Task<int> SetDeploymentOwnerReferenceByInstanceAsync(string @namespace, string instance,
        V1OwnerReference ownerReference, CancellationToken cancellationToken = default)
    {
        var deployments = await _kubernetesClient.AppsV1.ListNamespacedDeploymentAsync(@namespace,
            labelSelector: $"app.kubernetes.io/instance={instance}", cancellationToken: cancellationToken);

        var body = KubernetesJson.Serialize(new V1Deployment
        {
            Metadata = new V1ObjectMeta { OwnerReferences = [ownerReference] },
        });
        var patch = new V1Patch(body, V1Patch.PatchType.MergePatch);

        var patched = 0;
        foreach (var deployment in deployments.Items)
        {
            await _kubernetesClient.AppsV1.PatchNamespacedDeploymentAsync(patch,
                deployment.Metadata.Name, @namespace, cancellationToken: cancellationToken);
            patched++;
        }

        return patched;
    }

    public async Task<DateTime?> GetSecretCreationTimestampAsync(string @namespace, string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var secret = await _kubernetesClient.CoreV1.ReadNamespacedSecretAsync(name, @namespace,
                cancellationToken: cancellationToken);
            return secret.Metadata?.CreationTimestamp;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>Label all pods of the communication operator chart carry, whatever their release (instance).</summary>
    internal const string OperatorNameLabel = "app.kubernetes.io/name";

    public async Task<bool?> IsAnotherOperatorPodAliveAsync(string releaseNamespace,
        CancellationToken cancellationToken = default)
    {
        var ownNamespace = Environment.GetEnvironmentVariable("POD_NAMESPACE");
        var ownName = Environment.GetEnvironmentVariable("HOSTNAME");
        if (string.IsNullOrWhiteSpace(ownName))
        {
            ownName = Environment.MachineName;
        }

        if (string.IsNullOrWhiteSpace(ownNamespace) || string.IsNullOrWhiteSpace(ownName))
        {
            return null;
        }

        return await IsAnotherOperatorPodAliveAsync(ownNamespace, ownName, releaseNamespace, cancellationToken);
    }

    /// <summary>Core of <see cref="IsAnotherOperatorPodAliveAsync(string, CancellationToken)"/> against this gateway's client.</summary>
    internal Task<bool?> IsAnotherOperatorPodAliveAsync(string ownNamespace, string ownName,
        string releaseNamespace, CancellationToken cancellationToken) =>
        IsAnotherOperatorPodAliveAsync(ownNamespace, ownName, releaseNamespace,
            (name, ns, ct) => _kubernetesClient.CoreV1.ReadNamespacedPodAsync(name, ns, cancellationToken: ct),
            async (ns, selector, ct) =>
                (await _kubernetesClient.CoreV1.ListNamespacedPodAsync(ns, labelSelector: selector, cancellationToken: ct)).Items,
            cancellationToken);

    /// <summary>
    /// Testable core: reads this pod, takes its <c>app.kubernetes.io/name</c> label and lists the pods with that label in
    /// this pod's namespace and in the release namespace. Fail closed: no label, a read or list error (403 included)
    /// = <c>null</c>.
    /// </summary>
    internal static async Task<bool?> IsAnotherOperatorPodAliveAsync(string ownNamespace, string ownName,
        string releaseNamespace,
        Func<string, string, CancellationToken, Task<V1Pod>> readPod,
        Func<string, string, CancellationToken, Task<IList<V1Pod>>> listPods,
        CancellationToken cancellationToken)
    {
        try
        {
            var self = await readPod(ownName, ownNamespace, cancellationToken);
            if (self?.Metadata?.Labels == null
                || !self.Metadata.Labels.TryGetValue(OperatorNameLabel, out var operatorName)
                || string.IsNullOrWhiteSpace(operatorName))
            {
                return null;
            }

            var selector = $"{OperatorNameLabel}={operatorName}";
            foreach (var ns in new[] { ownNamespace, releaseNamespace }.Where(n => !string.IsNullOrWhiteSpace(n))
                         .Distinct(StringComparer.Ordinal))
            {
                var pods = await listPods(ns, selector, cancellationToken);
                if (pods == null)
                {
                    // No list is no answer: fail closed.
                    return null;
                }

                if (AnyOtherLiveOperatorPod(self, pods))
                {
                    return true;
                }
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Not in a pod, no permission to list pods in the release namespace, API error: cannot tell.
            return null;
        }
    }

    /// <summary>
    /// AB#10423: whether <paramref name="pods"/> (already filtered to the operator chart's name label) holds a live
    /// pod other than <paramref name="self"/>. Every other pod counts - another replica of this release, another
    /// operator release (e.g. an edge operator) - unless it is in phase <c>Succeeded</c> or <c>Failed</c>; a
    /// terminating pod (deletion timestamp set, still running) counts, its helm process may still run.
    /// </summary>
    internal static bool AnyOtherLiveOperatorPod(V1Pod self, IEnumerable<V1Pod> pods) =>
        pods.Any(p => !IsSamePod(p, self) && IsAlive(p));

    private static bool IsSamePod(V1Pod pod, V1Pod self) =>
        !string.IsNullOrEmpty(self.Metadata?.Uid)
            ? string.Equals(pod.Metadata?.Uid, self.Metadata.Uid, StringComparison.Ordinal)
            : string.Equals(pod.Metadata?.Name, self.Metadata?.Name, StringComparison.Ordinal)
              && string.Equals(pod.Metadata?.NamespaceProperty, self.Metadata?.NamespaceProperty, StringComparison.Ordinal);

    private static bool IsAlive(V1Pod pod) =>
        !string.Equals(pod.Status?.Phase, "Succeeded", StringComparison.Ordinal)
        && !string.Equals(pod.Status?.Phase, "Failed", StringComparison.Ordinal);

    public async Task<bool?> IsNamespacedKindAsync(string apiVersion, string kind,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiVersion) || string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        try
        {
            V1APIResourceList resources;
            var slash = apiVersion.IndexOf('/');
            if (slash < 0)
            {
                // The core group has no group name; its only version is v1.
                if (!string.Equals(apiVersion, "v1", StringComparison.Ordinal))
                {
                    return null;
                }

                resources = await _kubernetesClient.CoreV1.GetAPIResourcesAsync(cancellationToken);
            }
            else
            {
                resources = await _kubernetesClient.CustomObjects.GetAPIResourcesAsync(apiVersion[..slash],
                    apiVersion[(slash + 1)..], cancellationToken);
            }

            // Subresources (pods/log) carry the parent's kind; only the resource itself says the scope.
            var resource = resources?.Resources?.FirstOrDefault(r =>
                string.Equals(r.Kind, kind, StringComparison.Ordinal) && r.Name != null && !r.Name.Contains('/'));
            return resource?.Namespaced;
        }
        catch (HttpOperationException)
        {
            return null;
        }
    }

    public Task ApplyTraefikMiddlewareAsync(string @namespace, string name, object resource,
        CancellationToken cancellationToken = default) =>
        _kubernetesClient.CustomObjects.PatchNamespacedCustomObjectAsync(
            new V1Patch(KubernetesJson.Serialize(resource), V1Patch.PatchType.ApplyPatch),
            Reconcilers.WorkloadTraefikBodyLimit.MiddlewareGroup, Reconcilers.WorkloadTraefikBodyLimit.MiddlewareVersion,
            @namespace, Reconcilers.WorkloadTraefikBodyLimit.MiddlewarePlural, name,
            fieldManager: "communication-operator", force: true, cancellationToken: cancellationToken);

    public async Task<bool> DeleteTraefikMiddlewareAsync(string @namespace, string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _kubernetesClient.CustomObjects.DeleteNamespacedCustomObjectAsync(
                Reconcilers.WorkloadTraefikBodyLimit.MiddlewareGroup,
                Reconcilers.WorkloadTraefikBodyLimit.MiddlewareVersion, @namespace,
                Reconcilers.WorkloadTraefikBodyLimit.MiddlewarePlural, name, cancellationToken: cancellationToken);
            return true;
        }
        catch (HttpOperationException ex) when (ex.Response.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }
}
