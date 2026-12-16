using System.Reflection;
using System.Security.Cryptography;
using Faultline.World;
using Faultline.World.Generation;
using Faultline.World.Scenarios;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Faultline.Runner.Provisioning;

/// <summary>A provisioned run: what an agent needs to connect, plus bookkeeping.</summary>
public sealed record RunHandle(Guid RunId, string ScenarioId, long Seed, string DatabaseName, string Token, string Task, DateTimeOffset LeaseExpiresAt);

public sealed record RunInfo(Guid RunId, string ScenarioId, long Seed, string DatabaseName, string State, DateTimeOffset CreatedAt, DateTimeOffset LeaseExpiresAt, string? Error);

public sealed record SweepResult(int ExpiredRuns, int DroppedDatabases, int OrphanDatabases);

public sealed class RunCapacityExceededException(int limit)
    : Exception($"The limit of {limit} active runs is reached. Wait for runs to finish or run 'faultline sweep'.");

/// <summary>
/// Owns the life cycle of run databases: bootstrap, templates, cloning, cleanup and crash recovery (ADR-0004).
/// </summary>
/// <remarks>
/// Every step is written so that a crash at any point leaves something the sweeper can recognise and clean:
/// a run row is committed in state <c>provisioning</c> before its database exists, and a database is only
/// ever dropped by name pattern when no live run row claims it.
/// </remarks>
public sealed class RunProvisioner(ProvisioningOptions options, ILogger<RunProvisioner>? logger = null)
{
    private const long CapacityLockKey = 0x464C_5255; // "FLRU"
    private const long MigrationLockKey = 0x464C_4D47; // "FLMG"

    private readonly ILogger _log = logger ?? NullLogger<RunProvisioner>.Instance;
    private readonly string _runPrefix = DbName.Prefix(options.DatabasePrefix) + "_run_";
    private readonly string _templatePrefix = DbName.Prefix(options.DatabasePrefix) + "_tpl_";

    public ProvisioningOptions Options => options;

    /// <summary>The scripts every template is built from, with line endings normalised.</summary>
    private static readonly string SchemaFingerprint =
        (SqlScript("run-schema.sql") + "\n--\n" + SqlScript("run-finalize.sql")).ReplaceLineEndings("\n");

    // ------------------------------------------------------------------ bootstrap

