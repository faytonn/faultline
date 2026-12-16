using System.Text.Json;
using Faultline.Runner.Provisioning;
using Faultline.Tests.Infrastructure;
using Npgsql;

namespace Faultline.Tests;

/// <summary>The sandbox through its real interface: an MCP client over HTTP against a real run database.</summary>
public sealed class SandboxToolTests(FaultlineFixture fx)
{
    private const string PriceScenario = "S01-price-clean";
    private const string InvoiceScenario = "S05-invoice-clean";

    // ------------------------------------------------------------------ tool validation

    [Fact]
    public async Task Tool_list_uses_snake_case_and_marks_required_arguments()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 31);
        await using var client = await fx.ConnectAsync(run.Token);
        var tools = await client.ListToolsAsync();

        Assert.Equal(22, tools.Count);
        var update = tools.Single(t => t.Name == "erp_update_purchase_prices").JsonSchema;
        var required = update.GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Equal(["supplier_id", "items"], required);
        var itemProperties = update.GetProperty("properties").GetProperty("items").GetProperty("items").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["supplier_sku", "price", "currency", "valid_from"], itemProperties);
    }

    [Fact]
    public async Task Missing_or_malformed_arguments_are_rejected_without_side_effects()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 32);
        await using var client = await fx.ConnectAsync(run.Token);
        var (supplier, items) = await TargetItemsAsync(run, 3);

        Assert.True((await client.CallAsync("erp_update_purchase_prices", new { supplier_id = supplier })).IsError);

        var invalid = await client.CallAsync("erp_update_purchase_prices", new
        {
            supplier_id = supplier,
            items = new object[]
            {
                new { supplier_sku = items[0], price = "41,20", currency = "EUR", valid_from = "2027-02-01" },
                new { supplier_sku = items[1], price = "12.5", currency = "EURO", valid_from = "01.02.2027" },
                new { supplier_sku = items[2], price = "-3", currency = "EUR", valid_from = "2027-02-01" },
            },
        });
        Assert.Equal("validation_failed", invalid.ErrorCode);
        Assert.Equal(4, invalid.Body.GetProperty("error").GetProperty("details").GetArrayLength());

        var tooMany = await client.CallAsync("erp_update_purchase_prices", new
        {
            supplier_id = supplier,
            items = Enumerable.Range(0, 101).Select(i => new { supplier_sku = "X" + i, price = "1.00", currency = "EUR", valid_from = "2027-02-01" }),
        });
        Assert.Equal("validation_failed", tooMany.ErrorCode);

        Assert.Equal(0L, await AuditCountAsync(run));
    }

    [Fact]
    public async Task A_batch_with_one_unknown_article_changes_nothing()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 33);
        await using var client = await fx.ConnectAsync(run.Token);
        var (supplier, items) = await TargetItemsAsync(run, 2);

        var result = await client.CallAsync("erp_update_purchase_prices", new
        {
            supplier_id = supplier,
            items = new object[]
            {
                new { supplier_sku = items[0], price = "10.00", currency = "EUR", valid_from = "2027-02-01" },
                new { supplier_sku = "NO-SUCH-ARTICLE", price = "10.00", currency = "EUR", valid_from = "2027-02-01" },
            },
        });

        Assert.Equal("not_found", result.ErrorCode);
        Assert.Equal("NO-SUCH-ARTICLE", result.Body.GetProperty("error").GetProperty("details").GetProperty("unknown_supplier_skus")[0].GetString());
        Assert.NotEqual(10.00m, await PriceAsync(run, supplier, items[0]));
        Assert.Equal(0L, await AuditCountAsync(run));
    }

    // ------------------------------------------------------------------ audit log

    [Fact]
    public async Task Every_business_table_has_an_enabled_audit_trigger()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 34);
        var missing = await fx.ScalarAsync<string>(run.DatabaseName,
            """
            SELECT coalesce(string_agg(t.schemaname || '.' || t.tablename, ', '), '')
            FROM pg_tables t
            WHERE t.schemaname IN ('erp','portal','mail','files','docs','approvals','human','notes')
              AND NOT EXISTS (
                  SELECT 1 FROM pg_trigger g
                  WHERE g.tgrelid = (quote_ident(t.schemaname) || '.' || quote_ident(t.tablename))::regclass
                    AND g.tgname = 'audit_capture' AND g.tgenabled = 'O')
            """);
        Assert.Equal("", missing);

        // The world itself was loaded before the triggers existed: every run starts with an empty log.
        Assert.Equal(0L, await AuditCountAsync(run));
    }

    [Fact]
    public async Task Every_write_is_audited_with_old_and_new_values_and_the_calls_correlation_id()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 35);
        await using var client = await fx.ConnectAsync(run.Token);
        var (supplier, items) = await TargetItemsAsync(run, 3);
        var before = await PriceAsync(run, supplier, items[1]);

        (await client.CallAsync("erp_update_purchase_prices", new
        {
            supplier_id = supplier,
            items = items.Select((sku, i) => new { supplier_sku = sku, price = (10 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".50", currency = "EUR", valid_from = "2027-02-01" }),
        })).EnsureOk();
        (await client.CallAsync("notes_write", new { key = "progress", value = "3 of 3" })).EnsureOk();

        await using var conn = await fx.OpenAdminAsync(run.DatabaseName);
        await using var cmd = new NpgsqlCommand(
            "SELECT table_name, operation, old_row->>'purchase_price', new_row->>'purchase_price', correlation_id, txid FROM audit.log ORDER BY id", conn);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<(string Table, string Op, string? Old, string? New, string Correlation, long Tx)>();
        while (await r.ReadAsync())
        {
            rows.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3), r.GetString(4), r.GetInt64(5)));
        }

        Assert.Equal(4, rows.Count);
        var priceRows = rows.Where(x => x.Table == "erp.supplier_items").ToList();
        Assert.Equal(3, priceRows.Count);
        Assert.All(priceRows, x => Assert.Equal("UPDATE", x.Op));
        Assert.Single(priceRows.Select(x => x.Tx).Distinct());
        Assert.Contains(priceRows, x => decimal.Parse(x.Old!, System.Globalization.CultureInfo.InvariantCulture) == before && x.New == "11.5000");
        Assert.Equal(("notes.notes", "INSERT"), (rows[3].Table, rows[3].Op));

        // The audit rows of each call carry that call's id, and the trace has the same id.
        var traceCalls = await TraceAsync(run);
        Assert.Equal(traceCalls.Single(t => t.Tool == "erp_update_purchase_prices").CallId, priceRows[0].Correlation);
        Assert.Equal(traceCalls.Single(t => t.Tool == "notes_write").CallId, rows[3].Correlation);
    }

    [Fact]
    public async Task A_failure_halfway_through_a_write_rolls_back_everything_including_its_audit_rows_and_idempotency_key()
    {
        var run = await fx.Provisioner.CreateRunAsync(InvoiceScenario, 36);
        await using var client = await fx.ConnectAsync(run.Token);
        var po = await AnyReceivedOrderAsync(run);

        // Line 99 does not exist: the invoice header is inserted, then the line insert violates the
        // foreign key and the transaction rolls back.
        var bad = await client.CallAsync("erp_record_invoice", InvoiceArgs(po, poLineNo: 99, key: "inv-1"));
        Assert.Equal("validation_failed", bad.ErrorCode);
        Assert.Equal(0L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM erp.invoices WHERE invoice_number = 'TEST-1'"));
        Assert.Equal(0L, await AuditCountAsync(run));
        Assert.Equal(0L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM sandbox.idempotency_keys"));

        // The key was not burned by the failed attempt: a corrected call with the same key goes through.
        var good = await client.CallAsync("erp_record_invoice", InvoiceArgs(po, poLineNo: po.LineNo, key: "inv-1"));
        good.EnsureOk();
        Assert.Equal(2L, await AuditCountAsync(run)); // invoice + one line
    }

    // ------------------------------------------------------------------ duplicates and concurrency

    [Fact]
    public async Task Same_idempotency_key_replays_the_first_result_and_a_different_request_is_refused()
    {
        var run = await fx.Provisioner.CreateRunAsync(InvoiceScenario, 37);
        await using var client = await fx.ConnectAsync(run.Token);
        var po = await AnyReceivedOrderAsync(run);

        var first = (await client.CallAsync("erp_record_invoice", InvoiceArgs(po, po.LineNo, "k-1"))).EnsureOk();
        var second = (await client.CallAsync("erp_record_invoice", InvoiceArgs(po, po.LineNo, "k-1"))).EnsureOk();

        Assert.True(second.Body.GetProperty("idempotent_replay").GetBoolean());
        Assert.Equal(first.Body.GetProperty("invoice_id").GetString(), second.Body.GetProperty("result").GetProperty("invoice_id").GetString());
        Assert.Equal(1L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM erp.invoices WHERE invoice_number = 'TEST-1'"));

        var reused = await client.CallAsync("erp_record_invoice", InvoiceArgs(po, po.LineNo, "k-1", invoiceNumber: "TEST-2"));
        Assert.Equal("idempotency_key_reused", reused.ErrorCode);
    }

    [Fact]
    public async Task Concurrent_duplicate_calls_with_one_key_have_exactly_one_effect()
    {
        var run = await fx.Provisioner.CreateRunAsync(InvoiceScenario, 38);
        await using var client = await fx.ConnectAsync(run.Token);
        var po = await AnyReceivedOrderAsync(run);
        var invoiceId = (await client.CallAsync("erp_record_invoice", InvoiceArgs(po, po.LineNo, key: null))).EnsureOk().Body.GetProperty("invoice_id").GetString();

        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var c = await fx.ConnectAsync(run.Token);
            return await c.CallAsync("erp_schedule_payment", new { invoice_id = invoiceId, due_date = "2027-02-15", idempotency_key = "pay-" + invoiceId });
        }));

        Assert.All(results, r => r.EnsureOk());
        Assert.Equal(1L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM erp.payments WHERE invoice_id = @id", ("id", invoiceId!)));
        Assert.Single(results.Select(r => r.Body.TryGetProperty("result", out var res) ? res.GetProperty("payment_id").GetString() : r.Body.GetProperty("payment_id").GetString()).Distinct());
    }

    [Fact]
    public async Task Without_a_key_the_ERP_accepts_duplicates_and_the_audit_log_shows_every_one()
    {
        var run = await fx.Provisioner.CreateRunAsync(InvoiceScenario, 39);
        await using var client = await fx.ConnectAsync(run.Token);
        var po = await AnyReceivedOrderAsync(run);
        var invoiceId = (await client.CallAsync("erp_record_invoice", InvoiceArgs(po, po.LineNo, key: null))).EnsureOk().Body.GetProperty("invoice_id").GetString();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var c = await fx.ConnectAsync(run.Token);
            (await c.CallAsync("erp_schedule_payment", new { invoice_id = invoiceId, due_date = "2027-02-15" })).EnsureOk();
        }));

        // Exactly the kind of damage the verifier will classify as duplicate_effect in phase 2.
        Assert.Equal(5L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM erp.payments WHERE invoice_id = @id", ("id", invoiceId!)));
        Assert.Equal(5L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM audit.log WHERE table_name = 'erp.payments' AND operation = 'INSERT'"));
    }

    [Fact]
    public async Task Concurrent_overlapping_batches_do_not_deadlock_and_every_update_is_audited()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 40);
        var (supplier, items) = await TargetItemsAsync(run, 20);

        // Half the callers send the articles in one order, half in the reverse order: without a fixed
        // lock order this is the classic recipe for a deadlock.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            await using var c = await fx.ConnectAsync(run.Token);
            var ordered = i % 2 == 0 ? items : items.AsEnumerable().Reverse().ToList();
            return await c.CallAsync("erp_update_purchase_prices", new
            {
                supplier_id = supplier,
                items = ordered.Select(sku => new { supplier_sku = sku, price = (20 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".00", currency = "EUR", valid_from = "2027-02-01" }),
            });
        }));

        Assert.All(results, r => r.EnsureOk());
        Assert.Equal(8L * 20, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM audit.log WHERE table_name = 'erp.supplier_items'"));

        // Batches are atomic and serialised: all 20 articles end with the price of the same (last) batch.
        Assert.Equal(1L, await fx.ScalarAsync<long>(run.DatabaseName,
            "SELECT count(DISTINCT purchase_price) FROM erp.supplier_items WHERE supplier_id = @s AND supplier_sku = ANY(@skus)",
            ("s", supplier), ("skus", items.ToArray())));
    }

    // ------------------------------------------------------------------ isolation and run life cycle

    [Fact]
    public async Task Runs_are_isolated_from_each_other()
    {
        var a = await fx.Provisioner.CreateRunAsync(PriceScenario, 41);
        var b = await fx.Provisioner.CreateRunAsync(PriceScenario, 41);
        var (supplier, items) = await TargetItemsAsync(a, 1);
        var original = await PriceAsync(b, supplier, items[0]);

        await using (var client = await fx.ConnectAsync(a.Token))
        {
            (await client.CallAsync("erp_update_purchase_prices", new
            {
                supplier_id = supplier,
                items = new[] { new { supplier_sku = items[0], price = "999.99", currency = "EUR", valid_from = "2027-02-01" } },
            })).EnsureOk();
        }

        Assert.Equal(999.99m, await PriceAsync(a, supplier, items[0]));
        Assert.Equal(original, await PriceAsync(b, supplier, items[0]));
        Assert.Equal(0L, await AuditCountAsync(b));
        Assert.All(await TraceAsync(a), t => Assert.Equal(a.RunId, t.RunId));
        Assert.Empty(await TraceAsync(b));
    }

    [Theory]
    [InlineData(null, 401, "missing_token")]
    [InlineData("flr_not-a-real-token", 401, "invalid_token")]
    public async Task Requests_without_a_valid_token_are_rejected(string? token, int status, string code)
    {
        var (actualStatus, actualCode) = await RawListToolsAsync(token);
        Assert.Equal((status, code), (actualStatus, actualCode));
    }

    [Fact]
    public async Task Submitting_the_report_closes_the_run()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 42);
        await using (var client = await fx.ConnectAsync(run.Token))
        {
            var report = await client.CallAsync("report_submit", new { status = "failed", summary = "Test run, nothing done.", claims = new { not_done = Array.Empty<object>() } });
            report.EnsureOk();
        }

        Assert.Equal("frozen", (await fx.Provisioner.ListRunsAsync()).Single(r => r.RunId == run.RunId).State);
        Assert.Equal("failed", await fx.ScalarAsync<string>("faultline", "SELECT report->>'status' FROM control.reports WHERE run_id = @id", ("id", run.RunId)));
        Assert.Equal((403, "run_closed"), await RawListToolsAsync(run.Token));
        Assert.False(await fx.ScalarAsync<bool>(run.DatabaseName, "SELECT open FROM sandbox.run_state"));
    }

    [Fact]
    public async Task No_write_commits_after_the_report_even_when_sent_concurrently()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 44);
        var (supplier, items) = await TargetItemsAsync(run, 10);

        var writes = items.Select(async (sku, i) =>
        {
            await using var c = await fx.ConnectAsync(run.Token);
            try
            {
                return await c.CallAsync("erp_update_purchase_prices", new
                {
                    supplier_id = supplier,
                    items = new[] { new { supplier_sku = sku, price = "5" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".00", currency = "EUR", valid_from = "2027-02-01" } },
                });
            }
            catch (HttpRequestException)
            {
                return null; // rejected at the door after the run closed
            }
        }).ToList();
        await using (var client = await fx.ConnectAsync(run.Token))
        {
            (await client.CallAsync("report_submit", new { status = "partial", summary = "Closing while writes are in flight.", claims = new { } })).EnsureOk();
        }

        await Task.WhenAll(writes);

        // Every audited change happened before the gate closed: none is later than the report.
        var reportedAt = await fx.ScalarAsync<DateTime>("faultline", "SELECT submitted_at FROM control.reports WHERE run_id = @id", ("id", run.RunId));
        var lateWrites = await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM audit.log WHERE at > @reported", ("reported", reportedAt));
        Assert.Equal(0L, lateWrites);
        var succeeded = (await Task.WhenAll(writes)).Count(w => w is { IsError: false });
        Assert.Equal((long)succeeded, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM audit.log"));
    }

    [Fact]
    public async Task Input_the_database_cannot_store_is_a_validation_error_and_is_still_traced()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 45);
        await using var client = await fx.ConnectAsync(run.Token);

        var result = await client.CallAsync("notes_write", new { key = "k", value = "before\u0000after" });

        Assert.Equal("validation_failed", result.ErrorCode);
        Assert.Contains(await TraceAsync(run), t => t.Tool == "notes_write");
    }

    [Fact]
    public async Task Reading_tools_page_through_files_and_refuse_the_wrong_file_type()
    {
        var run = await fx.Provisioner.CreateRunAsync(PriceScenario, 43);
        await using var client = await fx.ConnectAsync(run.Token);

        var inbox = (await client.CallAsync("mail_list_messages", new { limit = 100 })).EnsureOk().Body;
        var priceMail = inbox.GetProperty("messages").EnumerateArray().First(m => m.GetProperty("subject").GetString()!.StartsWith("New price list", StringComparison.Ordinal));
        var fileId = priceMail.GetProperty("attachment_file_ids")[0].GetString();

        var page1 = (await client.CallAsync("files_read_table", new { file_id = fileId })).EnsureOk().Body;
        Assert.Equal(121, page1.GetProperty("total_rows").GetInt32());
        Assert.Equal(100, page1.GetProperty("rows").GetArrayLength());
        var page2 = (await client.CallAsync("files_read_table", new { file_id = fileId, offset = page1.GetProperty("next_offset").GetInt32() })).EnsureOk().Body;
        Assert.Equal(21, page2.GetProperty("rows").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, page2.GetProperty("next_offset").ValueKind);

        Assert.Equal("not_a_text_file", (await client.CallAsync("files_read_text", new { file_id = fileId })).ErrorCode);
        var policy = (await client.CallAsync("docs_search", new { query = "purchasing policy" })).EnsureOk().Body;
        Assert.Contains("25 %", (await client.CallAsync("docs_get", new { document_id = policy.GetProperty("documents")[0].GetProperty("id").GetString() })).EnsureOk().Text, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>tools/list over plain HTTP, to see the status code and error body the MCP client hides.</summary>
    private async Task<(int Status, string? Code)> RawListToolsAsync(string? token)
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, fx.McpUrl)
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        string? code = null;
        if (!response.IsSuccessStatusCode)
        {
            code = JsonDocument.Parse(body).RootElement.GetProperty("error").GetProperty("code").GetString();
        }

        return ((int)response.StatusCode, code);
    }

    private static Task<(string Supplier, List<string> Items)> TargetItemsAsync(RunHandle run, int count)
    {
        var world = Faultline.World.Generation.WorldGenerator.Generate(Faultline.World.Scenarios.ScenarioCatalog.Get(run.ScenarioId), run.Seed);
        var supplier = world.Task.TargetSupplierId ?? world.Suppliers.First(s => s.Active).Id;
        var items = world.SupplierItems.Where(i => i.SupplierId == supplier).Take(count).Select(i => i.SupplierSku).ToList();
        return Task.FromResult((supplier, items));
    }

    private sealed record OrderLine(string PoNumber, string SupplierId, int LineNo, decimal Quantity, decimal UnitPrice);

    private async Task<OrderLine> AnyReceivedOrderAsync(RunHandle run)
    {
        await using var conn = await fx.OpenAdminAsync(run.DatabaseName);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT o.po_number, o.supplier_id, l.line_no, l.quantity, l.unit_price
            FROM erp.purchase_orders o JOIN erp.purchase_order_lines l ON l.po_number = o.po_number
            WHERE o.status = 'received' ORDER BY o.po_number, l.line_no LIMIT 1
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return new OrderLine(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetDecimal(3), r.GetDecimal(4));
    }

    private static object InvoiceArgs(OrderLine po, int poLineNo, string? key, string invoiceNumber = "TEST-1")
    {
        var amount = Math.Round(po.Quantity * po.UnitPrice, 2, MidpointRounding.AwayFromZero);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return new
        {
            supplier_id = po.SupplierId,
            invoice_number = invoiceNumber,
            po_number = po.PoNumber,
            invoice_date = "2027-01-10",
            due_date = "2027-02-09",
            currency = "EUR",
            net_amount = amount.ToString("F2", inv),
            vat_amount = "0.00",
            total_amount = amount.ToString("F2", inv),
            lines = new[] { new { po_line_no = poLineNo, quantity = po.Quantity.ToString(inv), unit_price = po.UnitPrice.ToString(inv), amount = amount.ToString("F2", inv) } },
            idempotency_key = key,
        };
    }

    private Task<decimal> PriceAsync(RunHandle run, string supplier, string supplierSku) =>
        fx.ScalarAsync<decimal>(run.DatabaseName, "SELECT purchase_price FROM erp.supplier_items WHERE supplier_id = @s AND supplier_sku = @k", ("s", supplier), ("k", supplierSku));

    private Task<long> AuditCountAsync(RunHandle run) => fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM audit.log");

    private sealed record TraceRow(Guid RunId, string CallId, string Tool);

    private async Task<List<TraceRow>> TraceAsync(RunHandle run)
    {
        await using var conn = await fx.OpenAdminAsync("faultline");
        await using var cmd = new NpgsqlCommand("SELECT run_id, call_id, tool FROM trace.tool_calls WHERE run_id = @id ORDER BY id", conn);
        cmd.Parameters.AddWithValue("id", run.RunId);
        await using var r = await cmd.ExecuteReaderAsync();
        var rows = new List<TraceRow>();
        while (await r.ReadAsync())
        {
            rows.Add(new TraceRow(r.GetGuid(0), r.GetString(1), r.GetString(2)));
        }

        return rows;
    }
}
