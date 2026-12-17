using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Communication.Operator.Tests.Common;

/// <summary>A logger that keeps every formatted entry with its level, for asserting what was logged.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Message)> _entries = [];
    private readonly List<(LogLevel Level, string Text)> _textsWithExceptions = [];

    public IReadOnlyList<(LogLevel Level, string Message)> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToList();
            }
        }
    }

    /// <summary>Every entry as a log sink writes it: the message and, below it, the exception.</summary>
    public IReadOnlyList<(LogLevel Level, string Text)> TextsWithExceptions
    {
        get
        {
            lock (_entries)
            {
                return _textsWithExceptions.ToList();
            }
        }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        lock (_entries)
        {
            var message = formatter(state, exception);
            _entries.Add((logLevel, message));
            _textsWithExceptions.Add((logLevel, $"{message}\n{exception}"));
        }
    }
}
