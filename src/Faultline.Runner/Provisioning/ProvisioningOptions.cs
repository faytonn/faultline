using System.Text.RegularExpressions;
using Npgsql;

namespace Faultline.Runner.Provisioning;

/// <summary>Database settings for the runner. Defaults are for local development only.</summary>
public sealed record ProvisioningOptions
{
    /// <summary>Owner/admin connection to the server's maintenance database (usually <c>postgres</c>).</summary>
    public required string AdminConnectionString { get; init; }

    public string ControlDatabase { get; init; } = "faultline";

    /// <summary>
    /// Prefix of every template and run database this installation creates (<c>fl_tpl_*</c>, <c>fl_run_*</c>).
    /// Database names are global on a Postgres server, so two installations sharing a server must use
    /// different prefixes, or each one's sweeper would treat the other's databases as orphans.
    /// </summary>
    public string DatabasePrefix { get; init; } = "fl";

    public required string SandboxRolePassword { get; init; }

    public required string VerifierRolePassword { get; init; }

    /// <summary>Upper bound on runs that hold a database at the same time (provisioning, ready, frozen).</summary>
    public int MaxActiveRuns { get; init; } = 16;

    /// <summary>How long a run may stay open before the sweeper treats it as abandoned.</summary>
    public TimeSpan RunLease { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>A run stuck in provisioning for longer than this belonged to a runner that died.</summary>
    public TimeSpan ProvisioningTimeout { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a frozen run's database is kept for verification and inspection.</summary>
    public TimeSpan FrozenRetention { get; init; } = TimeSpan.FromHours(24);

    /// <summary>Per-database connection limit for run databases.</summary>
    public int RunConnectionLimit { get; init; } = 8;

    public static ProvisioningOptions FromEnvironment() => new()
    {
        AdminConnectionString = Env("FAULTLINE_ADMIN_CONNECTION",
            "Host=127.0.0.1;Port=5440;Username=faultline_admin;Password=faultline_dev;Database=postgres"),
        SandboxRolePassword = Env("FAULTLINE_SANDBOX_DB_PASSWORD", "sandbox_dev"),
        VerifierRolePassword = Env("FAULTLINE_VERIFIER_DB_PASSWORD", "verifier_dev"),
        MaxActiveRuns = int.Parse(Env("FAULTLINE_MAX_ACTIVE_RUNS", "16"), System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : fallback;

    internal string ConnectionString(string database, bool pooling = true) =>
        new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = database, Pooling = pooling }.ConnectionString;

    internal string ControlConnectionString => ConnectionString(ControlDatabase);
}

internal static partial class DbName
{
    /// <summary>
    /// Database names cannot be passed as query parameters in CREATE/DROP DATABASE, so every name is
    /// generated internally and checked against this pattern before it is put into SQL.
    /// </summary>
    public static string Checked(string name) =>
        SafeName().IsMatch(name) ? name : throw new ArgumentException($"Unsafe database name '{name}'.", nameof(name));

    public static string Quoted(string name) => "\"" + Checked(name) + "\"";

    /// <summary>1 to 8 lowercase letters or digits, so that generated names stay within Postgres's 63 characters.</summary>
    public static string Prefix(string prefix) =>
        SafePrefix().IsMatch(prefix) ? prefix : throw new ArgumentException($"Database prefix '{prefix}' must be 1 to 8 lowercase letters or digits, starting with a letter.", nameof(prefix));

    [GeneratedRegex("^[a-z][a-z0-9]{0,7}$")]
    private static partial Regex SafePrefix();

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$")]
    private static partial Regex SafeName();
}
