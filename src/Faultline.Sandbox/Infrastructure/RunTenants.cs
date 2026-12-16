using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>The run a request belongs to, resolved from its bearer token.</summary>
public sealed record RunTenant(Guid RunId, string DatabaseName, NpgsqlDataSource DataSource);

public enum TenantStatus
{
    Ok,
    Unknown,
    Closed,
}

/// <summary>
/// Resolves run tokens and owns one small connection pool per open run database.
/// </summary>
/// <remarks>
/// The sandbox never reads <c>control.runs</c> directly: it calls <c>control.resolve_run</c>, a SECURITY
/// DEFINER function that answers for one token hash at a time. A bug here can therefore not list other
/// runs. Tokens are compared by SHA-256 hash; the plain token is never stored.
/// </remarks>
public sealed class RunTenants(IOptions<SandboxOptions> options) : IAsyncDisposable
{
    private static readonly TimeSpan IdlePoolLifetime = TimeSpan.FromMinutes(10);

    // Lazy, so that two concurrent first requests for a run create one pool, not one each (GetOrAdd may run
    // its factory twice). LastUsed lets idle pools of finished runs be removed without anyone asking.
    private readonly ConcurrentDictionary<string, PoolEntry> _pools = new(StringComparer.Ordinal);
    private long _nextIdleSweepTicks;

    private sealed class PoolEntry(Lazy<NpgsqlDataSource> pool)
    {
        public Lazy<NpgsqlDataSource> Pool { get; } = pool;

        public long LastUsedTicks { get; set; } = Environment.TickCount64;
    }

    public NpgsqlDataSource Control { get; } = NpgsqlDataSource.Create(options.Value.ConnectionString);

    public async Task<(TenantStatus Status, RunTenant? Tenant)> ResolveAsync(string token, CancellationToken ct)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        await using var cmd = Control.CreateCommand("SELECT run_id, database_name, is_open FROM control.resolve_run(@hash)");
        cmd.Parameters.AddWithValue("hash", hash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return (TenantStatus.Unknown, null);
        }

        var runId = reader.GetGuid(0);
        var database = reader.GetString(1);
        if (!reader.GetBoolean(2))
        {
            await EvictAsync(database);
            return (TenantStatus.Closed, null);
        }

        var entry = _pools.GetOrAdd(database, db => new PoolEntry(new Lazy<NpgsqlDataSource>(() => NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
            {
                Database = db,
                MaxPoolSize = options.Value.RunPoolSize,
                ConnectionIdleLifetime = 60,
            }.ConnectionString))));
        entry.LastUsedTicks = Environment.TickCount64;
        await EvictIdleAsync();
        return (TenantStatus.Ok, new RunTenant(runId, database, entry.Pool.Value));
    }

    public async Task EvictAsync(string database)
    {
        if (_pools.TryRemove(database, out var entry) && entry.Pool.IsValueCreated)
        {
            await entry.Pool.Value.DisposeAsync();
        }
    }

    /// <summary>At most once a minute: drop pools not used for <see cref="IdlePoolLifetime"/> (runs that ended or were abandoned).</summary>
    private async Task EvictIdleAsync()
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextIdleSweepTicks);
        if (now < next || Interlocked.CompareExchange(ref _nextIdleSweepTicks, now + 60_000, next) != next)
        {
            return;
        }

        foreach (var (database, entry) in _pools)
        {
            if (now - entry.LastUsedTicks > IdlePoolLifetime.TotalMilliseconds)
            {
                await EvictAsync(database);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var entry in _pools.Values.Where(e => e.Pool.IsValueCreated))
        {
            await entry.Pool.Value.DisposeAsync();
        }

        await Control.DisposeAsync();
    }
}
