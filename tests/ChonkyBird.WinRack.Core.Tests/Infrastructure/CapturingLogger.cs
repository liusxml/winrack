using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace ChonkyBird.WinRack.Core.Tests.Infrastructure;

internal sealed record CapturedLogEntry(LogLevel Level, EventId EventId, string Message);

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public ConcurrentQueue<CapturedLogEntry> Entries { get; } = new();

    public IDisposable BeginScope<TState>(TState state)
        where TState : notnull
        => NullLogScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        Entries.Enqueue(new CapturedLogEntry(logLevel, eventId, formatter(state, exception)));
    }
}

internal sealed class NullLogScope : IDisposable
{
    public static readonly NullLogScope Instance = new();

    public void Dispose()
    {
        // Intentional no-op scope for unit-test log capture.
    }
}
