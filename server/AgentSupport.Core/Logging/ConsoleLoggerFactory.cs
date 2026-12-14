using System.Globalization;

namespace AgentSupport.Core.Logging;

/// <summary>
/// Lines to stdout (Warning and above to stderr), one per line, UTC timestamp first: what a container's log collector
/// reads. Lines below <see cref="MinimumLevel"/> are dropped.
/// </summary>
public sealed class ConsoleLoggerFactory(LogLevel minimumLevel) : ILoggerFactory
{
    /// <summary>The variable that sets the minimum level by name (Trace, Debug, Info, Warning, Error, Fatal).</summary>
    public const string LevelVariable = "SUPPORT_LOG_LEVEL";

    private static readonly Lock Write = new();

    public LogLevel MinimumLevel { get; } = minimumLevel;

    /// <summary>The level <see cref="LevelVariable"/> names, else <paramref name="fallback"/>.</summary>
    public static LogLevel LevelFrom(Func<string, string?> read, LogLevel fallback) =>
        Enum.TryParse<LogLevel>(read(LevelVariable)?.Trim(), ignoreCase: true, out var level) && Enum.IsDefined(level) ? level : fallback;

    public ILogger Create(string source) => new ConsoleLogger(source, this);

    public ILogger Create<T>() => Create(typeof(T));

    public ILogger Create(Type type) => Create(type.FullName ?? type.Name);

    private sealed class ConsoleLogger(string source, ConsoleLoggerFactory factory) : ILogger
    {
        public string Source { get; } = source;

        public void Log(LogLevel level, string message) => Emit(level, message, null);

        public void Log(LogLevel level, Exception exception) => Emit(level, exception.Message, exception);

        public void Log(LogLevel level, Exception exception, string message) => Emit(level, message, exception);

        private void Emit(LogLevel level, string message, Exception? exception)
        {
            if (level < factory.MinimumLevel) return;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{level}] {Source}: {message}");
            if (exception is not null) line += Environment.NewLine + exception;
            lock (Write)
            {
                (level >= LogLevel.Warning ? Console.Error : Console.Out).WriteLine(line);
            }
        }
    }
}
