using System.Data;
using Npgsql;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>The current tool call: its run and its correlation id (the call id).</summary>
public sealed record ToolCall(string CallId, string Tool);

/// <summary>
/// Gives tools access to the current run's database. Resolved per request from what the run-token
/// middleware and the call filter put on the HTTP context.
/// </summary>
public sealed class ToolContext(IHttpContextAccessor accessor)
{
    public const string TenantKey = "faultline.tenant";
    public const string CallKey = "faultline.call";

    private HttpContext Http => accessor.HttpContext ?? throw new InvalidOperationException("No HTTP context for this tool call.");

    public RunTenant Tenant => Http.Items[TenantKey] as RunTenant ?? throw new InvalidOperationException("The request has no run.");

    public ToolCall Call => Http.Items[CallKey] as ToolCall ?? throw new InvalidOperationException("The request has no tool call.");

    /// <summary>A read-only connection for queries that do not need a transaction.</summary>
    public ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct) => Tenant.DataSource.OpenConnectionAsync(ct);

    /// <summary>
    /// Opens a write transaction tagged with the call id. The audit trigger copies the tag into every
    /// audit row, which links each business change to the exact tool call that made it.
    /// </summary>
    public async Task<(NpgsqlConnection Connection, NpgsqlTransaction Transaction)> BeginWriteAsync(CancellationToken ct)
    {
        var conn = await Tenant.DataSource.OpenConnectionAsync(ct);
        try
        {
            var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using var tag = new NpgsqlCommand("SELECT set_config('faultline.correlation_id', @id, true)", conn, tx);
            tag.Parameters.AddWithValue("id", Call.CallId);
            await tag.ExecuteNonQueryAsync(ct);
            return (conn, tx);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }
}
