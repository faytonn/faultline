using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Faultline.World.Model;

namespace Faultline.World;

/// <summary>
/// A SHA-256 fingerprint of a generated world. Two worlds are identical if and only if their hashes match
/// (up to hash collisions). Used by tests to prove determinism, and in template database names so that a
/// template can never be reused for a world that differs from it.
/// </summary>
public static class WorldHash
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Canonical JSON: records serialise their properties in declaration order, lists in list order.</summary>
    public static string CanonicalJson(GeneratedWorld world) => JsonSerializer.Serialize(world, Options);

    public static string Compute(GeneratedWorld world) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(world, Options)));
}
