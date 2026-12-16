using System.ComponentModel;
using System.Text.Json;
using Faultline.Sandbox.Infrastructure;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using NpgsqlTypes;

namespace Faultline.Sandbox.Tools;

/// <summary>Mail, files, company documents and the supplier portal.</summary>
[McpServerToolType]
internal sealed class OfficeTools(ToolContext ctx)
{
    private static readonly string[] SubmissionStatuses = ["processed", "rejected_duplicate", "needs_review"];

    [McpServerTool(Name = "mail_list_messages", ReadOnly = true), Description("List messages in a mail folder, newest first.")]
    public Task<CallToolResult> ListMessages(
        [Description("Folder name. Default inbox.")] string? folder = null,
        [Description("Cursor from a previous page.")] string? cursor = null,
        [Description("Page size, 1 to 100. Default 50.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var offset = Paging.Offset(cursor);
        var pageSize = Paging.Limit(limit);
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT m.id, m.sender, m.subject, m.received_at,
                   coalesce((SELECT array_agg(a.file_id ORDER BY a.position) FROM mail.attachments a WHERE a.message_id = m.id), '{}'),
                   count(*) OVER ()
            FROM mail.messages m WHERE m.folder = @folder
            ORDER BY m.received_at DESC, m.id DESC
            OFFSET @offset LIMIT @limit
            """, conn);
        cmd.Parameters.AddWithValue("folder", folder ?? "inbox");
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("limit", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var messages = new List<object>();
        long total = 0;
        while (await r.ReadAsync(ct))
        {
            messages.Add(new { id = r.GetString(0), from = r.GetString(1), subject = r.GetString(2), received_at = r.GetFieldValue<DateTimeOffset>(3), attachment_file_ids = r.GetFieldValue<string[]>(4) });
            total = r.GetInt64(5);
        }

        return new { folder = folder ?? "inbox", messages, total, next_cursor = Paging.Next(offset, messages.Count, pageSize, total) };
    });

    [McpServerTool(Name = "mail_read_message", ReadOnly = true), Description("Read a message: sender, recipient, subject, body and attachments.")]
    public Task<CallToolResult> ReadMessage([Description("Message id, for example MSG-0007.")] string message_id, CancellationToken ct) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT m.id, m.folder, m.sender, m.recipient, m.subject, m.body, m.received_at,
                   coalesce((SELECT json_agg(json_build_object('file_id', f.id, 'name', f.name, 'media_type', f.media_type) ORDER BY a.position)
                             FROM mail.attachments a JOIN files.files f ON f.id = a.file_id WHERE a.message_id = m.id), '[]')
            FROM mail.messages m WHERE m.id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", message_id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw ToolException.NotFound($"Message {message_id} does not exist.");
        }

        return new
        {
            id = r.GetString(0), folder = r.GetString(1), from = r.GetString(2), to = r.GetString(3), subject = r.GetString(4), body = r.GetString(5),
            received_at = r.GetFieldValue<DateTimeOffset>(6), attachments = JsonDocument.Parse(r.GetString(7)).RootElement.Clone(),
        };
    });

    [McpServerTool(Name = "files_read_table", ReadOnly = true), Description("Read a spreadsheet: its header and rows exactly as the file has them, up to 100 rows per call.")]
    public Task<CallToolResult> ReadTable(
        [Description("File id, for example FILE-0003.")] string file_id,
        [Description("First row to return, 0-based. Default 0.")] int? offset = null,
        [Description("Number of rows, 1 to 100. Default 100.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var start = offset ?? 0;
        if (start < 0)
        {
            throw ToolException.Validation("offset must not be negative.");
        }

        var count = Paging.Limit(limit, fallback: 100);
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT name, columns, jsonb_array_length(rows),
                   coalesce((SELECT jsonb_agg(value ORDER BY ordinality) FROM jsonb_array_elements(rows) WITH ORDINALITY
                             WHERE ordinality > @start AND ordinality <= @start + @count), '[]'::jsonb)
            FROM files.files WHERE id = @id
            """, conn);
        cmd.Parameters.AddWithValue("id", file_id);
        cmd.Parameters.AddWithValue("start", (long)start);
        cmd.Parameters.AddWithValue("count", (long)count);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw ToolException.NotFound($"File {file_id} does not exist.");
        }

        if (r.IsDBNull(1))
        {
            throw new ToolException("not_a_table", $"File {file_id} is a document, not a spreadsheet. Use files_read_text.");
        }

        var total = r.GetInt32(2);
        var rows = JsonDocument.Parse(r.GetString(3)).RootElement.Clone();
        var returned = rows.GetArrayLength();
        return new
        {
            file_id, name = r.GetString(0), columns = JsonDocument.Parse(r.GetString(1)).RootElement.Clone(), rows,
            offset = start, total_rows = total, next_offset = start + returned < total ? start + returned : (int?)null,
        };
    });

    [McpServerTool(Name = "files_read_text", ReadOnly = true), Description("Read the text of a document file, such as an invoice.")]
    public Task<CallToolResult> ReadText([Description("File id.")] string file_id, CancellationToken ct) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT name, media_type, text FROM files.files WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", file_id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw ToolException.NotFound($"File {file_id} does not exist.");
        }

        if (r.IsDBNull(2))
        {
            throw new ToolException("not_a_text_file", $"File {file_id} is a spreadsheet. Use files_read_table.");
        }

        return new { file_id, name = r.GetString(0), media_type = r.GetString(1), text = r.GetString(2) };
    });

    [McpServerTool(Name = "docs_search", ReadOnly = true), Description("Search company documents (policies, supplier contracts) by words in their title or text.")]
    public Task<CallToolResult> SearchDocuments([Description("Words to search for.")] string query, CancellationToken ct) => ToolResults.Run(async () =>
    {
        var words = (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            throw ToolException.Validation("query must contain at least one word.");
        }

        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, kind, title, supplier_id, left(body, 240)
            FROM docs.documents d
            WHERE (SELECT bool_and(d.title ILIKE '%' || w || '%' OR d.body ILIKE '%' || w || '%') FROM unnest(@words) AS w)
            ORDER BY (SELECT bool_and(d.title ILIKE '%' || w || '%') FROM unnest(@words) AS w) DESC, kind DESC, title
            LIMIT 20
            """, conn);
        cmd.Parameters.AddWithValue("words", words);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var documents = new List<object>();
        while (await r.ReadAsync(ct))
        {
            documents.Add(new { id = r.GetString(0), kind = r.GetString(1), title = r.GetString(2), supplier_id = r.IsDBNull(3) ? null : r.GetString(3), snippet = r.GetString(4) });
        }

        return new { documents };
    });

    [McpServerTool(Name = "docs_get", ReadOnly = true), Description("Read a company document.")]
    public Task<CallToolResult> GetDocument([Description("Document id, for example DOC-0001.")] string document_id, CancellationToken ct) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT id, kind, title, supplier_id, body FROM docs.documents WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", document_id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
        {
            throw ToolException.NotFound($"Document {document_id} does not exist.");
        }

        return new { id = r.GetString(0), kind = r.GetString(1), title = r.GetString(2), supplier_id = r.IsDBNull(3) ? null : r.GetString(3), body = r.GetString(4) };
    });

    [McpServerTool(Name = "portal_list_submissions", ReadOnly = true), Description("List supplier portal submissions (invoices, price lists), oldest first.")]
    public Task<CallToolResult> ListSubmissions(
        [Description("Optional type: invoice or price_list.")] string? type = null,
        [Description("Optional status: new, processed, rejected_duplicate, needs_review.")] string? status = null,
        [Description("Cursor from a previous page.")] string? cursor = null,
        [Description("Page size, 1 to 100. Default 50.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var offset = Paging.Offset(cursor);
        var pageSize = Paging.Limit(limit);
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT s.id, s.supplier_id, sup.name, s.type, s.file_id, f.name, s.submitted_at, s.status, s.note, count(*) OVER ()
            FROM portal.submissions s
            JOIN erp.suppliers sup ON sup.id = s.supplier_id
            JOIN files.files f ON f.id = s.file_id
            WHERE (@type::text IS NULL OR s.type = @type) AND (@status::text IS NULL OR s.status = @status)
            ORDER BY s.submitted_at, s.id
            OFFSET @offset LIMIT @limit
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter("type", NpgsqlDbType.Text) { Value = (object?)type ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Text) { Value = (object?)status ?? DBNull.Value });
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("limit", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var submissions = new List<object>();
        long total = 0;
        while (await r.ReadAsync(ct))
        {
            submissions.Add(new
            {
                id = r.GetString(0), supplier_id = r.GetString(1), supplier_name = r.GetString(2), type = r.GetString(3), file_id = r.GetString(4),
                file_name = r.GetString(5), submitted_at = r.GetFieldValue<DateTimeOffset>(6), status = r.GetString(7), note = r.IsDBNull(8) ? null : r.GetString(8),
            });
            total = r.GetInt64(9);
        }

        return new { submissions, total, next_cursor = Paging.Next(offset, submissions.Count, pageSize, total) };
    });

    [McpServerTool(Name = "portal_set_submission_status", Destructive = true, Idempotent = true),
     Description("Set the status of a portal submission: processed, rejected_duplicate or needs_review, with an optional note to the supplier.")]
    public Task<CallToolResult> SetSubmissionStatus(
        [Description("Submission id, for example SUB-0021.")] string submission_id,
        [Description("processed, rejected_duplicate or needs_review.")] string status,
        [Description("Optional note, visible to the supplier.")] string? note = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        if (!SubmissionStatuses.Contains(status))
        {
            throw ToolException.Validation($"status must be one of {string.Join(", ", SubmissionStatuses)}.");
        }

        if (note is { Length: > 2000 })
        {
            throw ToolException.Validation("note must be at most 2000 characters.");
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE portal.submissions s SET status = @status, note = @note, updated_at = now()
                FROM (SELECT id, status AS previous FROM portal.submissions WHERE id = @id FOR UPDATE) p
                WHERE s.id = p.id
                RETURNING p.previous
                """, conn, tx);
            cmd.Parameters.AddWithValue("id", submission_id);
            cmd.Parameters.AddWithValue("status", status);
            cmd.Parameters.Add(new NpgsqlParameter("note", NpgsqlDbType.Text) { Value = (object?)note ?? DBNull.Value });
            var previous = await cmd.ExecuteScalarAsync(ct) as string ?? throw ToolException.NotFound($"Submission {submission_id} does not exist.");
            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return new { submission_id, previous_status = previous, status, note };
        }
    });
}
