using ConfigurationService.Domain.Ports;
using ConfigurationService.Domain.Registry;
using ConfigurationService.Domain.Retention;
using ConfigurationService.Persistence.PostgreSql;
using Npgsql;

namespace ConfigurationService.Api.Jobs;

/// <summary>
/// Job entry points (same image, ADR-0001): <c>--job migrate|retention|registry-sync|rotate-epoch</c>. Each runs once and exits (0 = ok, 1 = failed, 2 = bad usage).
/// Each job uses only its own connection string: migrate (schema owner), retention (retention role), registry-sync and rotate-epoch (API role).
/// <c>registry-sync --force</c> skips the mass-deactivation guard. <c>rotate-epoch</c> is run after restoring a database backup (see README, "Operations runbook").
/// Logs carry counts and outcomes only; the one exception is a failed migration data check, which names the keys to fix (ADR-0004).
/// </summary>
public static class JobRunner
{
    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        var name = args.SkipWhile(a => a != "--job").Skip(1).FirstOrDefault();
        var builder = Host.CreateApplicationBuilder(args);
        using var host = builder.Build();
        var config = host.Services.GetRequiredService<IConfiguration>();
        var log = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Job");

        try
        {
            switch (name)
            {
                case "migrate":
                {
                    await using var ds = NpgsqlDataSource.Create(Conn(config, "Migrations"));
                    var applied = await MigrationRunner.MigrateAsync(ds, ct);
                    log.LogInformation("Migration job finished: {Applied} migration(s) applied.", applied);
                    return 0;
                }
                case "retention":
                {
                    await using var ds = NpgsqlDataSource.Create(Conn(config, "Retention"));
                    var job = new RetentionJob(new PostgreSqlHistoryRetentionStore(ds), new PostgreSqlJobLock(ds), new SystemClock(),
                        config.GetSection("Retention").Get<RetentionOptions>());
                    var result = await job.RunAsync(ct);
                    log.LogInformation("Retention job finished: ran={Ran} deleted={Deleted} durationMs={Duration}.", result.Ran, result.DeletedChangeSets, (long)result.Duration.TotalMilliseconds);
                    return 0;
                }
                case "registry-sync":
                {
                    await using var ds = NpgsqlDataSource.Create(Conn(config, "Configuration"));
                    var opts = config.GetSection(KeycloakSyncOptions.Section).Get<KeycloakSyncOptions>() ?? new KeycloakSyncOptions();
                    if (string.IsNullOrWhiteSpace(opts.Authority)) opts.Authority = config["Authentication:Authority"] ?? "";
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                    var store = new PostgreSqlStore(ds);
                    var sync = new RegistrySyncService(store, new KeycloakRegistrySource(http, opts), store, new PostgreSqlJobLock(ds), new SystemClock(),
                        config.GetSection("RegistrySync").Get<RegistrySyncOptions>());
                    var force = args.Contains("--force");
                    var result = await sync.RunAsync(force, ct);
                    log.LogInformation("Registry sync finished: ran={Ran} succeeded={Succeeded} tenants={Tenants} applications={Applications} serviceAccounts={Accounts} deactivated={Deactivated} error={Error} conflicts={Conflicts}.",
                        result.Ran, result.Succeeded, result.Tenants, result.Applications, result.ServiceAccounts, result.Deactivated, result.ErrorCode, result.Conflicts?.Count ?? 0);
                    if (result.FailureType is not null)
                        log.LogError("Registry sync failed ({ErrorType}): {Detail}", result.FailureType, result.FailureDetail ?? "message withheld");
                    if (result.ErrorCode is "mass_deactivation_blocked" or "empty_source")
                        log.LogWarning("Registry sync blocked by the deactivation guard ({Error}); nothing was written. Entity types over their threshold: {EntityTypes}; would deactivate {WouldDeactivate}. Re-run with --force only if the loss is real.",
                            result.ErrorCode, result.BlockedEntityTypes is { Count: > 0 } t ? string.Join(",", t) : "(empty source)", result.Deactivated);
                    return result.Succeeded || !result.Ran ? 0 : 1;
                }
                case "rotate-epoch":
                {
                    await using var ds = NpgsqlDataSource.Create(Conn(config, "Configuration"));
                    var rev = await EpochRotation.RotateAsync(ds, ct);
                    log.LogInformation("Revision epoch rotated; revision number stays {Number}. Clients will refetch their snapshot.", rev.Number);
                    return 0;
                }
                default:
                    log.LogError("Unknown job. Use --job migrate, retention, registry-sync or rotate-epoch.");
                    return 2;
            }
        }
        catch (MigrationCheckException e)
        {
            // Written by the migration itself for the operator: key names and counts, never values.
            log.LogError("Job {Job} failed: {Detail}", name, e.Message);
            return 1;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Type only: messages may carry provider details.
            log.LogError("Job {Job} failed ({ErrorType}).", name, e.GetType().Name);
            return 1;
        }
    }

    private static string Conn(IConfiguration c, string name) =>
        c.GetConnectionString(name) ?? throw new InvalidOperationException($"ConnectionStrings:{name} is required for this job.");
}
