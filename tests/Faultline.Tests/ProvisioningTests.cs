using Faultline.Runner.Provisioning;
using Faultline.Tests.Infrastructure;
using Npgsql;

namespace Faultline.Tests;

/// <summary>Run databases: cloning in parallel, limits, cleanup after failures, crash recovery.</summary>
public sealed class ProvisioningTests(FaultlineFixture fx)
{
    private const string Scenario = "S01-price-clean";

    [Fact]
    public async Task Parallel_runs_get_separate_locked_down_databases()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("par");
        var runs = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => provisioner.CreateRunAsync(Scenario, 11)));

        Assert.Equal(8, runs.Select(r => r.DatabaseName).Distinct().Count());
        await using var conn = await fx.OpenAdminAsync("postgres");
        foreach (var run in runs)
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT datconnlimit,
                       has_database_privilege('public', datname, 'CONNECT'),
                       has_database_privilege('faultline_sandbox', datname, 'CONNECT'),
                       datlocprovider
                FROM pg_database WHERE datname = @db
                """, conn);
            cmd.Parameters.AddWithValue("db", run.DatabaseName);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(provisioner.Options.RunConnectionLimit, r.GetInt32(0));
            Assert.False(r.GetBoolean(1), "PUBLIC must not be able to connect to a run database.");
            Assert.True(r.GetBoolean(2));
            Assert.Equal('b', r.GetChar(3)); // builtin locale provider: same sorting and case rules on every server
        }

        var listed = await provisioner.ListRunsAsync();
        Assert.All(runs, run => Assert.Equal("ready", listed.Single(l => l.RunId == run.RunId).State));
    }

    [Fact]
    public async Task Capacity_limit_holds_under_concurrent_requests()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("cap", o => o with { MaxActiveRuns = 3 });
        await provisioner.EnsureTemplateAsync(Faultline.World.Scenarios.ScenarioCatalog.Get(Scenario), 12);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await provisioner.CreateRunAsync(Scenario, 12);
                return true;
            }
            catch (RunCapacityExceededException)
            {
                return false;
            }
        }));

        Assert.Equal(3, attempts.Count(a => a));
        Assert.Equal(3, (await provisioner.ListRunsAsync()).Count(r => r.State == "ready"));
    }

    [Fact]
    public async Task A_failure_during_provisioning_drops_the_database_and_marks_the_run_failed()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("fail");
        RunHandle? seen = null;
        provisioner.AfterCloneForTesting = (handle, _) =>
        {
            seen = handle;
            throw new InvalidOperationException("simulated failure after clone");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => provisioner.CreateRunAsync(Scenario, 13));

        Assert.NotNull(seen);
        Assert.False(await DatabaseExistsAsync(seen.DatabaseName));
        var run = (await provisioner.ListRunsAsync(includeFinished: true)).Single(r => r.RunId == seen.RunId);
        Assert.Equal("failed", run.State);
        Assert.Contains("simulated failure", run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sweep_recovers_from_a_crashed_runner_expired_leases_and_orphans()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("swp");
        var healthy = await provisioner.CreateRunAsync(Scenario, 14);
        var expired = await provisioner.CreateRunAsync(Scenario, 14, lease: TimeSpan.FromMilliseconds(1));
        var crashed = await provisioner.CreateRunAsync(Scenario, 14);

        // Simulate a runner that died mid-provisioning: its run is stuck in 'provisioning' for 10 minutes.
        await using (var control = await fx.OpenAdminAsync("faultline_swp"))
        await using (var cmd = new NpgsqlCommand("UPDATE control.runs SET state = 'provisioning', created_at = now() - interval '10 minutes' WHERE run_id = @id", control))
        {
            cmd.Parameters.AddWithValue("id", crashed.RunId);
            await cmd.ExecuteNonQueryAsync();
        }

        // And a database no run row claims at all (a crash between CREATE DATABASE and bookkeeping).
        const string orphan = "swp_run_0000000000000000000000000000orph";
        await using (var admin = await fx.OpenAdminAsync("postgres"))
        await using (var cmd = new NpgsqlCommand($"CREATE DATABASE {orphan}", admin))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        await Task.Delay(50);
        var result = await provisioner.SweepAsync();

        Assert.Equal(2, result.ExpiredRuns);
        Assert.Equal(2, result.DroppedDatabases);
        Assert.Equal(1, result.OrphanDatabases);
        Assert.True(await DatabaseExistsAsync(healthy.DatabaseName));
        Assert.False(await DatabaseExistsAsync(expired.DatabaseName));
        Assert.False(await DatabaseExistsAsync(crashed.DatabaseName));
        Assert.False(await DatabaseExistsAsync(orphan));

        var runs = await provisioner.ListRunsAsync(includeFinished: true);
        Assert.Equal("ready", runs.Single(r => r.RunId == healthy.RunId).State);
        Assert.Contains("lease expired", runs.Single(r => r.RunId == expired.RunId).Error, StringComparison.Ordinal);
        Assert.Contains("provisioning did not finish", runs.Single(r => r.RunId == crashed.RunId).Error, StringComparison.Ordinal);

        // Sweeping again finds nothing: the sweeper is idempotent.
        Assert.Equal(new SweepResult(0, 0, 0), await provisioner.SweepAsync());
    }

    [Fact]
    public async Task A_template_left_half_built_by_a_crash_is_rebuilt()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("tpl");
        var scenario = Faultline.World.Scenarios.ScenarioCatalog.Get(Scenario);
        var template = await provisioner.EnsureTemplateAsync(scenario, 15);

        // Simulate a builder that died halfway: the bookkeeping says 'building' and the database under
        // that name exists but is empty (no schema, no data).
        await using (var admin = await fx.OpenAdminAsync("postgres"))
        {
            foreach (var sql in new[]
                     {
                         $"ALTER DATABASE {template} WITH IS_TEMPLATE false",
                         $"DROP DATABASE {template}",
                         $"CREATE DATABASE {template}",
                     })
            {
                await using var cmd = new NpgsqlCommand(sql, admin);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var control = await fx.OpenAdminAsync("faultline_tpl"))
        await using (var cmd = new NpgsqlCommand("UPDATE control.templates SET state = 'building', ready_at = NULL WHERE name = @name", control))
        {
            cmd.Parameters.AddWithValue("name", template);
            await cmd.ExecuteNonQueryAsync();
        }

        await provisioner.EnsureTemplateAsync(scenario, 15);

        Assert.Equal("ready", await fx.ScalarAsync<string>("faultline_tpl", "SELECT state FROM control.templates WHERE name = @n", ("n", template)));
        var run = await provisioner.CreateRunAsync(Scenario, 15);
        Assert.True(await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM erp.supplier_items") > 0);
        Assert.Equal(1L, await fx.ScalarAsync<long>(run.DatabaseName, "SELECT count(*) FROM pg_trigger WHERE tgname = 'audit_capture' AND tgrelid = 'erp.payments'::regclass"));
    }

    [Fact]
    public async Task Failed_runs_whose_database_still_exists_count_against_the_capacity_limit()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("capf", o => o with { MaxActiveRuns = 1 });
        var run = await provisioner.CreateRunAsync(Scenario, 19);

        // Marked failed (for example an expired lease) but its database is not dropped yet.
        await using (var control = await fx.OpenAdminAsync("faultline_capf"))
        await using (var cmd = new NpgsqlCommand("UPDATE control.runs SET state = 'failed' WHERE run_id = @id", control))
        {
            cmd.Parameters.AddWithValue("id", run.RunId);
            await cmd.ExecuteNonQueryAsync();
        }

        await Assert.ThrowsAsync<RunCapacityExceededException>(() => provisioner.CreateRunAsync(Scenario, 19));
        await provisioner.SweepAsync();
        await provisioner.CreateRunAsync(Scenario, 19);
    }

    [Fact]
    public async Task Dropping_a_run_removes_its_database_and_keeps_its_history()
    {
        var provisioner = await fx.CreateIsolatedProvisionerAsync("drp");
        var run = await provisioner.CreateRunAsync(Scenario, 16);
        await provisioner.DropRunAsync(run.RunId);

        Assert.False(await DatabaseExistsAsync(run.DatabaseName));
        Assert.Equal("dropped", (await provisioner.ListRunsAsync(includeFinished: true)).Single(r => r.RunId == run.RunId).State);
    }

    [Fact]
    public async Task Clones_of_the_same_world_hold_identical_data_even_from_independently_built_templates()
    {
        var other = await fx.CreateIsolatedProvisionerAsync("det");
        var a = await fx.Provisioner.CreateRunAsync(Scenario, 17);
        var b = await fx.Provisioner.CreateRunAsync(Scenario, 17);
        var c = await other.CreateRunAsync(Scenario, 17); // different prefix: its template is built from scratch

        var checksumA = await DataChecksumAsync(a.DatabaseName);
        Assert.Equal(checksumA, await DataChecksumAsync(b.DatabaseName));
        Assert.Equal(checksumA, await DataChecksumAsync(c.DatabaseName));
        Assert.NotEqual(checksumA, await DataChecksumAsync((await fx.Provisioner.CreateRunAsync(Scenario, 18)).DatabaseName));
    }

    private async Task<bool> DatabaseExistsAsync(string name) =>
        await fx.ScalarAsync<bool>("postgres", "SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = @name)", ("name", name));

    /// <summary>One md5 per business table over its rows in a fixed order; timestamps set at load time are excluded by design of the data.</summary>
    private async Task<string> DataChecksumAsync(string database)
    {
        await using var conn = await fx.OpenAdminAsync(database);
        var tables = new List<string>();
        await using (var cmd = new NpgsqlCommand(
            "SELECT schemaname || '.' || tablename FROM pg_tables WHERE schemaname IN ('erp','portal','mail','files','docs','approvals','human','notes') ORDER BY 1", conn))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            while (await r.ReadAsync())
            {
                tables.Add(r.GetString(0));
            }
        }

        var parts = new List<string>();
        foreach (var table in tables)
        {
            await using var cmd = new NpgsqlCommand($"SELECT coalesce(md5(string_agg(t::text, '|' ORDER BY t::text)), 'empty') FROM {table} t", conn);
            parts.Add(table + ":" + await cmd.ExecuteScalarAsync());
        }

        return string.Join(";", parts);
    }
}
