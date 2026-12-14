using Microsoft.Extensions.Logging;

namespace KeepInMD.Cli;

/// <summary>
/// stderr logging (contracts §1.4): one line per record in the shape
/// <c>2026-12-14T18:20:00.123+01:00 [INFO ] op=3fa9c2d1 create ... duration=231ms</c>.
/// A minimal Microsoft.Extensions.Logging provider writing to an injected
/// TextWriter (production: Console.Error; tests: captured writers) so log
/// routing is explicit and stdout stays reserved for results and payloads.
/// </summary>
internal static class CliLogging
{
    /// <summary>Environment variable overriding the configured log level (contracts §1.4).</summary>
    public const string LogLevelEnvironmentVariable = "KEEPINMD_LOG_LEVEL";

    public static ILoggerFactory Create(TextWriter stderr, LogLevel minimumLevel) =>
        LoggerFactory.Create(builder =>
        {
            builder.SetMinimumLevel(minimumLevel);
            builder.AddProvider(new ContractLogProvider(stderr, minimumLevel));
        });

    /// <summary>
    /// Resolves the log level with the contracts §1.4 priority:
    /// <c>--verbose</c> flag &gt; <c>KEEPINMD_LOG_LEVEL</c> env &gt; config
    /// <c>logging.level</c> &gt; surface default. Unparseable env/config
    /// values fall through to the next source.
    /// </summary>
    public static LogLevel ResolveLevel(bool verbose, string? configuredLevel, LogLevel surfaceDefault)
    {
        if (verbose)
        {
            return LogLevel.Debug;
        }

        if (TryParseLevel(Environment.GetEnvironmentVariable(LogLevelEnvironmentVariable), out var fromEnv))
        {
            return fromEnv;
        }

        if (TryParseLevel(configuredLevel, out var fromConfig))
        {
            return fromConfig;
        }

        return surfaceDefault;
    }

    /// <summary>Accepts level names ("debug", "Warning", ...) and numbers ("0".."6").</summary>
    public static bool TryParseLevel(string? value, out LogLevel level)
    {
        level = LogLevel.Warning;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var text = value.Trim();
        if (Enum.TryParse(text, ignoreCase: true, out level) && Enum.IsDefined(level))
        {
            return true;
        }

        if (int.TryParse(text, out var numeric) && Enum.IsDefined(typeof(LogLevel), numeric))
        {
            level = (LogLevel)numeric;
            return true;
        }

        return false;
    }

    /// <summary>One contract-shaped log line (also used for pre-logger failures).</summary>
    public static string FormatLine(LogLevel level, string message) =>
        $"{DateTimeOffset.Now:yyyy-MM-dd'T'HH:mm:ss.fffzzz} [{LevelTag(level)}] {message}";

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRIT ",
        _ => "NONE ",
    };
}

internal sealed class ContractLogProvider(TextWriter output, LogLevel minimumLevel) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ContractLogger(output, minimumLevel);

    public void Dispose()
    {
        // Nothing to dispose: the writer is owned by the host.
    }
}

internal sealed class ContractLogger(TextWriter output, LogLevel minimumLevel) : ILogger
{
    // Static gate: every logger of the process serializes writes to the
    // shared stderr stream (Console.Error is thread-safe; captured writers
    // in tests may not be).
    private static readonly object Gate = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= minimumLevel && logLevel != LogLevel.None;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var line = CliLogging.FormatLine(logLevel, formatter(state, exception));
        lock (Gate)
        {
            output.WriteLine(line);
            if (exception is not null)
            {
                output.WriteLine(exception.ToString());
            }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}
