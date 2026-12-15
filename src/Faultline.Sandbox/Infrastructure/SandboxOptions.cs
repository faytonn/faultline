namespace Faultline.Sandbox.Infrastructure;

public sealed class SandboxOptions
{
    public const string Section = "Faultline";

    /// <summary>
    /// Connection string for the sandbox role. Its Database is the control database; run databases use the
    /// same server and credentials with the run's database name.
    /// </summary>
    public string ConnectionString { get; set; } =
        "Host=127.0.0.1;Port=5440;Username=faultline_sandbox;Password=sandbox_dev;Database=faultline";

    /// <summary>Pool size per run database. Must stay below the run database's connection limit.</summary>
    public int RunPoolSize { get; set; } = 4;
}
