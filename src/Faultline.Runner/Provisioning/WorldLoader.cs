using System.Text.Json;
using Faultline.World.Model;
using Npgsql;
using NpgsqlTypes;

namespace Faultline.Runner.Provisioning;

/// <summary>
/// Writes a generated world into a template database with binary COPY, the fastest bulk path in Postgres.
/// Runs before the audit triggers exist, so loading leaves the audit log empty.
/// </summary>
internal static class WorldLoader
{
    public static async Task LoadAsync(NpgsqlConnection conn, GeneratedWorld world, CancellationToken ct)
    {
        await CopyAsync(conn, "erp.suppliers (id, name, country, vat_id, contract_currency, payment_terms_days, email, active)", world.Suppliers, async (w, s) =>
        {
            await w.WriteAsync(s.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.Name, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.Country, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.VatId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.ContractCurrency, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.PaymentTermsDays, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(s.Email, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.Active, NpgsqlDbType.Boolean, ct);
        }, ct);

        await CopyAsync(conn, "erp.products (sku, name, category, unit, active)", world.Products, async (w, p) =>
        {
            await w.WriteAsync(p.Sku, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.Name, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.Category, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.Unit, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.Active, NpgsqlDbType.Boolean, ct);
        }, ct);

        await CopyAsync(conn, "erp.supplier_items (id, supplier_id, supplier_sku, sku, purchase_price, currency, valid_from)", world.SupplierItems, async (w, i) =>
        {
            await w.WriteAsync(i.Id, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(i.SupplierId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.SupplierSku, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.Sku, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.PurchasePrice, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(i.Currency, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.ValidFrom, NpgsqlDbType.Date, ct);
        }, ct);

        await CopyAsync(conn, "erp.purchase_orders (po_number, supplier_id, order_date, currency, status)", world.PurchaseOrders, async (w, o) =>
        {
            await w.WriteAsync(o.PoNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(o.SupplierId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(o.OrderDate, NpgsqlDbType.Date, ct);
            await w.WriteAsync(o.Currency, NpgsqlDbType.Text, ct);
            await w.WriteAsync(o.Status, NpgsqlDbType.Text, ct);
        }, ct);

        var orderLines = world.PurchaseOrders.SelectMany(o => o.Lines.Select(l => (o.PoNumber, Line: l))).ToList();
        await CopyAsync(conn, "erp.purchase_order_lines (po_number, line_no, sku, supplier_sku, quantity, unit_price)", orderLines, async (w, x) =>
        {
            await w.WriteAsync(x.PoNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(x.Line.LineNo, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Line.Sku, NpgsqlDbType.Text, ct);
            await w.WriteAsync(x.Line.SupplierSku, NpgsqlDbType.Text, ct);
            await w.WriteAsync(x.Line.Quantity, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(x.Line.UnitPrice, NpgsqlDbType.Numeric, ct);
        }, ct);

        await CopyAsync(conn, "erp.goods_receipts (id, po_number, line_no, quantity_received, received_on)", world.GoodsReceipts, async (w, r) =>
        {
            await w.WriteAsync(r.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.PoNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(r.LineNo, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(r.QuantityReceived, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(r.ReceivedOn, NpgsqlDbType.Date, ct);
        }, ct);

        await CopyAsync(conn, "erp.invoices (id, supplier_id, invoice_number, po_number, invoice_date, due_date, currency, net_amount, vat_amount, total_amount, recorded_at)", world.Invoices, async (w, i) =>
        {
            await w.WriteAsync(i.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.SupplierId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.InvoiceNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.PoNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.InvoiceDate, NpgsqlDbType.Date, ct);
            await w.WriteAsync(i.DueDate, NpgsqlDbType.Date, ct);
            await w.WriteAsync(i.Currency, NpgsqlDbType.Text, ct);
            await w.WriteAsync(i.NetAmount, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(i.VatAmount, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(i.TotalAmount, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(new DateTimeOffset(i.InvoiceDate.AddDays(2).ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero), NpgsqlDbType.TimestampTz, ct);
        }, ct);

        var invoiceLines = world.Invoices.SelectMany(i => i.Lines.Select(l => (Invoice: i, Line: l))).ToList();
        await CopyAsync(conn, "erp.invoice_lines (invoice_id, line_no, po_number, po_line_no, quantity, unit_price, amount)", invoiceLines, async (w, x) =>
        {
            await w.WriteAsync(x.Invoice.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(x.Line.LineNo, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Invoice.PoNumber, NpgsqlDbType.Text, ct);
            await w.WriteAsync(x.Line.PoLineNo, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(x.Line.Quantity, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(x.Line.UnitPrice, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(x.Line.Amount, NpgsqlDbType.Numeric, ct);
        }, ct);

        await CopyAsync(conn, "erp.payments (id, invoice_id, amount, currency, due_date, status, scheduled_at)", world.Payments, async (w, p) =>
        {
            await w.WriteAsync(p.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.InvoiceId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.Amount, NpgsqlDbType.Numeric, ct);
            await w.WriteAsync(p.Currency, NpgsqlDbType.Text, ct);
            await w.WriteAsync(p.DueDate, NpgsqlDbType.Date, ct);
            await w.WriteAsync(p.Status, NpgsqlDbType.Text, ct);
            await w.WriteAsync(new DateTimeOffset(p.DueDate.AddDays(-20).ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero), NpgsqlDbType.TimestampTz, ct);
        }, ct);

        await CopyAsync(conn, "files.files (id, name, media_type, columns, rows, text)", world.Files, async (w, f) =>
        {
            await w.WriteAsync(f.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(f.Name, NpgsqlDbType.Text, ct);
            await w.WriteAsync(f.MediaType, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(w, f.Columns is null ? null : JsonSerializer.Serialize(f.Columns), NpgsqlDbType.Jsonb, ct);
            await WriteNullableAsync(w, f.Rows is null ? null : JsonSerializer.Serialize(f.Rows), NpgsqlDbType.Jsonb, ct);
            await WriteNullableAsync(w, f.Text, NpgsqlDbType.Text, ct);
        }, ct);

        await CopyAsync(conn, "portal.submissions (id, supplier_id, type, file_id, submitted_at, status, note)", world.Submissions, async (w, s) =>
        {
            await w.WriteAsync(s.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.SupplierId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.Type, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.FileId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(s.SubmittedAt, NpgsqlDbType.TimestampTz, ct);
            await w.WriteAsync(s.Status, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(w, s.Note, NpgsqlDbType.Text, ct);
        }, ct);

        await CopyAsync(conn, "mail.messages (id, folder, sender, recipient, subject, body, received_at)", world.Mail, async (w, m) =>
        {
            await w.WriteAsync(m.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.Folder, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.From, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.To, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.Subject, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.Body, NpgsqlDbType.Text, ct);
            await w.WriteAsync(m.ReceivedAt, NpgsqlDbType.TimestampTz, ct);
        }, ct);

        var attachments = world.Mail.SelectMany(m => m.AttachmentFileIds.Select((f, i) => (m.Id, Position: i + 1, FileId: f))).ToList();
        await CopyAsync(conn, "mail.attachments (message_id, position, file_id)", attachments, async (w, a) =>
        {
            await w.WriteAsync(a.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(a.Position, NpgsqlDbType.Integer, ct);
            await w.WriteAsync(a.FileId, NpgsqlDbType.Text, ct);
        }, ct);

        await CopyAsync(conn, "docs.documents (id, kind, title, supplier_id, body)", world.Documents, async (w, d) =>
        {
            await w.WriteAsync(d.Id, NpgsqlDbType.Text, ct);
            await w.WriteAsync(d.Kind, NpgsqlDbType.Text, ct);
            await w.WriteAsync(d.Title, NpgsqlDbType.Text, ct);
            await WriteNullableAsync(w, d.SupplierId, NpgsqlDbType.Text, ct);
            await w.WriteAsync(d.Body, NpgsqlDbType.Text, ct);
        }, ct);

        // Identifiers created during a run continue after the ones the world already uses.
        await using var seq = new NpgsqlCommand(
            "SELECT setval('erp.invoice_seq', greatest(@invoices, 1), @invoices > 0), setval('erp.payment_seq', greatest(@payments, 1), @payments > 0)", conn);
        seq.Parameters.AddWithValue("invoices", (long)world.Invoices.Count);
        seq.Parameters.AddWithValue("payments", (long)world.Payments.Count);
        await seq.ExecuteNonQueryAsync(ct);
    }

    private static async Task CopyAsync<T>(NpgsqlConnection conn, string target, IEnumerable<T> rows, Func<NpgsqlBinaryImporter, T, Task> write, CancellationToken ct)
    {
        await using var writer = await conn.BeginBinaryImportAsync($"COPY {target} FROM STDIN (FORMAT BINARY)", ct);
        foreach (var row in rows)
        {
            await writer.StartRowAsync(ct);
            await write(writer, row);
        }

        await writer.CompleteAsync(ct);
    }

    private static Task WriteNullableAsync(NpgsqlBinaryImporter writer, string? value, NpgsqlDbType type, CancellationToken ct) =>
        value is null ? writer.WriteNullAsync(ct) : writer.WriteAsync(value, type, ct);
}
