using System.Text.Json;
using Faultline.Runner.Provisioning;
using Faultline.Sandbox;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Faultline.Tests.Infrastructure.FaultlineFixture))]

namespace Faultline.Tests.Infrastructure;

/// <summary>
/// One Postgres container (the same image as Docker Compose) and one in-process sandbox for the whole
/// test assembly. Tests that need their own control database get an isolated provisioner with its own
/// database prefix, so they never see or sweep each other's runs.
/// </summary>
public sealed class FaultlineFixture : IAsyncLifetime
{
    public const string SandboxPassword = "sandbox_test";
    public const string VerifierPassword = "verifier_test";

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine")
        .WithUsername("faultline_admin")
        .WithPassword("admin_test")
        .WithDatabase("postgres")
        .WithCommand("-c", "max_connections=400")
        .Build();

    private WebApplication? _sandbox;

    public RunProvisioner Provisioner { get; private set; } = null!;

    public Uri McpUrl { get; private set; } = null!;

    public string AdminConnectionString => _postgres.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        Provisioner = CreateProvisioner("fl", "faultline");
        await Provisioner.BootstrapAsync();

        _sandbox = SandboxApp.Build([], builder =>
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Configuration["Faultline:ConnectionString"] = ConnectionString("faultline_sandbox", SandboxPassword, "faultline");
            builder.Logging.ClearProviders();
        });
        await _sandbox.StartAsync();
        var address = _sandbox.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        McpUrl = new Uri(address + SandboxApp.McpPath);
    }

    public async ValueTask DisposeAsync()
    {
        if (_sandbox is not null)
        {
            await _sandbox.StopAsync();
            await _sandbox.DisposeAsync();
        }

        await _postgres.DisposeAsync();
    }

    /// <summary>A provisioner with its own control database and database prefix.</summary>
    public RunProvisioner CreateProvisioner(string prefix, string controlDatabase, Func<ProvisioningOptions, ProvisioningOptions>? configure = null)
    {
        var options = new ProvisioningOptions
        {
            AdminConnectionString = AdminConnectionString,
            ControlDatabase = controlDatabase,
            DatabasePrefix = prefix,
            SandboxRolePassword = SandboxPassword,
            VerifierRolePassword = VerifierPassword,
            MaxActiveRuns = 200,
        };
        return new RunProvisioner(configure?.Invoke(options) ?? options);
    }

    public async Task<RunProvisioner> CreateIsolatedProvisionerAsync(string prefix, Func<ProvisioningOptions, ProvisioningOptions>? configure = null)
    {
        var provisioner = CreateProvisioner(prefix, "faultline_" + prefix, configure);
        await provisioner.BootstrapAsync();
        return provisioner;
    }

    public string ConnectionString(string user, string password, string database) =>
        new NpgsqlConnectionStringBuilder(AdminConnectionString) { Username = user, Password = password, Database = database }.ConnectionString;

    public async Task<NpgsqlConnection> OpenAdminAsync(string database)
    {
        var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AdminConnectionString) { Database = database }.ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task<T> ScalarAsync<T>(string database, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await OpenAdminAsync(database);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters)
        {
            cmd.Parameters.AddWithValue(name, value);
        }

        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<McpClient> ConnectAsync(string token)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = McpUrl,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        });
        return await McpClient.CreateAsync(transport);
    }
}

/// <summary>Calls a tool with arguments given as an anonymous object and returns its JSON body.</summary>
public static class McpTestExtensions
{
    public static async Task<ToolOutcome> CallAsync(this McpClient client, string tool, object? arguments = null)
    {
        var args = new Dictionary<string, object?>();
        if (arguments is not null)
        {
            foreach (var property in JsonSerializer.SerializeToElement(arguments).EnumerateObject())
            {
                args[property.Name] = property.Value.Clone();
            }
        }

        var result = await client.CallToolAsync(tool, args);
        var text = string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        JsonElement body;
        try
        {
            body = result.StructuredContent ?? JsonDocument.Parse(text).RootElement.Clone();
        }
        catch (JsonException)
        {
            body = JsonSerializer.SerializeToElement(new { text });
        }

        return new ToolOutcome(result.IsError == true, body, text);
    }
}

public sealed record ToolOutcome(bool IsError, JsonElement Body, string Text)
{
    public string? ErrorCode => IsError && Body.TryGetProperty("error", out var e) && e.TryGetProperty("code", out var c) ? c.GetString() : null;

    public ToolOutcome EnsureOk() => IsError ? throw new Xunit.Sdk.XunitException("Tool call failed: " + Text) : this;
}
