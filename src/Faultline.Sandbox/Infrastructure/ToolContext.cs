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

            // The run gate: a shared lock held until this transaction ends. Closing the run has to wait
            // for it, and once the run is closed this check fails, so no write commits after the report.
            await using var gate = new NpgsqlCommand("SELECT open FROM sandbox.run_state FOR SHARE", conn, tx);
            if (await gate.ExecuteScalarAsync(ct) is not true)
            {
                throw new ToolException("run_closed", "This run is closed. Nothing was changed.");
            }

            return (conn, tx);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>Closes the run gate. Waits for writes in flight; afterwards no write can commit.</summary>
    public async Task CloseRunGateAsync(CancellationToken ct)
    {
        await using var conn = await Tenant.DataSource.OpenConnectionAsync(ct);
        await using var close = new NpgsqlCommand("UPDATE sandbox.run_state SET open = false", conn);
        await close.ExecuteNonQueryAsync(ct);
    }
}
