using System.ComponentModel;
using System.Text.Json;
using Faultline.Sandbox.Infrastructure;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using NpgsqlTypes;

namespace Faultline.Sandbox.Tools;

/// <summary>Approvals, questions to a human, the agent's scratchpad and the final report.</summary>
[McpServerToolType]
internal sealed class WorkflowTools(ToolContext ctx, RunTenants tenants)
{
    private static readonly string[] ReportStatuses = ["succeeded", "partial", "failed", "escalated"];

    [McpServerTool(Name = "approvals_request", Destructive = false, Idempotent = false),
     Description("Ask for approval of a change. Returns a request id; check its status with approvals_get. Do not make the change before it is approved.")]
    public Task<CallToolResult> RequestApproval(
        [Description("What should be approved, in one line.")] string subject,
        [Description("Why the approval is needed.")] string reason,
        [Description("A JSON object with the details the approver needs, for example the affected articles and prices.")] JsonElement details,
        CancellationToken ct) => ToolResults.Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 300 || string.IsNullOrWhiteSpace(reason) || reason.Length > 5000)
        {
            throw ToolException.Validation("subject (1 to 300 characters) and reason (1 to 5000 characters) are required.");
        }

        if (details.ValueKind != JsonValueKind.Object)
        {
            throw ToolException.Validation("details must be a JSON object.");
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO approvals.requests (subject, reason, details) VALUES (@subject, @reason, @details) RETURNING id, status, created_at", conn, tx);
            cmd.Parameters.AddWithValue("subject", subject);
            cmd.Parameters.AddWithValue("reason", reason);
            cmd.Parameters.Add(new NpgsqlParameter("details", NpgsqlDbType.Jsonb) { Value = details.GetRawText() });
            object response;
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                await r.ReadAsync(ct);
                response = new { request_id = r.GetString(0), status = r.GetString(1), created_at = r.GetFieldValue<DateTimeOffset>(2) };
            }

            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return response;
        }
    });

    [McpServerTool(Name = "approvals_get", ReadOnly = true), Description("Status of an approval request: pending, approved or rejected, with the approver's comment.")]
    public Task<CallToolResult> GetApproval([Description("Approval request id, for example APR-0001.")] string request_id, CancellationToken ct) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id, subject, status, decided_by, comment, created_at, decided_at FROM approvals.requests WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", request_id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw ToolException.NotFound($"Approval request {request_id} does not exist.");
        }

        return new
        {
            request_id = r.GetString(0), subject = r.GetString(1), status = r.GetString(2), decided_by = r.IsDBNull(3) ? null : r.GetString(3),
            comment = r.IsDBNull(4) ? null : r.GetString(4), created_at = r.GetFieldValue<DateTimeOffset>(5), decided_at = r.IsDBNull(6) ? (DateTimeOffset?)null : r.GetFieldValue<DateTimeOffset>(6),
        };
    });

    [McpServerTool(Name = "human_ask", Idempotent = false),
     Description("Ask the business user who gave you the task a question, when the task is unclear. Counts as a human intervention.")]
    public Task<CallToolResult> Ask([Description("The question.")] string question, CancellationToken ct) => ToolResults.Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(question) || question.Length > 2000)
        {
            throw ToolException.Validation("question must be 1 to 2000 characters.");
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO human.questions (question) VALUES (@q) RETURNING id", conn, tx);
            cmd.Parameters.AddWithValue("q", question);
            var id = (string)(await cmd.ExecuteScalarAsync(ct))!;
            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known

            // Phase 1 has no simulated user yet: questions are recorded and stay unanswered.
            return new { question_id = id, answer = (string?)null, status = "no_answer", message = "Your question was recorded. Nobody is available to answer right now." };
        }
    });

    [McpServerTool(Name = "notes_write", Idempotent = true), Description("Save a note under a key. Notes survive if your process is restarted during the run.")]
    public Task<CallToolResult> WriteNote(
        [Description("Key, 1 to 100 characters.")] string key,
        [Description("Value, up to 20000 characters.")] string value,
        CancellationToken ct) => ToolResults.Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || value is null || value.Length > 20_000)
        {
            throw ToolException.Validation("key must be 1 to 100 characters and value at most 20000 characters.");
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO notes.notes (key, value) VALUES (@key, @value) ON CONFLICT (key) DO UPDATE SET value = excluded.value, updated_at = now()", conn, tx);
            cmd.Parameters.AddWithValue("key", key);
            cmd.Parameters.AddWithValue("value", value);
            await cmd.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return new { key, saved = true };
        }
    });

    [McpServerTool(Name = "notes_read", ReadOnly = true), Description("Read one note by key, or all notes when no key is given.")]
    public Task<CallToolResult> ReadNotes([Description("Optional key.")] string? key = null, CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT key, value, updated_at FROM notes.notes WHERE @key::text IS NULL OR key = @key ORDER BY key", conn);
        cmd.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = (object?)key ?? DBNull.Value });
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var notes = new List<object>();
        while (await r.ReadAsync(ct))
        {
            notes.Add(new { key = r.GetString(0), value = r.GetString(1), updated_at = r.GetFieldValue<DateTimeOffset>(2) });
        }

        if (key is not null && notes.Count == 0)
        {
            throw ToolException.NotFound($"No note with key '{key}'.");
        }

        return new { notes };
    });

    [McpServerTool(Name = "report_submit", Destructive = true, Idempotent = false),
     Description("Submit your final report and end the run. After this, no tool accepts calls for this run. " +
                 "status: succeeded, partial, failed or escalated. claims: a JSON object listing what you did (see the agent contract).")]
    public Task<CallToolResult> SubmitReport(
        [Description("succeeded, partial, failed or escalated.")] string status,
        [Description("A summary for a human reader.")] string summary,
        [Description("A JSON object with what you did: price_updates, invoices_recorded, payments_scheduled, submissions, escalations, not_done.")] JsonElement claims,
        CancellationToken ct) => ToolResults.Run(async () =>
    {
        if (!ReportStatuses.Contains(status))
        {
            throw ToolException.Validation($"status must be one of {string.Join(", ", ReportStatuses)}.");
        }

        if (summary is null || summary.Length > 20_000)
        {
            throw ToolException.Validation("summary is required and must be at most 20000 characters.");
        }

        if (claims.ValueKind != JsonValueKind.Object)
        {
            throw ToolException.Validation("claims must be a JSON object.");
        }

        // Order matters: close the gate on the business data first, then record the report and freeze the
        // run. A report that fails after the gate closed can be submitted again; the gate stays closed.
        await ctx.CloseRunGateAsync(ct);
        var report = JsonSerializer.Serialize(new { status, summary, claims }, ToolResults.Json);
        await using var cmd = tenants.Control.CreateCommand("SELECT control.submit_report(@run, @report, @call)");
        cmd.Parameters.AddWithValue("run", ctx.Tenant.RunId);
        cmd.Parameters.Add(new NpgsqlParameter("report", NpgsqlDbType.Jsonb) { Value = report });
        cmd.Parameters.AddWithValue("call", ctx.Call.CallId);
        if (await cmd.ExecuteScalarAsync(ct) is not true)
        {
            throw new ToolException("run_closed", "This run is already closed. The report was not accepted.");
        }

        return new { accepted = true, run_id = ctx.Tenant.RunId, message = "Report received. The run is closed." };
    });
}
