using k8s.Models;

namespace Meshmakers.Octo.Communication.Operator.Services;

/// <summary>
/// Thin abstraction over <see cref="k8s.IKubernetes"/> for the resources the
/// <see cref="DeploymentSiteManager"/> touches: DeploymentSite custom
/// resources and the per-tenant broker credentials Secret. Encapsulates the
/// 404-via-<c>HttpOperationException</c> idiom of the Kubernetes client so
/// that the manager can be tested without mocking the k8s SDK directly.
/// </summary>
public interface IDeploymentSiteKubernetesGateway
{
    Task<bool> DeploymentSiteExistsAsync(string @namespace, string name, CancellationToken cancellationToken = default);

    Task CreateDeploymentSiteAsync(string @namespace, object resource, CancellationToken cancellationToken = default);

    Task DeleteDeploymentSiteAsync(string @namespace, string name, CancellationToken cancellationToken = default);

    Task<bool> SecretExistsAsync(string @namespace, string name, CancellationToken cancellationToken = default);

    Task CreateSecretAsync(string @namespace, V1Secret secret, CancellationToken cancellationToken = default);

    /// <summary>The Secret, or <c>null</c> when it does not exist.</summary>
    Task<V1Secret?> ReadSecretAsync(string @namespace, string name, CancellationToken cancellationToken = default);

    Task DeleteSecretAsync(string @namespace, string name, CancellationToken cancellationToken = default);

    /// <summary>Metadata, never the data, of every Secret that carries <paramref name="labelSelector"/>.</summary>
    Task<IReadOnlyList<V1ObjectMeta>> ListSecretMetadataAsync(string @namespace, string labelSelector,
        CancellationToken cancellationToken = default);

