using k8s.Models;
using Meshmakers.Octo.Communication.Operator.Services;
using NSubstitute;

namespace Meshmakers.Octo.Communication.Operator.Tests.Reconcilers.WorkloadReconcilerTests;

/// <summary>The Secrets of one namespace behind the gateway substitute, so a test asserts what is left of them.</summary>
internal sealed class InMemorySecretStore
{
    private readonly Dictionary<string, V1Secret> _secrets = new(StringComparer.Ordinal);

    public InMemorySecretStore(IDeploymentSiteKubernetesGateway gateway)
    {
        gateway.SecretExistsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _secrets.ContainsKey(call.ArgAt<string>(1)));
        gateway.ReadSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => _secrets.GetValueOrDefault(call.ArgAt<string>(1)));
        gateway.When(site => site.CreateSecretAsync(Arg.Any<string>(), Arg.Any<V1Secret>(), Arg.Any<CancellationToken>()))
            .Do(call => _secrets.Add(call.Arg<V1Secret>().Metadata.Name, call.Arg<V1Secret>()));
        gateway.When(site => site.DeleteSecretAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _secrets.Remove(call.ArgAt<string>(1)));
        gateway.When(site => site.SetSecretLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<CancellationToken>()))
            .Do(call => _secrets[call.ArgAt<string>(1)].Metadata.Labels[call.ArgAt<string>(2)] = call.ArgAt<string>(3));
        gateway.ListSecretMetadataAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => ListByLabels(call.ArgAt<string>(1)));
        gateway.GetSecretNamesInUseAsync(Arg.Any<string>(), Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<string>>().Where(NamesInUse.Contains).ToHashSet());
    }

    public HashSet<string> NamesInUse { get; } = new(StringComparer.Ordinal);

    public IReadOnlyCollection<string> Names => _secrets.Keys.ToArray();

    public V1Secret this[string name] => _secrets[name];

    public void Put(string name, string key, string value, IDictionary<string, string>? labels = null) =>
        _secrets[name] = new V1Secret
        {
            Metadata = new V1ObjectMeta { Name = name, Labels = labels ?? new Dictionary<string, string>() },
            Data = new Dictionary<string, byte[]> { [key] = System.Text.Encoding.UTF8.GetBytes(value) },
        };

    private IReadOnlyList<V1ObjectMeta> ListByLabels(string labelSelector)
    {
        var requiredLabels = labelSelector.Split(',').Select(term => term.Split('=', 2)).ToArray();
        return _secrets.Values
            .Select(secret => secret.Metadata)
            .Where(metadata => requiredLabels.All(required =>
                metadata.Labels.TryGetValue(required[0], out var value) && value == required[1]))
            .ToArray();
    }
}
