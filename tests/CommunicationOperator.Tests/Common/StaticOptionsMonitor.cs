using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Communication.Operator.Tests.Common;

/// <summary>An <see cref="IOptionsMonitor{TOptions}"/> that always answers the one value it was given.</summary>
internal sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;

    public T Get(string? name) => value;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
