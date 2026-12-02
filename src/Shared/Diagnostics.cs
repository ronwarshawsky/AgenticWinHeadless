using System.Diagnostics;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Json;

namespace BgDesk;

// Only fixed event names and explicitly selected metadata are recorded. Never pass user input or exception messages.
public static class Diagnostics
{
    static ILogger? _log;
    static string? _processAttempt;
    static readonly AsyncLocal<string?> Attempt = new();

    public static void Start(string role, string? attempt = null) => StartCore(role, attempt, null, 5 * 1024 * 1024, 7);

    public static bool DebugRequested()
    {
        try
        {
            var configured = Environment.GetEnvironmentVariable("BGDESK_LOG_LEVEL")
                ?? Environment.GetEnvironmentVariable("BGDESK_LOG_LEVEL", EnvironmentVariableTarget.User);
            return string.Equals(configured, "DEBUG", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    internal static void StartForTests(string role, string directory, long sizeLimit, int retained) =>
        StartCore(role, null, directory, sizeLimit, retained);

    static void StartCore(string role, string? attempt, string? directory, long sizeLimit, int retained)
    {
        try
        {
            var level = DebugRequested() ? LogEventLevel.Debug : LogEventLevel.Information;
            var path = Path.Combine(directory ?? Path.Combine(Common.DataDir, "logs"), "bgdesk-.jsonl");
            _log = new LoggerConfiguration().MinimumLevel.Is(level)
                .Enrich.WithProperty("Role", role)
                .Enrich.WithProperty("Pid", Environment.ProcessId)
                .Enrich.WithProperty("Session", Process.GetCurrentProcess().SessionId)
                .WriteTo.File(new JsonFormatter(renderMessage: false), path,
                    rollingInterval: RollingInterval.Day, fileSizeLimitBytes: sizeLimit,
                    rollOnFileSizeLimit: true, retainedFileCountLimit: retained, shared: true)
                .CreateLogger();
            Attempt.Value = attempt;
            _processAttempt = attempt;
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Failure("process.unhandled", e.ExceptionObject as Exception);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { Info("process.exit"); (_log as IDisposable)?.Dispose(); } catch { } };
            Info("process.start");
        }
        catch { _log = null; } // Diagnostics must never prevent the application from starting.
    }

    public static void Info(string name, long? value = null) => Write(LogEventLevel.Information, name, value);
    public static void Debug(string name, long? value = null) => Write(LogEventLevel.Debug, name, value);
    public static void Failure(string name, Exception? error = null) => Write(LogEventLevel.Error, name, null, error);
    public static string? SetAttempt(string? value) { var old = Attempt.Value; Attempt.Value = value; return old; }
    public static string? CurrentAttempt => Attempt.Value;

    static void Write(LogEventLevel level, string name, long? value, Exception? error = null)
    {
        try
        {
            _log?.Write(level, "{Event} {Attempt} {Value} {ErrorType} {ErrorCode}", name, Attempt.Value ?? _processAttempt, value,
                error?.GetType().FullName, error?.HResult);
        }
        catch { } // File-system failures cannot change application behaviour.
    }
}
