using System.Diagnostics;
using System.Text.Json;
using Faultline.Sandbox.Infrastructure;
using Faultline.Sandbox.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using NpgsqlTypes;

namespace Faultline.Sandbox;

/// <summary>
/// The simulated company as an MCP server. One process serves every run; the bearer token on each request
/// selects the run and therefore its database (ADR-0003, ADR-0004).
/// </summary>
public static class SandboxApp
{
    public const string McpPath = "/mcp";
    private const string RequestIdHeader = "X-Request-ID";

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o =>
        {
            o.IncludeScopes = true;
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        });

        builder.Services.Configure<SandboxOptions>(builder.Configuration.GetSection(SandboxOptions.Section));
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<RunTenants>();
        builder.Services.AddSingleton<ToolContext>();

        builder.Services
            .AddMcpServer(o => o.ServerInfo = new Implementation { Name = "faultline-sandbox", Version = typeof(SandboxApp).Assembly.GetName().Version?.ToString() ?? "0" })
            // Stateless: every POST carries its own run token and is handled on its own. No session state
            // to lose, and any sandbox instance can serve any request.
            .WithHttpTransport(o => o.Stateless = true)
            .WithTools<ErpTools>(ToolResults.Json)
            .WithTools<OfficeTools>(ToolResults.Json)
            .WithTools<WorkflowTools>(ToolResults.Json)
            .WithRequestFilters(f => f.AddCallToolFilter(next => (request, ct) => TraceToolCallAsync(next, request, ct)));

        configure?.Invoke(builder);
        var app = builder.Build();

        app.Use(RequestIdAsync);
        app.UseWhen(c => c.Request.Path.StartsWithSegments(McpPath), branch => branch.Use(ResolveRunAsync));
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
        app.MapMcp(McpPath);
        return app;
    }

    /// <summary>Every HTTP request gets a request id: the caller's X-Request-ID if it is sane, otherwise a new one.</summary>
    private static async Task RequestIdAsync(HttpContext http, RequestDelegate next)
    {
        var incoming = http.Request.Headers[RequestIdHeader].ToString();
        var requestId = incoming.Length is > 0 and <= 64 && incoming.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            ? incoming
            : "req_" + Guid.CreateVersion7().ToString("N");
        http.TraceIdentifier = requestId;
        http.Response.Headers[RequestIdHeader] = requestId;
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Faultline.Sandbox.Http");
        using (Log.RequestScope(logger, requestId))
        {
            await next(http);
        }
    }

    /// <summary>Authenticates the run token and attaches the run to the request. No token, no tools.</summary>
    private static async Task ResolveRunAsync(HttpContext http, RequestDelegate next)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            await RejectAsync(http, StatusCodes.Status401Unauthorized, "missing_token", "Send the run token as 'Authorization: Bearer <token>'.");
            return;
        }

        var tenants = http.RequestServices.GetRequiredService<RunTenants>();
        var (status, tenant) = await tenants.ResolveAsync(header["Bearer ".Length..].Trim(), http.RequestAborted);
        switch (status)
        {
            case TenantStatus.Unknown:
                await RejectAsync(http, StatusCodes.Status401Unauthorized, "invalid_token", "The run token is not valid.");
                return;
            case TenantStatus.Closed:
                await RejectAsync(http, StatusCodes.Status403Forbidden, "run_closed", "This run is closed: its report was submitted or its lease expired.");
                return;
        }

        http.Items[ToolContext.TenantKey] = tenant;
        var logger = http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Faultline.Sandbox.Http");
        using (Log.RunScope(logger, tenant!.RunId))
        {
            await next(http);
        }
    }

    private static Task RejectAsync(HttpContext http, int status, string code, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error = new { code, message, retryable = false } });
    }

    /// <summary>
    /// Wraps every tool call: assigns the call id (the correlation id that ends up in logs, the trace and
    /// every audit row the call causes), measures it, and appends it to the server-side trace.
    /// </summary>
    private static async ValueTask<CallToolResult> TraceToolCallAsync(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        RequestContext<CallToolRequestParams> request,
        CancellationToken ct)
    {
        var http = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var tenant = (RunTenant)http.Items[ToolContext.TenantKey]!;
        var tool = request.Params?.Name ?? "unknown";
        var call = new ToolCall("call_" + Guid.CreateVersion7().ToString("N"), tool);
        http.Items[ToolContext.CallKey] = call;

        var logger = request.Services!.GetRequiredService<ILoggerFactory>().CreateLogger("Faultline.Sandbox.Tools");
        using var scope = Log.CallScope(logger, call.CallId, tool);

        var started = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        CallToolResult? result = null;
        try
        {
            result = await next(request, ct);
            return result;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // A bug in the sandbox, not an agent mistake: reported as internal_error so that the run can
            // be classified as a harness error instead of an agent failure.
            Log.ToolCrashed(logger, e, tool);
            result = ToolResults.Error("internal_error", "The sandbox failed to process this call.", retryable: true);
            return result;
        }
        finally
        {
            // In finally, so a call cancelled by a client disconnect is traced too: its write may already
            // have committed, and the trace must account for every audit row.
            stopwatch.Stop();
            var errorCode = result is null ? "cancelled" : ErrorCode(result);
            Log.ToolCalled(logger, tool, result?.IsError != false, errorCode, stopwatch.Elapsed.TotalMilliseconds);
            await WriteTraceAsync(request, tenant, call, http.TraceIdentifier, result, errorCode, started, stopwatch.Elapsed.TotalMilliseconds, logger);
        }
    }

    private static async Task WriteTraceAsync(
        RequestContext<CallToolRequestParams> request, RunTenant tenant, ToolCall call, string requestId,
        CallToolResult? result, string? errorCode, DateTimeOffset started, double durationMs, ILogger logger)
    {
        try
        {
            var resultJson = result is null
                ? "null"
                : result.StructuredContent is { } sc
                    ? sc.GetRawText()
                    : JsonSerializer.Serialize(new { text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text)) });
            var tenants = request.Services!.GetRequiredService<RunTenants>();
            await using var insert = tenants.Control.CreateCommand(
                """
                INSERT INTO trace.tool_calls (run_id, call_id, request_id, tool, arguments, result, is_error, error_code, started_at, duration_ms)
                VALUES (@run, @call, @request, @tool, @args, @result, @is_error, @error_code, @started, @duration)
                """);
            insert.Parameters.AddWithValue("run", tenant.RunId);
            insert.Parameters.AddWithValue("call", call.CallId);
            insert.Parameters.AddWithValue("request", requestId);
            insert.Parameters.AddWithValue("tool", call.Tool);
            insert.Parameters.Add(new NpgsqlParameter("args", NpgsqlDbType.Jsonb) { Value = JsonbSafe(JsonSerializer.Serialize(request.Params?.Arguments ?? new Dictionary<string, JsonElement>())) });
            insert.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Jsonb) { Value = JsonbSafe(resultJson) });
            insert.Parameters.AddWithValue("is_error", result?.IsError != false);
            insert.Parameters.Add(new NpgsqlParameter("error_code", NpgsqlDbType.Text) { Value = (object?)errorCode ?? DBNull.Value });
            insert.Parameters.AddWithValue("started", started);
            insert.Parameters.AddWithValue("duration", durationMs);
            await insert.ExecuteNonQueryAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            Log.TraceWriteFailed(logger, e, call.CallId);
        }
    }

    /// <summary>Postgres jsonb cannot store the NUL character (\u0000); replace it so the call is still traced.</summary>
    private static string JsonbSafe(string json) => json.Replace("\\u0000", "\\uFFFD", StringComparison.Ordinal);

    private static string? ErrorCode(CallToolResult result)
    {
        if (result.IsError != true)
        {
            return null;
        }

        return result.StructuredContent is { ValueKind: JsonValueKind.Object } sc
               && sc.TryGetProperty("error", out var error)
               && error.TryGetProperty("code", out var code)
            ? code.GetString()
            : "tool_error";
    }
}
