using Microsoft.Extensions.Logging;

namespace Stonk.Tests.TestDoubles;

/// <summary>One place where every logger of a test writes, so a test can look at all that was logged.</summary>
internal sealed class LogCollector
{
    private readonly object _gate = new();
    private readonly List<CapturedLogEntry> _entries = [];

    public IReadOnlyList<CapturedLogEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>Every message and every exception text logged so far, as one string.</summary>
    public string AllText => string.Join("\n", Entries.Select(e => e.Message + "\n" + e.Exception));

    public ILogger<T> For<T>() => new Logger<T>(this);

    private void Add(CapturedLogEntry entry)
    {
        lock (_gate)
        {
            _entries.Add(entry);
        }
    }

    private sealed class Logger<T>(LogCollector owner) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            owner.Add(new CapturedLogEntry(logLevel, formatter(state, exception), exception));
    }
}
