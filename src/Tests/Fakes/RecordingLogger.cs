using Microsoft.Extensions.Logging;

namespace Windlet.Synchroniser.Tests.Fakes;

/// <summary>Keeps what was logged, so a test can say what a repo reported — and show it when an assertion fails.</summary>
public sealed class RecordingLogger : ILogger
{
    private readonly object _gate = new();
    private readonly List<(LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<string> Errors
    {
        get { lock (_gate) return _entries.Where(e => e.Level >= LogLevel.Error).Select(e => e.Message).ToList(); }
    }

    public override string ToString()
    {
        lock (_gate) return string.Join(Environment.NewLine, _entries.Select(e => $"{e.Level}: {e.Message}"));
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (_gate) _entries.Add((logLevel, formatter(state, exception) + (exception is null ? "" : $" [{exception.GetBaseException().Message}]")));
    }
}
