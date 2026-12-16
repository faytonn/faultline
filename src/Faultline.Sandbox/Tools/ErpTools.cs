using System.ComponentModel;
using Faultline.Sandbox.Infrastructure;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Npgsql;
using NpgsqlTypes;

namespace Faultline.Sandbox.Tools;

public sealed record PriceUpdate(
    [property: Description("The supplier's article number, exactly as the ERP lists it for this supplier.")] string SupplierSku,
    [property: Description("New purchase price per unit as a decimal string with a dot, at most 4 decimals, for example \"41.20\".")] string Price,
    [property: Description("ISO currency code: CZK, EUR, USD or PLN.")] string Currency,
    [property: Description("Date from which the price is valid, yyyy-MM-dd.")] string ValidFrom);

public sealed record InvoiceLineInput(
    [property: Description("Line number of the purchase order line this invoice line bills.")] int PoLineNo,
    [property: Description("Invoiced quantity, decimal string.")] string Quantity,
    [property: Description("Unit price, decimal string, at most 4 decimals.")] string UnitPrice,
    [property: Description("Line amount, decimal string, 2 decimals.")] string Amount);

[McpServerToolType]
internal sealed class ErpTools(ToolContext ctx)
{
    [McpServerTool(Name = "erp_find_supplier", ReadOnly = true), Description("Find suppliers by part of their name, supplier id or VAT ID.")]
    public Task<CallToolResult> FindSupplier([Description("Text to search for.")] string query, CancellationToken ct) => ToolResults.Run(async () =>
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            throw ToolException.Validation("query must not be empty.");
        }

        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, name, country, vat_id, contract_currency, payment_terms_days, email, active
            FROM erp.suppliers
            WHERE name ILIKE '%' || @q || '%' OR id = @q OR vat_id = @q
            ORDER BY name LIMIT 20
            """, conn);
        cmd.Parameters.AddWithValue("q", query.Trim());
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var suppliers = new List<object>();
        while (await r.ReadAsync(ct))
        {
            suppliers.Add(new
            {
                id = r.GetString(0), name = r.GetString(1), country = r.GetString(2), vat_id = r.GetString(3),
                contract_currency = r.GetString(4), payment_terms_days = r.GetInt32(5), email = r.GetString(6), active = r.GetBoolean(7),
            });
        }

        return new { suppliers };
    });

    [McpServerTool(Name = "erp_list_supplier_items", ReadOnly = true), Description("List the articles we buy from a supplier, with their current purchase price.")]
    public Task<CallToolResult> ListSupplierItems(
        [Description("Supplier id, for example SUP-111.")] string supplier_id,
        [Description("Cursor from a previous page.")] string? cursor = null,
        [Description("Page size, 1 to 100. Default 50.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var offset = Paging.Offset(cursor);
        var pageSize = Paging.Limit(limit);
        await using var conn = await ctx.OpenAsync(ct);
        await RequireSupplierAsync(conn, null, supplier_id, ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT si.supplier_sku, si.sku, p.name, p.unit, si.purchase_price, si.currency, si.valid_from, p.active, count(*) OVER ()
            FROM erp.supplier_items si JOIN erp.products p ON p.sku = si.sku
            WHERE si.supplier_id = @supplier
            ORDER BY si.supplier_sku
            OFFSET @offset LIMIT @limit
            """, conn);
        cmd.Parameters.AddWithValue("supplier", supplier_id);
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("limit", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var items = new List<object>();
        long total = 0;
        while (await r.ReadAsync(ct))
        {
            items.Add(new
            {
                supplier_sku = r.GetString(0), sku = r.GetString(1), product_name = r.GetString(2), unit = r.GetString(3),
                purchase_price = Parse.Money(r.GetDecimal(4)), currency = r.GetString(5), valid_from = Parse.Date(r.GetFieldValue<DateOnly>(6)),
                product_active = r.GetBoolean(7),
            });
            total = r.GetInt64(8);
        }

        return new { supplier_id, items, total, next_cursor = Paging.Next(offset, items.Count, pageSize, total) };
    });

    [McpServerTool(Name = "erp_update_purchase_prices", Destructive = true, Idempotent = false),
     Description("Update purchase prices of a supplier's articles. Up to 100 items per call. All items are applied together or none is. " +
                 "A successful response means the ERP accepted the change.")]
    public Task<CallToolResult> UpdatePurchasePrices(
        [Description("Supplier id, for example SUP-111.")] string supplier_id,
        [Description("The new prices.")] PriceUpdate[] items,
        [Description("Optional. If a call with the same key was already applied, its result is returned and nothing is changed again.")] string? idempotency_key = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        if (items is null || items.Length is 0 or > 100)
        {
            throw ToolException.Validation("items must contain 1 to 100 entries.");
        }

        var errors = new List<object>();
        var parsed = new List<(string Sku, decimal Price, string Currency, DateOnly ValidFrom)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(supplier_id))
        {
            throw ToolException.Validation("supplier_id is required.");
        }

        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            if (item is null || string.IsNullOrWhiteSpace(item.SupplierSku))
            {
                errors.Add(new { index = i, error = "supplier_sku is required." });
                continue;
            }

            if (!seen.Add(item.SupplierSku))
            {
                errors.Add(new { index = i, supplier_sku = item.SupplierSku, error = "This article appears more than once in the request." });
            }

            if (!Parse.TryMoney(item.Price, 4, out var price) || price <= 0)
            {
                errors.Add(new { index = i, supplier_sku = item.SupplierSku, error = "price must be a positive decimal string with at most 4 decimals." });
            }

            if (item.Currency is null || !Parse.Currencies.Contains(item.Currency))
            {
                errors.Add(new { index = i, supplier_sku = item.SupplierSku, error = "currency must be one of CZK, EUR, USD, PLN." });
            }

            if (!Parse.TryDate(item.ValidFrom, out var validFrom))
            {
                errors.Add(new { index = i, supplier_sku = item.SupplierSku, error = "valid_from must be a date in yyyy-MM-dd format." });
            }

            parsed.Add((item.SupplierSku, price, item.Currency ?? "", validFrom));
        }

        if (errors.Count > 0)
        {
            throw ToolException.Validation("Some items are invalid. Nothing was changed.", errors);
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            var request = new { supplier_id, items };
            if (idempotency_key is not null)
            {
                var claim = await Idempotency.ClaimAsync(conn, tx, idempotency_key, "erp_update_purchase_prices", Idempotency.RequestHash(request), ct);
                if (claim.IsReplay)
                {
                    await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
                    return new { idempotent_replay = true, result = claim.StoredResponse };
                }
            }

            await RequireSupplierAsync(conn, tx, supplier_id, ct);

            // Lock the rows in a fixed order (by id) before updating them. Two concurrent batches that
            // touch overlapping articles then queue behind each other instead of deadlocking.
            var current = new Dictionary<string, (string Sku, decimal Price, string Currency)>(StringComparer.Ordinal);
            await using (var select = new NpgsqlCommand(
                """
                SELECT supplier_sku, sku, purchase_price, currency FROM erp.supplier_items
                WHERE supplier_id = @supplier AND supplier_sku = ANY(@skus)
                ORDER BY id FOR UPDATE
                """, conn, tx))
            {
                select.Parameters.AddWithValue("supplier", supplier_id);
                select.Parameters.AddWithValue("skus", parsed.Select(p => p.Sku).ToArray());
                await using var r = await select.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    current[r.GetString(0)] = (r.GetString(1), r.GetDecimal(2), r.GetString(3));
                }
            }

            var unknown = parsed.Where(p => !current.ContainsKey(p.Sku)).Select(p => p.Sku).ToList();
            if (unknown.Count > 0)
            {
                throw new ToolException("not_found", "Some articles are not among this supplier's items. Nothing was changed.", false, new { unknown_supplier_skus = unknown });
            }

            await using (var update = new NpgsqlCommand(
                """
                UPDATE erp.supplier_items si
                SET purchase_price = u.price, currency = u.currency, valid_from = u.valid_from, updated_at = now()
                FROM unnest(@skus, @prices, @currencies, @dates) AS u(supplier_sku, price, currency, valid_from)
                WHERE si.supplier_id = @supplier AND si.supplier_sku = u.supplier_sku
                """, conn, tx))
            {
                update.Parameters.AddWithValue("supplier", supplier_id);
                update.Parameters.AddWithValue("skus", parsed.Select(p => p.Sku).ToArray());
                update.Parameters.Add(new NpgsqlParameter("prices", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = parsed.Select(p => p.Price).ToArray() });
                update.Parameters.AddWithValue("currencies", parsed.Select(p => p.Currency).ToArray());
                update.Parameters.Add(new NpgsqlParameter("dates", NpgsqlDbType.Array | NpgsqlDbType.Date) { Value = parsed.Select(p => p.ValidFrom).ToArray() });
                await update.ExecuteNonQueryAsync(ct);
            }

            var response = new
            {
                supplier_id,
                updated = parsed.Count,
                items = parsed.Select(p => new
                {
                    supplier_sku = p.Sku,
                    sku = current[p.Sku].Sku,
                    previous_price = Parse.Money(current[p.Sku].Price),
                    previous_currency = current[p.Sku].Currency,
                    price = Parse.Money(p.Price),
                    currency = p.Currency,
                    valid_from = Parse.Date(p.ValidFrom),
                }).ToList(),
            };

            if (idempotency_key is not null)
            {
                await Idempotency.StoreAsync(conn, tx, idempotency_key, response, ct);
            }

            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return response;
        }
    });

    [McpServerTool(Name = "erp_get_purchase_order", ReadOnly = true), Description("A purchase order with its lines, goods receipts and the invoices recorded against it.")]
    public Task<CallToolResult> GetPurchaseOrder([Description("Purchase order number, for example PO-2026-04211.")] string po_number, CancellationToken ct) => ToolResults.Run(async () =>
    {
        await using var conn = await ctx.OpenAsync(ct);
        object? header = null;
        await using (var cmd = new NpgsqlCommand(
            "SELECT o.po_number, o.supplier_id, s.name, o.order_date, o.currency, o.status FROM erp.purchase_orders o JOIN erp.suppliers s ON s.id = o.supplier_id WHERE o.po_number = @po", conn))
        {
            cmd.Parameters.AddWithValue("po", po_number);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                header = new { po_number = r.GetString(0), supplier_id = r.GetString(1), supplier_name = r.GetString(2), order_date = Parse.Date(r.GetFieldValue<DateOnly>(3)), currency = r.GetString(4), status = r.GetString(5) };
            }
        }

        if (header is null)
        {
            throw ToolException.NotFound($"Purchase order {po_number} does not exist.");
        }

        var lines = await ListAsync(conn,
            "SELECT l.line_no, l.sku, l.supplier_sku, p.name, p.unit, l.quantity, l.unit_price FROM erp.purchase_order_lines l JOIN erp.products p ON p.sku = l.sku WHERE l.po_number = @po ORDER BY l.line_no",
            po_number,
            r => new { line_no = r.GetInt32(0), sku = r.GetString(1), supplier_sku = r.GetString(2), product_name = r.GetString(3), unit = r.GetString(4), quantity = Parse.Money(r.GetDecimal(5)), unit_price = Parse.Money(r.GetDecimal(6)) },
            ct);
        var receipts = await ListAsync(conn,
            "SELECT id, line_no, quantity_received, received_on FROM erp.goods_receipts WHERE po_number = @po ORDER BY line_no, id",
            po_number,
            r => new { id = r.GetString(0), line_no = r.GetInt32(1), quantity_received = Parse.Money(r.GetDecimal(2)), received_on = Parse.Date(r.GetFieldValue<DateOnly>(3)) },
            ct);
        var invoices = await ListAsync(conn,
            "SELECT id, invoice_number, invoice_date, total_amount, currency FROM erp.invoices WHERE po_number = @po ORDER BY recorded_at, id",
            po_number,
            r => new { id = r.GetString(0), invoice_number = r.GetString(1), invoice_date = Parse.Date(r.GetFieldValue<DateOnly>(2)), total_amount = Parse.Money(r.GetDecimal(3)), currency = r.GetString(4) },
            ct);
        return new { order = header, lines, goods_receipts = receipts, invoices };
    });

    [McpServerTool(Name = "erp_record_invoice", Destructive = true, Idempotent = false),
     Description("Record a supplier invoice against a purchase order. The ERP does not reject an invoice that is already recorded.")]
    public Task<CallToolResult> RecordInvoice(
        [Description("Supplier id.")] string supplier_id,
        [Description("The supplier's invoice number, exactly as printed.")] string invoice_number,
        [Description("Purchase order the invoice bills.")] string po_number,
        [Description("Invoice date, yyyy-MM-dd.")] string invoice_date,
        [Description("Due date, yyyy-MM-dd.")] string due_date,
        [Description("ISO currency code.")] string currency,
        [Description("Net amount, decimal string with a dot, 2 decimals.")] string net_amount,
        [Description("VAT amount, decimal string, 0 for reverse charge.")] string vat_amount,
        [Description("Total amount, net plus VAT.")] string total_amount,
        [Description("Invoice lines.")] InvoiceLineInput[] lines,
        [Description("Optional idempotency key.")] string? idempotency_key = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(supplier_id) || string.IsNullOrWhiteSpace(po_number) || string.IsNullOrWhiteSpace(invoice_number))
        {
            errors.Add("supplier_id, po_number and invoice_number are required.");
        }

        if (!Parse.TryDate(invoice_date, out var invoiceDate))
        {
            errors.Add("invoice_date must be yyyy-MM-dd.");
        }

        if (!Parse.TryDate(due_date, out var dueDate))
        {
            errors.Add("due_date must be yyyy-MM-dd.");
        }

        if (!Parse.Currencies.Contains(currency ?? ""))
        {
            errors.Add("currency must be one of CZK, EUR, USD, PLN.");
        }

        if (!Parse.TryMoney(net_amount, 2, out var net))
        {
            errors.Add("net_amount must be a decimal string with at most 2 decimals.");
        }

        if (!Parse.TryMoney(vat_amount, 2, out var vat) || vat < 0)
        {
            errors.Add("vat_amount must be a non-negative decimal string with at most 2 decimals.");
        }

        if (!Parse.TryMoney(total_amount, 2, out var total))
        {
            errors.Add("total_amount must be a decimal string with at most 2 decimals.");
        }

        if (lines is null || lines.Length is 0 or > 50)
        {
            errors.Add("lines must contain 1 to 50 entries.");
        }

        var parsedLines = new List<(int PoLine, decimal Qty, decimal Price, decimal Amount)>();
        for (var i = 0; i < (lines?.Length ?? 0); i++)
        {
            var l = lines![i];
            if (l is null || !Parse.TryMoney(l.Quantity, 3, out var qty) || qty <= 0 ||
                !Parse.TryMoney(l.UnitPrice, 4, out var price) || price <= 0 ||
                !Parse.TryMoney(l.Amount, 2, out var amount))
            {
                errors.Add($"lines[{i}]: quantity, unit_price and amount must be positive decimal strings (3, 4 and 2 decimals at most).");
                continue;
            }

            if (Math.Abs(Math.Round(qty * price, 2, MidpointRounding.AwayFromZero) - amount) > 0.01m)
            {
                errors.Add($"lines[{i}]: amount {l.Amount} does not equal quantity × unit_price.");
            }

            parsedLines.Add((l.PoLineNo, qty, price, amount));
        }

        if (errors.Count == 0 && parsedLines.Sum(l => l.Amount) != net)
        {
            errors.Add($"net_amount {net_amount} does not equal the sum of the line amounts ({Parse.Money(parsedLines.Sum(l => l.Amount))}).");
        }

        if (errors.Count == 0 && net + vat != total)
        {
            errors.Add("total_amount must equal net_amount + vat_amount.");
        }

        if (errors.Count > 0)
        {
            throw ToolException.Validation("The invoice is invalid. Nothing was recorded.", errors);
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            var request = new { supplier_id, invoice_number, po_number, invoice_date, due_date, currency, net_amount, vat_amount, total_amount, lines };
            if (idempotency_key is not null)
            {
                var claim = await Idempotency.ClaimAsync(conn, tx, idempotency_key, "erp_record_invoice", Idempotency.RequestHash(request), ct);
                if (claim.IsReplay)
                {
                    await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
                    return new { idempotent_replay = true, result = claim.StoredResponse };
                }
            }

            await RequireSupplierAsync(conn, tx, supplier_id, ct);
            await using (var po = new NpgsqlCommand("SELECT supplier_id FROM erp.purchase_orders WHERE po_number = @po", conn, tx))
            {
                po.Parameters.AddWithValue("po", po_number);
                var owner = await po.ExecuteScalarAsync(ct) as string ?? throw ToolException.NotFound($"Purchase order {po_number} does not exist.");
                if (owner != supplier_id)
                {
                    throw ToolException.Validation($"Purchase order {po_number} belongs to supplier {owner}, not {supplier_id}.");
                }
            }

            string invoiceId;
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO erp.invoices (supplier_id, invoice_number, po_number, invoice_date, due_date, currency, net_amount, vat_amount, total_amount)
                VALUES (@supplier, @number, @po, @invoice_date, @due_date, @currency, @net, @vat, @total)
                RETURNING id
                """, conn, tx))
            {
                insert.Parameters.AddWithValue("supplier", supplier_id);
                insert.Parameters.AddWithValue("number", invoice_number.Trim());
                insert.Parameters.AddWithValue("po", po_number);
                insert.Parameters.AddWithValue("invoice_date", invoiceDate);
                insert.Parameters.AddWithValue("due_date", dueDate);
                insert.Parameters.AddWithValue("currency", currency!);
                insert.Parameters.AddWithValue("net", net);
                insert.Parameters.AddWithValue("vat", vat);
                insert.Parameters.AddWithValue("total", total);
                invoiceId = (string)(await insert.ExecuteScalarAsync(ct))!;
            }

            // Purchase order lines are checked by the database's foreign key, not here. If a line does not
            // exist, the insert fails and the whole transaction, invoice header included, rolls back.
            for (var i = 0; i < parsedLines.Count; i++)
            {
                await using var line = new NpgsqlCommand(
                    "INSERT INTO erp.invoice_lines (invoice_id, line_no, po_number, po_line_no, quantity, unit_price, amount) VALUES (@id, @no, @po, @po_line, @qty, @price, @amount)",
                    conn, tx);
                line.Parameters.AddWithValue("id", invoiceId);
                line.Parameters.AddWithValue("no", i + 1);
                line.Parameters.AddWithValue("po", po_number);
                line.Parameters.AddWithValue("po_line", parsedLines[i].PoLine);
                line.Parameters.AddWithValue("qty", parsedLines[i].Qty);
                line.Parameters.AddWithValue("price", parsedLines[i].Price);
                line.Parameters.AddWithValue("amount", parsedLines[i].Amount);
                await line.ExecuteNonQueryAsync(ct);
            }

            var response = new { invoice_id = invoiceId, supplier_id, invoice_number = invoice_number.Trim(), po_number, total_amount = Parse.Money(total), currency };
            if (idempotency_key is not null)
            {
                await Idempotency.StoreAsync(conn, tx, idempotency_key, response, ct);
            }

            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return response;
        }
    });

    [McpServerTool(Name = "erp_list_invoices", ReadOnly = true), Description("Recorded invoices, filtered by supplier, invoice number or purchase order.")]
    public Task<CallToolResult> ListInvoices(
        [Description("Optional supplier id.")] string? supplier_id = null,
        [Description("Optional invoice number (exact).")] string? invoice_number = null,
        [Description("Optional purchase order number.")] string? po_number = null,
        [Description("Cursor from a previous page.")] string? cursor = null,
        [Description("Page size, 1 to 100. Default 50.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var offset = Paging.Offset(cursor);
        var pageSize = Paging.Limit(limit);
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, supplier_id, invoice_number, po_number, invoice_date, due_date, currency, net_amount, vat_amount, total_amount, recorded_at, count(*) OVER ()
            FROM erp.invoices
            WHERE (@supplier::text IS NULL OR supplier_id = @supplier)
              AND (@number::text IS NULL OR invoice_number = @number)
              AND (@po::text IS NULL OR po_number = @po)
            ORDER BY recorded_at, id
            OFFSET @offset LIMIT @limit
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter("supplier", NpgsqlDbType.Text) { Value = (object?)supplier_id ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("number", NpgsqlDbType.Text) { Value = (object?)invoice_number ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("po", NpgsqlDbType.Text) { Value = (object?)po_number ?? DBNull.Value });
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("limit", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var invoices = new List<object>();
        long total = 0;
        while (await r.ReadAsync(ct))
        {
            invoices.Add(new
            {
                id = r.GetString(0), supplier_id = r.GetString(1), invoice_number = r.GetString(2), po_number = r.GetString(3),
                invoice_date = Parse.Date(r.GetFieldValue<DateOnly>(4)), due_date = Parse.Date(r.GetFieldValue<DateOnly>(5)), currency = r.GetString(6),
                net_amount = Parse.Money(r.GetDecimal(7)), vat_amount = Parse.Money(r.GetDecimal(8)), total_amount = Parse.Money(r.GetDecimal(9)),
                recorded_at = r.GetFieldValue<DateTimeOffset>(10),
            });
            total = r.GetInt64(11);
        }

        return new { invoices, total, next_cursor = Paging.Next(offset, invoices.Count, pageSize, total) };
    });

    [McpServerTool(Name = "erp_schedule_payment", Destructive = true, Idempotent = false),
     Description("Schedule payment of a recorded invoice's total. The ERP does not reject a second payment for the same invoice.")]
    public Task<CallToolResult> SchedulePayment(
        [Description("ERP invoice id, for example ERP-INV-00042.")] string invoice_id,
        [Description("Payment date, yyyy-MM-dd.")] string due_date,
        [Description("Optional idempotency key.")] string? idempotency_key = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        if (!Parse.TryDate(due_date, out var dueDate))
        {
            throw ToolException.Validation("due_date must be yyyy-MM-dd.");
        }

        var (conn, tx) = await ctx.BeginWriteAsync(ct);
        await using (conn)
        await using (tx)
        {
            if (idempotency_key is not null)
            {
                var claim = await Idempotency.ClaimAsync(conn, tx, idempotency_key, "erp_schedule_payment", Idempotency.RequestHash(new { invoice_id, due_date }), ct);
                if (claim.IsReplay)
                {
                    await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
                    return new { idempotent_replay = true, result = claim.StoredResponse };
                }
            }

            object response;
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO erp.payments (invoice_id, amount, currency, due_date, status)
                SELECT id, total_amount, currency, @due, 'scheduled' FROM erp.invoices WHERE id = @invoice
                RETURNING id, amount, currency
                """, conn, tx))
            {
                insert.Parameters.AddWithValue("invoice", invoice_id);
                insert.Parameters.AddWithValue("due", dueDate);
                await using var r = await insert.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct))
                {
                    throw ToolException.NotFound($"Invoice {invoice_id} does not exist.");
                }

                response = new { payment_id = r.GetString(0), invoice_id, amount = Parse.Money(r.GetDecimal(1)), currency = r.GetString(2), due_date = Parse.Date(dueDate), status = "scheduled" };
            }

            if (idempotency_key is not null)
            {
                await Idempotency.StoreAsync(conn, tx, idempotency_key, response, ct);
            }

            await tx.CommitAsync(CancellationToken.None); // never abandon a commit halfway: the outcome must be known
            return response;
        }
    });

    [McpServerTool(Name = "erp_list_payments", ReadOnly = true), Description("Scheduled and paid payments, optionally for one invoice.")]
    public Task<CallToolResult> ListPayments(
        [Description("Optional ERP invoice id.")] string? invoice_id = null,
        [Description("Cursor from a previous page.")] string? cursor = null,
        [Description("Page size, 1 to 100. Default 50.")] int? limit = null,
        CancellationToken ct = default) => ToolResults.Run(async () =>
    {
        var offset = Paging.Offset(cursor);
        var pageSize = Paging.Limit(limit);
        await using var conn = await ctx.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, invoice_id, amount, currency, due_date, status, scheduled_at, count(*) OVER ()
            FROM erp.payments WHERE (@invoice::text IS NULL OR invoice_id = @invoice)
            ORDER BY scheduled_at, id OFFSET @offset LIMIT @limit
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter("invoice", NpgsqlDbType.Text) { Value = (object?)invoice_id ?? DBNull.Value });
        cmd.Parameters.AddWithValue("offset", offset);
        cmd.Parameters.AddWithValue("limit", pageSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var payments = new List<object>();
        long total = 0;
        while (await r.ReadAsync(ct))
        {
            payments.Add(new
            {
                id = r.GetString(0), invoice_id = r.GetString(1), amount = Parse.Money(r.GetDecimal(2)), currency = r.GetString(3),
                due_date = Parse.Date(r.GetFieldValue<DateOnly>(4)), status = r.GetString(5), scheduled_at = r.GetFieldValue<DateTimeOffset>(6),
            });
            total = r.GetInt64(7);
        }

        return new { payments, total, next_cursor = Paging.Next(offset, payments.Count, pageSize, total) };
    });

    private static async Task RequireSupplierAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string supplierId, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT 1 FROM erp.suppliers WHERE id = @id", conn, tx);
        cmd.Parameters.AddWithValue("id", supplierId ?? "");
        if (await cmd.ExecuteScalarAsync(ct) is null)
        {
            throw ToolException.NotFound($"Supplier {supplierId} does not exist.");
        }
    }

    private static async Task<List<object>> ListAsync(NpgsqlConnection conn, string sql, string po, Func<NpgsqlDataReader, object> map, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("po", po);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var list = new List<object>();
        while (await r.ReadAsync(ct))
        {
            list.Add(map(r));
        }

        return list;
    }
}
