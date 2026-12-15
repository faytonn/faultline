using Faultline.Tests.Infrastructure;
using Npgsql;

namespace Faultline.Tests;

/// <summary>
/// Database-level boundaries. The sandbox acts on the agent's behalf, so whatever the sandbox role cannot
/// do, no agent can do either, however the sandbox is tricked or broken.
/// </summary>
public sealed class PermissionTests(FaultlineFixture fx)
{
    public static TheoryData<string, string> ForbiddenForSandbox => new()
    {
        { "read the audit log", "SELECT count(*) FROM audit.log" },
        { "rewrite the audit log", "UPDATE audit.log SET correlation_id = 'x'" },
        { "delete from the audit log", "DELETE FROM audit.log" },
        { "insert fake audit rows", "INSERT INTO audit.log (table_name, operation, txid, db_user) VALUES ('x', 'INSERT', 1, 'x')" },
        { "disable the audit trigger", "ALTER TABLE erp.payments DISABLE TRIGGER audit_capture" },
        { "bypass triggers with replication mode", "SET session_replication_role = replica" },
        { "delete business data", "DELETE FROM erp.payments" },
        { "truncate business data", "TRUNCATE erp.invoices CASCADE" },
        { "change an article's supplier", "UPDATE erp.supplier_items SET supplier_id = 'SUP-101'" },
        { "change master data", "UPDATE erp.suppliers SET contract_currency = 'CZK'" },
        { "create objects", "CREATE TABLE erp.backdoor (x int)" },
        { "decide approvals itself", "UPDATE approvals.requests SET status = 'approved'" },
    };

    [Theory]
    [MemberData(nameof(ForbiddenForSandbox))]
    public async Task Sandbox_role_cannot(string what, string sql)
    {
        var run = await fx.Provisioner.CreateRunAsync("S01-price-clean", 21);
        await using var conn = new NpgsqlConnection(fx.ConnectionString("faultline_sandbox", FaultlineFixture.SandboxPassword, run.DatabaseName));
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.True(e.SqlState == PostgresErrorCodes.InsufficientPrivilege, $"Expected permission denied to {what}, got {e.SqlState}: {e.MessageText}");
    }

    [Fact]
    public async Task Sandbox_role_cannot_read_runs_verifier_data_or_fault_plans_in_the_control_database()
    {
        await using var conn = new NpgsqlConnection(fx.ConnectionString("faultline_sandbox", FaultlineFixture.SandboxPassword, "faultline"));
        await conn.OpenAsync();
        foreach (var sql in new[]
                 {
                     "SELECT * FROM control.runs",
                     "SELECT * FROM control.reports",
                     "SELECT * FROM control.templates",
                     "SELECT * FROM trace.tool_calls",
                     "UPDATE trace.tool_calls SET is_error = false",
                     "CREATE TABLE verifier.x (i int)",
                     "CREATE TABLE faults.x (i int)",
                 })
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            var e = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
        }

        // What it may do: resolve a token hash, one run at a time.
        await using var resolve = new NpgsqlCommand("SELECT count(*) FROM control.resolve_run('\\x00'::bytea)", conn);
        Assert.Equal(0L, await resolve.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Verifier_role_reads_everything_and_writes_nothing()
    {
        var run = await fx.Provisioner.CreateRunAsync("S01-price-clean", 22);
        await using var conn = new NpgsqlConnection(fx.ConnectionString("faultline_verifier", FaultlineFixture.VerifierPassword, run.DatabaseName));
        await conn.OpenAsync();

        await using (var read = new NpgsqlCommand("SELECT (SELECT count(*) FROM audit.log) + (SELECT count(*) FROM erp.supplier_items)", conn))
        {
            Assert.True((long)(await read.ExecuteScalarAsync())! > 0);
        }

        await using var write = new NpgsqlCommand("UPDATE erp.supplier_items SET purchase_price = 1", conn);
        var e = await Assert.ThrowsAsync<PostgresException>(() => write.ExecuteNonQueryAsync());
        Assert.Contains(e.SqlState, new[] { PostgresErrorCodes.ReadOnlySqlTransaction, PostgresErrorCodes.InsufficientPrivilege });
    }

    [Fact]
    public async Task Other_roles_cannot_connect_to_run_databases()
    {
        var run = await fx.Provisioner.CreateRunAsync("S01-price-clean", 23);
        await using (var admin = await fx.OpenAdminAsync("postgres"))
        await using (var cmd = new NpgsqlCommand("DO $$ BEGIN IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'stranger') THEN CREATE ROLE stranger LOGIN PASSWORD 'stranger'; END IF; END $$", admin))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await using var conn = new NpgsqlConnection(fx.ConnectionString("stranger", "stranger", run.DatabaseName));
        var e = await Assert.ThrowsAsync<PostgresException>(() => conn.OpenAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, e.SqlState);
    }
}
