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
    private readonly ConcurrentDictionary<string, NpgsqlDataSource> _pools = new(StringComparer.Ordinal);

    public NpgsqlDataSource Control { get; } = NpgsqlDataSource.Create(options.Value.ConnectionString);

    public async Task<(TenantStatus Status, RunTenant? Tenant)> ResolveAsync(string token, CancellationToken ct)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        await using var cmd = Control.CreateCommand("SELECT run_id, database_name, state, lease_expires_at FROM control.resolve_run(@hash)");
        cmd.Parameters.AddWithValue("hash", hash);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return (TenantStatus.Unknown, null);
        }

        var runId = reader.GetGuid(0);
        var database = reader.GetString(1);
        var state = reader.GetString(2);
        var lease = reader.GetFieldValue<DateTimeOffset>(3);
        if (state != "ready" || lease <= DateTimeOffset.UtcNow)
        {
            await EvictAsync(database);
            return (TenantStatus.Closed, null);
        }

        var pool = _pools.GetOrAdd(database, db => NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(options.Value.ConnectionString)
            {
                Database = db,
                MaxPoolSize = options.Value.RunPoolSize,
                ConnectionIdleLifetime = 60,
            }.ConnectionString));
        return (TenantStatus.Ok, new RunTenant(runId, database, pool));
    }

    public async Task EvictAsync(string database)
    {
        if (_pools.TryRemove(database, out var pool))
        {
            await pool.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var pool in _pools.Values)
        {
            await pool.DisposeAsync();
        }

        await Control.DisposeAsync();
    }
}
