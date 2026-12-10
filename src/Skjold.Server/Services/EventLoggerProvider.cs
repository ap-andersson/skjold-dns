namespace Skjold.Server.Services;

/// <summary>
/// Catches unexpected exceptions for the event log: errors logged by the framework (an unhandled exception in a
/// request, a background task that crashed). Skjold's own code reports its problems to the event log itself, in
/// words, so its categories are left out. The same error repeating is one entry until it's been quiet for 10 minutes.
/// </summary>
public sealed class EventLoggerProvider(IServiceProvider services) : ILoggerProvider
{
    private EventLog? _events;

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Skjold.", StringComparison.Ordinal) ? NoLogger.Instance : new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private EventLog? Events => _events ??= services.GetService<EventLog>();

    private sealed class Logger(EventLoggerProvider provider, string category) : ILogger
    {
        [ThreadStatic] private static bool _inside;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel) || _inside)
                return;
            _inside = true;
            try
            {
                var events = provider.Events;
                if (events is null)
                    return;
                var what = formatter(state, exception);
                var detail = exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})";
                var key = $"exception:{category}:{exception?.GetType().Name}:{(what + detail).GetHashCode():x}";
                events.Ongoing(key, EventLevel.Error, "Unexpected",
                    $"Something went wrong unexpectedly: {what}{detail}. The server log has the details.", TimeSpan.FromMinutes(10));
            }
            catch (Exception)
            {
                // The event log must never break logging.
            }
            finally
            {
                _inside = false;
            }
        }
    }

    private sealed class NoLogger : ILogger
    {
        public static readonly NoLogger Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
