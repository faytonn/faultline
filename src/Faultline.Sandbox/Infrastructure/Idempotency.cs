using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Faultline.Sandbox.Infrastructure;

/// <summary>
/// Idempotency keys, as in payment APIs: the first call with a key does the work and stores its response;
/// any later call with the same key and the same request gets the stored response instead of acting again.
/// </summary>
/// <remarks>
/// <para>The key is inserted in the same transaction as the effect. Either both commit or neither does, so a
/// key can never exist for an effect that did not happen, and a failed attempt does not burn the key.</para>
/// <para>Concurrent calls with the same key: the second INSERT blocks on the first one's uncommitted unique
/// index entry. If the first commits, the second sees the conflict and returns the stored response; if
/// the first rolls back, the second proceeds. Exactly one of them performs the effect.</para>
/// </remarks>
public static class Idempotency
{
    public sealed record Claim(bool IsReplay, JsonElement? StoredResponse);

    public static string RequestHash(object request) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(request, ToolResults.Json))));

    public static async Task<Claim> ClaimAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, string tool, string requestHash, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
        {
            throw ToolException.Validation("idempotency_key must be 1 to 200 characters.");
        }

        await using (var insert = new NpgsqlCommand(
            "INSERT INTO sandbox.idempotency_keys (key, tool, request_hash) VALUES (@key, @tool, @hash) ON CONFLICT (key) DO NOTHING", conn, tx))
        {
            insert.Parameters.AddWithValue("key", key);
            insert.Parameters.AddWithValue("tool", tool);
            insert.Parameters.AddWithValue("hash", requestHash);
            if (await insert.ExecuteNonQueryAsync(ct) == 1)
            {
                return new Claim(false, null);
            }
        }

        await using var select = new NpgsqlCommand("SELECT tool, request_hash, response FROM sandbox.idempotency_keys WHERE key = @key", conn, tx);
        select.Parameters.AddWithValue("key", key);
        await using var reader = await select.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        if (reader.GetString(0) != tool || reader.GetString(1) != requestHash)
        {
            throw new ToolException("idempotency_key_reused", "This idempotency key was already used for a different request.");
        }

        return new Claim(true, JsonDocument.Parse(reader.GetString(2)).RootElement.Clone());
    }

    public static async Task StoreAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string key, object response, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("UPDATE sandbox.idempotency_keys SET response = @response WHERE key = @key", conn, tx);
        update.Parameters.AddWithValue("key", key);
        update.Parameters.Add(new NpgsqlParameter("response", NpgsqlTypes.NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(response, ToolResults.Json) });
        await update.ExecuteNonQueryAsync(ct);
    }
}
