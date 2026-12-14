namespace AgentSupport.Core.Logging;

/// <summary>A log line's severity.</summary>
public enum LogLevel
{
    Trace = 0,
    Debug = 1,
    Info = 2,
    Warning = 3,
    Error = 4,
    Fatal = 5,
}

/// <summary>
/// The engine's logging seam: a source and three ways to write a line. The host decides where lines go
/// (<see cref="ConsoleLoggerFactory"/> by default); nothing in the engine logs a request's headers, a token or a secret.
/// </summary>
public interface ILogger
{
    /// <summary>The source this logger writes as (usually a type name).</summary>
    string Source { get; }

    void Log(LogLevel level, string message);

    void Log(LogLevel level, Exception exception);

    void Log(LogLevel level, Exception exception, string message);
}

/// <summary>Makes a logger per source.</summary>
public interface ILoggerFactory
{
    ILogger Create(string source);

    ILogger Create<T>();

    ILogger Create(Type type);
}