    /// <summary>Creates the roles, the control database and its schema. Safe to run repeatedly and concurrently.</summary>
    public async Task BootstrapAsync(CancellationToken ct = default)
    {
        await using (var admin = new NpgsqlConnection(options.AdminConnectionString))
        {
            await admin.OpenAsync(ct);
            await EnsureRoleAsync(admin, "faultline_sandbox", options.SandboxRolePassword,
                "CONNECTION LIMIT 200",
                ["statement_timeout = '10s'", "lock_timeout = '5s'", "idle_in_transaction_session_timeout = '30s'"], ct);
            await EnsureRoleAsync(admin, "faultline_verifier", options.VerifierRolePassword,
                "CONNECTION LIMIT 50",
                ["default_transaction_read_only = on", "statement_timeout = '60s'"], ct);

            if (!await ExistsAsync(admin, "SELECT 1 FROM pg_database WHERE datname = @name", options.ControlDatabase, ct))
            {
                try
                {
                    await ExecAsync(admin, $"CREATE DATABASE {DbName.Quoted(options.ControlDatabase)}", ct);
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DuplicateDatabase)
                {
                    // Another bootstrap created it first.
                }
            }

            // Always, not only on creation: a crash right after CREATE DATABASE must not leave PUBLIC with CONNECT.
            await ExecAsync(admin, $"REVOKE ALL ON DATABASE {DbName.Quoted(options.ControlDatabase)} FROM PUBLIC", ct);
            await ExecAsync(admin, $"GRANT CONNECT ON DATABASE {DbName.Quoted(options.ControlDatabase)} TO faultline_sandbox, faultline_verifier", ct);
        }

        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);
        await ExecAsync(control, $"SELECT pg_advisory_lock({MigrationLockKey})", ct);
        try
        {
            await ExecAsync(control, "CREATE TABLE IF NOT EXISTS public.schema_migrations (name text PRIMARY KEY, applied_at timestamptz NOT NULL DEFAULT now())", ct);
            foreach (var script in new[] { "control-001-initial.sql" })
            {
                if (await ExistsAsync(control, "SELECT 1 FROM public.schema_migrations WHERE name = @name", script, ct))
                {
                    continue;
                }

                await using var tx = await control.BeginTransactionAsync(ct);
                await ExecAsync(control, SqlScript(script), ct);
                await using var mark = new NpgsqlCommand("INSERT INTO public.schema_migrations (name) VALUES (@name)", control);
                mark.Parameters.AddWithValue("name", script);
                await mark.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                Log.MigrationApplied(_log, script);
            }
        }
        finally
        {
            await ExecAsync(control, $"SELECT pg_advisory_unlock({MigrationLockKey})", CancellationToken.None);
        }
    }

    private static async Task EnsureRoleAsync(NpgsqlConnection admin, string role, string password, string limits, string[] settings, CancellationToken ct)
    {
        if (!await ExistsAsync(admin, "SELECT 1 FROM pg_roles WHERE rolname = @name", role, ct))
        {
            try
            {
                await ExecAsync(admin, $"CREATE ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOINHERIT", ct);
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DuplicateObject)
            {
            }
        }

        // Utility statements cannot take parameters, so the server quotes the password itself (format %L).
        await using var format = new NpgsqlCommand($"SELECT format('ALTER ROLE {role} WITH LOGIN PASSWORD %L {limits}', @password::text)", admin);
        format.Parameters.AddWithValue("password", password);
        var alter = (string)(await format.ExecuteScalarAsync(ct))!;
        await ExecAsync(admin, alter, ct);
        foreach (var setting in settings)
        {
            await ExecAsync(admin, $"ALTER ROLE {role} SET {setting}", ct);
        }
    }

    // ------------------------------------------------------------------ templates

    /// <summary>
    /// Returns the template database for (scenario, seed), building it if needed. The name contains the
    /// world hash, so a template can only ever be reused for exactly the same world.
    /// </summary>
    public async Task<string> EnsureTemplateAsync(ScenarioDefinition scenario, long seed, CancellationToken ct = default)
    {
        var world = WorldGenerator.Generate(scenario, seed);
        var hash = WorldHash.Compute(world);

        // The template name covers the world and the schema/grant scripts: changing either produces a new
        // template, so a template built with old privileges or tables can never be reused.
        var key = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(hash + "\n" + SchemaFingerprint)))[..12];
        var name = DbName.Checked($"{_templatePrefix}{Slug(scenario.Id)}_{seed}_{key}");

        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);

        // Serialise builders of the same template across processes. Other templates build in parallel.
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended(@name, 0))", control))
        {
            lockCmd.Parameters.AddWithValue("name", name);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            var state = await ScalarAsync<string?>(control, "SELECT state FROM control.templates WHERE name = @name", name, ct);
            if (state == "ready")
            {
                return name;
            }

            // Not ready while we hold the lock: a previous builder failed or died. Start from scratch.
            await DropTemplateDatabaseAsync(name, ct);
            await using (var upsert = new NpgsqlCommand(
                """
                INSERT INTO control.templates (name, scenario_id, scenario_version, generator_version, seed, world_hash, state)
                VALUES (@name, @scenario, @version, @generator, @seed, @hash, 'building')
                ON CONFLICT (name) DO UPDATE SET state = 'building', created_at = now(), ready_at = NULL
                """, control))
            {
                upsert.Parameters.AddWithValue("name", name);
                upsert.Parameters.AddWithValue("scenario", scenario.Id);
                upsert.Parameters.AddWithValue("version", scenario.Version);
                upsert.Parameters.AddWithValue("generator", WorldGenerator.Version);
                upsert.Parameters.AddWithValue("seed", seed);
                upsert.Parameters.AddWithValue("hash", hash);
                await upsert.ExecuteNonQueryAsync(ct);
            }

            try
            {
                await BuildTemplateAsync(name, world, ct);
            }
            catch (Exception e)
            {
                Log.TemplateFailed(_log, e, name);
                await DropTemplateDatabaseAsync(name, CancellationToken.None);
                await ExecAsync(control, "UPDATE control.templates SET state = 'failed' WHERE name = @name", name, CancellationToken.None);
                throw;
            }

            await ExecAsync(control, "UPDATE control.templates SET state = 'ready', ready_at = now() WHERE name = @name", name, ct);
            Log.TemplateBuilt(_log, name, scenario.Id, seed, hash);
            return name;
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@name, 0))", control);
            unlock.Parameters.AddWithValue("name", name);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }

    private async Task BuildTemplateAsync(string name, Faultline.World.Model.GeneratedWorld world, CancellationToken ct)
    {
        await using (var admin = new NpgsqlConnection(options.ControlConnectionString))
        {
            await admin.OpenAsync(ct);
            await ExecAsync(admin, $"CREATE DATABASE {DbName.Quoted(name)} TEMPLATE template0 ENCODING 'UTF8' LOCALE 'C' LOCALE_PROVIDER builtin BUILTIN_LOCALE 'C.UTF-8'", ct);
            await ExecAsync(admin, $"REVOKE ALL ON DATABASE {DbName.Quoted(name)} FROM PUBLIC", ct);
        }

        // The builtin C.UTF-8 locale (Postgres 17+) is part of Postgres itself: sorting is by code point and
        // case mapping (ILIKE on "č") is full Unicode, the same on every server whatever its OS locales.
        // Pooling off: when this connection closes it must really close, or the template cannot be cloned.
        await using (var conn = new NpgsqlConnection(options.ConnectionString(name, pooling: false)))
        {
            await conn.OpenAsync(ct);
            await using (var tx = await conn.BeginTransactionAsync(ct))
            {
                await ExecAsync(conn, SqlScript("run-schema.sql"), ct);
                await WorldLoader.LoadAsync(conn, world, ct);
                await ExecAsync(conn, SqlScript("run-finalize.sql"), ct);
                await tx.CommitAsync(ct);
            }

            // A template is copied many times; freezing its rows once avoids wraparound vacuum work in every copy.
            await ExecAsync(conn, "VACUUM (FREEZE, ANALYZE)", ct);
        }

        await using (var admin = new NpgsqlConnection(options.ControlConnectionString))
        {
            await admin.OpenAsync(ct);
            await ExecAsync(admin, $"ALTER DATABASE {DbName.Quoted(name)} WITH ALLOW_CONNECTIONS false IS_TEMPLATE true", ct);
        }
    }

    private async Task DropTemplateDatabaseAsync(string name, CancellationToken ct)
    {
        await using var admin = new NpgsqlConnection(options.ControlConnectionString);
        await admin.OpenAsync(ct);
        if (!await ExistsAsync(admin, "SELECT 1 FROM pg_database WHERE datname = @name", name, ct))
        {
            return;
        }

        await ExecAsync(admin, $"ALTER DATABASE {DbName.Quoted(name)} WITH IS_TEMPLATE false", ct);
        await ExecAsync(admin, $"DROP DATABASE IF EXISTS {DbName.Quoted(name)} WITH (FORCE)", ct);
    }

    // ------------------------------------------------------------------ runs

    /// <summary>Hook for tests: runs after the database is cloned and before the run is marked ready.</summary>
    internal Func<RunHandle, CancellationToken, Task>? AfterCloneForTesting { get; set; }

    public async Task<RunHandle> CreateRunAsync(string scenarioId, long seed, TimeSpan? lease = null, CancellationToken ct = default)
    {
        if (seed < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seed), "Seeds are non-negative.");
        }

        var scenario = ScenarioCatalog.Get(scenarioId);
        var template = await EnsureTemplateAsync(scenario, seed, ct);
        var world = WorldGenerator.Generate(scenario, seed);
        var runId = Guid.CreateVersion7();
        var database = DbName.Checked(_runPrefix + runId.ToString("N"));
        var token = NewToken();

        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);

        // Leases are measured with the database clock only (see control.resolve_run).
        DateTimeOffset leaseExpiresAt;

        // Step 1: claim capacity and record the run before any database exists. The advisory lock makes
        // the count-then-insert atomic across concurrent runners, so the limit cannot be overshot.
        await using (var tx = await control.BeginTransactionAsync(ct))
        {
            await ExecAsync(control, $"SELECT pg_advisory_xact_lock({CapacityLockKey})", ct);
            // Count every run whose database may still exist, failed ones included: their database is only
            // gone once dropped_at is set.
            var active = await ScalarAsync<long>(control, "SELECT count(*) FROM control.runs WHERE dropped_at IS NULL", null, ct);
            if (active >= options.MaxActiveRuns)
            {
                throw new RunCapacityExceededException(options.MaxActiveRuns);
            }

            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO control.runs (run_id, scenario_id, scenario_version, seed, template_name, database_name, token_hash, task, state, lease_expires_at)
                VALUES (@id, @scenario, @version, @seed, @template, @database, @hash, @task, 'provisioning', now() + @lease)
                RETURNING lease_expires_at
                """, control);
            insert.Parameters.AddWithValue("id", runId);
            insert.Parameters.AddWithValue("scenario", scenario.Id);
            insert.Parameters.AddWithValue("version", scenario.Version);
            insert.Parameters.AddWithValue("seed", seed);
            insert.Parameters.AddWithValue("template", template);
            insert.Parameters.AddWithValue("database", database);
            insert.Parameters.AddWithValue("hash", HashToken(token));
            insert.Parameters.AddWithValue("task", world.Task.Text);
            insert.Parameters.AddWithValue("lease", lease ?? options.RunLease);
            leaseExpiresAt = new DateTimeOffset((DateTime)(await insert.ExecuteScalarAsync(ct))!, TimeSpan.Zero); // timestamptz arrives as a UTC DateTime
            await tx.CommitAsync(ct);
        }

        var handle = new RunHandle(runId, scenario.Id, seed, database, token, world.Task.Text, leaseExpiresAt);
        try
        {
            // Step 2: clone. Database-level privileges and limits live in pg_database, which a template
            // does not carry over, so they are set on every copy.
            await ExecAsync(control, $"CREATE DATABASE {DbName.Quoted(database)} TEMPLATE {DbName.Quoted(template)}", ct);
            await ExecAsync(control, $"REVOKE ALL ON DATABASE {DbName.Quoted(database)} FROM PUBLIC", ct);
            await ExecAsync(control, $"GRANT CONNECT ON DATABASE {DbName.Quoted(database)} TO faultline_sandbox, faultline_verifier", ct);
            await ExecAsync(control, $"ALTER DATABASE {DbName.Quoted(database)} WITH CONNECTION LIMIT {options.RunConnectionLimit}", ct);

            if (AfterCloneForTesting is { } hook)
            {
                await hook(handle, ct);
            }

            // Step 3: open the run.
            await using var ready = new NpgsqlCommand("UPDATE control.runs SET state = 'ready' WHERE run_id = @id AND state = 'provisioning'", control);
            ready.Parameters.AddWithValue("id", runId);
            if (await ready.ExecuteNonQueryAsync(ct) != 1)
            {
                throw new InvalidOperationException($"Run {runId} left provisioning before it was ready (swept as stale?).");
            }
        }
        catch (Exception e)
        {
            Log.RunProvisioningFailed(_log, e, runId, database);
            await FailAndDropAsync(runId, database, e.Message);
            throw;
        }

        Log.RunReady(_log, runId, scenario.Id, seed, database, leaseExpiresAt);
        return handle;
    }

    /// <summary>Drops a run's database. The run row is kept for its history.</summary>
    public async Task DropRunAsync(Guid runId, CancellationToken ct = default)
    {
        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);
        var database = await ScalarAsync<string?>(control, "SELECT database_name FROM control.runs WHERE run_id = @name", runId, ct)
            ?? throw new KeyNotFoundException($"Unknown run {runId}.");
        await ExecAsync(control, $"DROP DATABASE IF EXISTS {DbName.Quoted(database)} WITH (FORCE)", ct);
        await using var update = new NpgsqlCommand(
            "UPDATE control.runs SET state = CASE WHEN state = 'failed' THEN 'failed' ELSE 'dropped' END, dropped_at = now(), finished_at = coalesce(finished_at, now()) WHERE run_id = @id", control);
        update.Parameters.AddWithValue("id", runId);
        await update.ExecuteNonQueryAsync(ct);
        Log.RunDropped(_log, runId, database);
    }

    public async Task<IReadOnlyList<RunInfo>> ListRunsAsync(bool includeFinished = false, CancellationToken ct = default)
    {
        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(
            $"""
            SELECT run_id, scenario_id, seed, database_name, state, created_at, lease_expires_at, error
            FROM control.runs
            {(includeFinished ? "" : "WHERE dropped_at IS NULL")}
            ORDER BY created_at
            """, control);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var runs = new List<RunInfo>();
        while (await reader.ReadAsync(ct))
        {
            runs.Add(new RunInfo(
                reader.GetGuid(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetString(4),
                reader.GetFieldValue<DateTimeOffset>(5), reader.GetFieldValue<DateTimeOffset>(6), reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return runs;
    }

    // ------------------------------------------------------------------ cleanup and recovery

    /// <summary>
    /// Recovers from crashes and enforces leases. Idempotent: run it on startup and periodically.
    /// <list type="number">
    /// <item>Open runs whose lease expired, and runs stuck in provisioning, become <c>failed</c>.</item>
    /// <item>Failed runs and frozen runs past retention lose their database.</item>
    /// <item>Run databases that no live run row claims (left by a crash) are dropped.</item>
    /// </list>
    /// </summary>
    public async Task<SweepResult> SweepAsync(CancellationToken ct = default)
    {
        await using var control = new NpgsqlConnection(options.ControlConnectionString);
        await control.OpenAsync(ct);

        await using var expire = new NpgsqlCommand(
            """
            UPDATE control.runs
            SET state = 'failed', finished_at = now(),
                error = coalesce(error || '; ', '') || CASE WHEN state = 'provisioning' THEN 'provisioning did not finish' ELSE 'lease expired' END
            WHERE (state = 'ready' AND lease_expires_at < now())
               OR (state = 'provisioning' AND (lease_expires_at < now() OR created_at < now() - @provisioning_timeout))
            """, control);
        expire.Parameters.AddWithValue("provisioning_timeout", options.ProvisioningTimeout);
        var expired = await expire.ExecuteNonQueryAsync(ct);

        var toDrop = new List<(Guid RunId, string Database)>();
        await using (var select = new NpgsqlCommand(
            """
            SELECT run_id, database_name FROM control.runs
            WHERE dropped_at IS NULL
              AND (state = 'failed' OR (state = 'frozen' AND finished_at < now() - @retention))
            """, control))
        {
            select.Parameters.AddWithValue("retention", options.FrozenRetention);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                toDrop.Add((reader.GetGuid(0), reader.GetString(1)));
            }
        }

        var dropped = 0;
        foreach (var (runId, database) in toDrop)
        {
            // One stuck database must not stop the sweep: log it, carry on, retry next sweep.
            try
            {
                await DropRunAsync(runId, ct);
                dropped++;
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
            {
                Log.SweepDropFailed(_log, e, database);
            }
        }

        var orphans = new List<string>();
        await using (var select = new NpgsqlCommand(
            """
            SELECT d.datname FROM pg_database d
            WHERE starts_with(d.datname, @prefix)
              AND NOT EXISTS (
                  SELECT 1 FROM control.runs r
                  WHERE r.database_name = d.datname AND r.state IN ('provisioning', 'ready', 'frozen'))
            ORDER BY d.datname
            """, control))
        {
            select.Parameters.AddWithValue("prefix", _runPrefix);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                orphans.Add(reader.GetString(0));
            }
        }

        var orphansDropped = 0;
        foreach (var database in orphans)
        {
            try
            {
                await ExecAsync(control, $"DROP DATABASE IF EXISTS {DbName.Quoted(database)} WITH (FORCE)", ct);
                orphansDropped++;
                Log.OrphanDropped(_log, database);
            }
            catch (NpgsqlException e)
            {
                Log.SweepDropFailed(_log, e, database);
            }
        }

        var result = new SweepResult(expired, dropped, orphansDropped);
        Log.SweepFinished(_log, result.ExpiredRuns, result.DroppedDatabases, result.OrphanDatabases);
        return result;
    }

    private async Task FailAndDropAsync(Guid runId, string database, string error)
    {
        try
        {
            await using var control = new NpgsqlConnection(options.ControlConnectionString);
            await control.OpenAsync();
            await ExecAsync(control, $"DROP DATABASE IF EXISTS {DbName.Quoted(database)} WITH (FORCE)", CancellationToken.None);
            await using var update = new NpgsqlCommand(
                "UPDATE control.runs SET state = 'failed', error = @error, finished_at = now(), dropped_at = now() WHERE run_id = @id", control);
            update.Parameters.AddWithValue("id", runId);
            update.Parameters.AddWithValue("error", error);
            await update.ExecuteNonQueryAsync();
        }
        catch (Exception cleanupError)
        {
            // The sweeper will find the run (stale provisioning) or the database (orphan) later.
            Log.RunCleanupFailed(_log, cleanupError, runId);
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A bearer token for one run. Only its SHA-256 hash is stored.</summary>
    private static string NewToken() => "flr_" + Base64Url(RandomNumberGenerator.GetBytes(32));

    public static byte[] HashToken(string token) => SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Slug(string scenarioId) =>
        new(scenarioId.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray());

    internal static string SqlScript(string name)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("." + name, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql, string name, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("name", name);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<bool> ExistsAsync(NpgsqlConnection conn, string sql, string name, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("name", name);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql, object? name, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        if (name is not null)
        {
            cmd.Parameters.AddWithValue("name", name);
        }

        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default! : (T)value;
    }
}