    Task SetSecretLabelAsync(string @namespace, string name, string label, string value,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The names of <paramref name="secretNames"/> that a pod or the pod template of a Deployment in the namespace
    /// names anywhere. A pod that is already being deleted does not count.
    /// </summary>
    Task<IReadOnlySet<string>> GetSecretNamesInUseAsync(string @namespace, IReadOnlyCollection<string> secretNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the creation timestamp of the secret, or <c>null</c> when it does not exist.
    /// Used by the helm stale-lock recovery (AB#4894) to judge whether a <c>pending-*</c>
    /// release secret belongs to a live helm run or to one killed mid-upgrade.
    /// </summary>
    Task<DateTime?> GetSecretCreationTimestampAsync(string @namespace, string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// AB#10423: whether a communication operator pod other than this one is alive and could therefore hold a
    /// helm lock on a release in <paramref name="releaseNamespace"/>. Looks at every pod with this pod's
    /// <c>app.kubernetes.io/name</c> label - every replica and every operator release of the same chart (central
    /// or edge, any instance) - in this pod's namespace and in <paramref name="releaseNamespace"/>. A pod counts as
    /// alive until it is gone or in phase <c>Succeeded</c>/<c>Failed</c>; a terminating pod is still alive.
    /// <c>true</c>: another operator pod is alive; <c>false</c>: this pod is provably the only one;
    /// <c>null</c>: cannot tell (not running in a pod, no label, no permission, API error) - callers must then
    /// treat the lock as possibly held.
    /// </summary>
    Task<bool?> IsAnotherOperatorPodAliveAsync(string releaseNamespace, CancellationToken cancellationToken = default);

    /// <summary>
    /// Patches <c>spec.replicas</c> on every Deployment carrying the
    /// <c>app.kubernetes.io/instance={instance}</c> label (AB#4917, on-demand lifecycle).
    /// The label lookup is deliberate — Application charts may render resource names as
    /// <c>{release}-{chart}</c>, so deriving the Deployment name from the release is unsafe.
    /// A plain merge patch on the Deployment (not the scale subresource) so the call runs
    /// under the operator's existing <c>apps/deployments: ['*']</c> RBAC.
    /// Returns the number of Deployments patched (0 when the release has none).
    /// </summary>
    Task<int> ScaleDeploymentsByInstanceAsync(string @namespace, string instance, int replicas,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Live <c>spec.replicas</c> of every Deployment carrying the
    /// <c>app.kubernetes.io/instance={instance}</c> label (AB#5350) — deliberately the same
    /// selector <see cref="ScaleDeploymentsByInstanceAsync"/> patches through, so what is read
    /// back here is exactly what a scale wrote.
    ///
    /// <para>
    /// Empty when the release owns no Deployments — a first install, or a release that was
    /// undeployed. The list is in apiserver order and is <b>not</b> reduced to a single number:
    /// choosing between several counts is a policy decision and belongs to the caller, not to
    /// the gateway.
    /// </para>
    ///
    /// <para>
    /// A Deployment whose <c>spec.replicas</c> is unset is skipped rather than reported as 1.
    /// The apiserver defaults the field on write, so a live object always carries it; inventing
    /// the default here would turn "could not read it" into a pin that changes what is running.
    /// </para>
    /// </summary>
    Task<IReadOnlyList<int>> GetDeploymentReplicasByInstanceAsync(string @namespace, string instance,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds an owner reference to the <c>DeploymentSite</c> CR named <paramref name="name"/>
    /// in <paramref name="namespace"/>, or returns <c>null</c> when that CR does not exist
    /// (AB#4924). The CR is the only Kubernetes object that represents a tenant, so it is what a
    /// deployment site's resources are owned by: deleting the tenant deletes the CR, and the garbage
    /// collector then takes the deployment site with it.
    /// </summary>
    Task<V1OwnerReference?> TryGetDeploymentSiteOwnerReferenceAsync(string @namespace, string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes <paramref name="ownerReference"/> onto every Deployment carrying the
    /// <c>app.kubernetes.io/instance={instance}</c> label (AB#4924). The list is <b>replaced</b>,
    /// not merged: the operator is the only writer of owner references on the resources it
    /// deploys, so a replace is deterministic and cannot accumulate stale entries across
    /// redeploys. Returns the number of Deployments patched (0 when the release has none).
    /// </summary>
    Task<int> SetDeploymentOwnerReferenceByInstanceAsync(string @namespace, string instance,
        V1OwnerReference ownerReference, CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the API server's discovery whether objects of <paramref name="kind"/> in <paramref name="apiVersion"/>
    /// are namespaced (AB#10274 piece C). <c>true</c> namespaced, <c>false</c> cluster-scoped, <c>null</c> when the
    /// scope cannot be determined (unknown group, version or kind, or discovery failed) - the allow-list then treats
    /// the object as cluster-scoped.
    /// </summary>
    Task<bool?> IsNamespacedKindAsync(string apiVersion, string kind, CancellationToken cancellationToken = default);

    /// <summary>
    /// The ServiceAccount the pod template of a live <c>Deployment</c>, <c>StatefulSet</c> or <c>ReplicaSet</c> names,
    /// in <c>serviceAccountName</c> or the deprecated <c>serviceAccount</c>. <c>null</c> when the object does not exist,
    /// names none, or is of another kind.
    /// </summary>
    Task<string?> GetPodTemplateServiceAccountAsync(string @namespace, string kind, string name,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The ServiceAccount the operator itself is logged in with, as the API server sees it. <c>null</c> when the login is
    /// no ServiceAccount, such as a developer's kubeconfig.
    /// </summary>
    Task<string?> GetOwnServiceAccountAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or updates the Traefik <c>Middleware</c> (<c>traefik.io/v1alpha1</c>) <paramref name="name"/> in
    /// <paramref name="namespace"/> by server-side apply with the operator's field manager (AB#10485). Throws when the API
    /// server refuses it (no CRD, no RBAC), so no workload is installed without it.
    /// </summary>
    Task ApplyTraefikMiddlewareAsync(string @namespace, string name, object resource,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the Traefik <c>Middleware</c> <paramref name="name"/>; <c>false</c> when it does not exist (AB#10485).
    /// </summary>
    Task<bool> DeleteTraefikMiddlewareAsync(string @namespace, string name, CancellationToken cancellationToken = default);
}
