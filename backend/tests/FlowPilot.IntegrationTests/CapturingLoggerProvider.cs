using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace FlowPilot.IntegrationTests;

/// <summary>
/// Captures everything a log sink could write: the rendered message, every structured value, every scope value and
/// the full exception text. A JSON console logger (production) writes all of these, so all of them must be clean.
/// </summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public ConcurrentQueue<CapturedLog> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    internal sealed record CapturedLog(string Category, LogLevel Level, string EventName, string Text);

    private sealed class Logger(CapturingLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var parts = new List<string> { formatter(state, exception) };

            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                parts.AddRange(values.Select(v => $"{v.Key}={v.Value}"));
            }

            provider._scopes.ForEachScope(
                (scope, list) =>
                {
                    list.Add(scope?.ToString() ?? string.Empty);
                    if (scope is IEnumerable<KeyValuePair<string, object?>> scopeValues)
                    {
                        list.AddRange(scopeValues.Select(v => $"{v.Key}={v.Value}"));
                    }
                },
                parts);

            if (exception is not null)
            {
                parts.Add(exception.ToString());
            }

            provider.Entries.Enqueue(new CapturedLog(category, logLevel, eventId.Name ?? string.Empty, string.Join(" | ", parts)));
        }
    }
}
