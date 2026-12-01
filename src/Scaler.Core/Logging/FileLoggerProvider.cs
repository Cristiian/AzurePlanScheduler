using Microsoft.Extensions.Logging;

namespace Scaler.Core.Logging;

/// <summary>
/// Writes one log file per day. Every line passes through <see cref="SecretRedactor"/>.
/// Logging never throws: a full disk or a locked file must not stop the app.
/// </summary>
public sealed class FileLoggerProvider(string folder, TimeProvider? clock = null) : ILoggerProvider
{
    private const int DaysKept = 14;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _gate = new();
    private bool _cleaned;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        // Nothing stays open between writes.
    }

    private void Write(LogLevel level, string category, string message, Exception? error)
    {
        var now = _clock.GetLocalNow();
        var entry = $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} {level} {category}: {message}";
        if (error is not null)
        {
            entry += Environment.NewLine + error;
        }

        entry = SecretRedactor.Redact(entry) + Environment.NewLine;

        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(folder);
                RemoveOldFiles(now);
                File.AppendAllText(Path.Combine(folder, $"app-{now:yyyyMMdd}.log"), entry);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine($"Log not written: {failure.Message}");
            }
        }
    }

    private void RemoveOldFiles(DateTimeOffset now)
    {
        if (_cleaned)
        {
            return;
        }

        _cleaned = true;
        var oldest = $"app-{now.AddDays(-DaysKept):yyyyMMdd}.log";
        foreach (var file in Directory.EnumerateFiles(folder, "app-*.log"))
        {
            if (string.CompareOrdinal(Path.GetFileName(file), oldest) < 0)
            {
                File.Delete(file);
            }
        }
    }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Information and not LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                owner.Write(logLevel, category, formatter(state, exception), exception);
            }
        }
    }
}
