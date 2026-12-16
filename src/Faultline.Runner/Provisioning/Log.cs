using Microsoft.Extensions.Logging;

namespace Faultline.Runner.Provisioning;

/// <summary>
/// Source-generated log messages: the template is parsed at compile time, every message has a stable
/// event id, and nothing is formatted when the level is disabled.
/// </summary>
internal static partial class Log
{
    [LoggerMessage(1001, LogLevel.Information, "Applied control migration {Migration}")]
    public static partial void MigrationApplied(ILogger logger, string migration);

    [LoggerMessage(1101, LogLevel.Information, "Built template {Template} for {Scenario} seed {Seed} (world {WorldHash})")]
    public static partial void TemplateBuilt(ILogger logger, string template, string scenario, long seed, string worldHash);

    [LoggerMessage(1102, LogLevel.Error, "Building template {Template} failed")]
    public static partial void TemplateFailed(ILogger logger, Exception exception, string template);

    [LoggerMessage(1201, LogLevel.Information, "Run {RunId} ready: {Scenario} seed {Seed}, database {Database}, lease until {LeaseExpiresAt}")]
    public static partial void RunReady(ILogger logger, Guid runId, string scenario, long seed, string database, DateTimeOffset leaseExpiresAt);

    [LoggerMessage(1202, LogLevel.Error, "Provisioning run {RunId} failed; cleaning up {Database}")]
    public static partial void RunProvisioningFailed(ILogger logger, Exception exception, Guid runId, string database);

    [LoggerMessage(1203, LogLevel.Error, "Cleanup of failed run {RunId} did not finish; the sweeper will retry")]
    public static partial void RunCleanupFailed(ILogger logger, Exception exception, Guid runId);

    [LoggerMessage(1204, LogLevel.Information, "Dropped run {RunId} ({Database})")]
    public static partial void RunDropped(ILogger logger, Guid runId, string database);

    [LoggerMessage(1301, LogLevel.Warning, "Dropped orphan run database {Database}")]
    public static partial void OrphanDropped(ILogger logger, string database);

    [LoggerMessage(1303, LogLevel.Error, "Sweep could not drop {Database}; it will be retried by the next sweep")]
    public static partial void SweepDropFailed(ILogger logger, Exception exception, string database);

    [LoggerMessage(1302, LogLevel.Information, "Sweep finished: {Expired} runs expired, {Dropped} run databases dropped, {Orphans} orphans removed")]
    public static partial void SweepFinished(ILogger logger, int expired, int dropped, int orphans);
}
