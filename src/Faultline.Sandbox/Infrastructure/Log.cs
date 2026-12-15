namespace Faultline.Sandbox.Infrastructure;

internal static partial class Log
{
    // Scopes: every log line inside them carries these fields, so one request, run or tool call can be
    // followed across all log output by a single id.
    public static readonly Func<ILogger, string, IDisposable?> RequestScope = LoggerMessage.DefineScope<string>("RequestId:{RequestId}");
    public static readonly Func<ILogger, Guid, IDisposable?> RunScope = LoggerMessage.DefineScope<Guid>("RunId:{RunId}");
    public static readonly Func<ILogger, string, string, IDisposable?> CallScope = LoggerMessage.DefineScope<string, string>("CallId:{CallId} Tool:{Tool}");

    [LoggerMessage(2001, LogLevel.Information, "Tool {Tool} finished: error={IsError} code={ErrorCode} in {DurationMs} ms")]
    public static partial void ToolCalled(ILogger logger, string tool, bool isError, string? errorCode, double durationMs);

    [LoggerMessage(2002, LogLevel.Error, "Tool {Tool} crashed")]
    public static partial void ToolCrashed(ILogger logger, Exception exception, string tool);

    [LoggerMessage(2003, LogLevel.Error, "Writing the trace of call {CallId} failed; the run's trace is incomplete")]
    public static partial void TraceWriteFailed(ILogger logger, Exception exception, string callId);
}
