using System.Reflection;
using ConfigurationService.Domain.Model;
using ConfigurationService.Domain.Ports;
using Npgsql;

namespace ConfigurationService.Persistence.PostgreSql;

/// <summary>
/// A migration refused to run because of existing data. Raised for SQLSTATE <c>CS005</c> only, which the SQL uses for messages it wrote itself
/// (key names and counts, never values), so the message is safe to show to the operator.
/// </summary>
public sealed class MigrationCheckException(string message, Exception inner) : Exception(message, inner);

/// <summary>Applies embedded forward-only SQL migrations in name order. Run from an init container or Job, never by API replicas.</summary>
public static class MigrationRunner
{
    private const string CheckFailedSqlState = "CS005";

    public static async Task<int> MigrateAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(727001)", conn)) await lockCmd.ExecuteNonQueryAsync(ct);
        try
        {
            await using (var c = new NpgsqlCommand("CREATE TABLE IF NOT EXISTS public.schema_migrations (name text PRIMARY KEY, applied_utc timestamptz NOT NULL DEFAULT now())", conn))
                await c.ExecuteNonQueryAsync(ct);

            var assembly = Assembly.GetExecutingAssembly();
            var applied = 0;
            foreach (var res in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).OrderBy(n => n, StringComparer.Ordinal))
            {
                var name = res[(res.LastIndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..];
                await using (var chk = new NpgsqlCommand("SELECT 1 FROM public.schema_migrations WHERE name = @n", conn))
                {
                    chk.Parameters.AddWithValue("n", name);
                    if (await chk.ExecuteScalarAsync(ct) is not null) continue;
                }
                using var reader = new StreamReader(assembly.GetManifestResourceStream(res)!);
                var sql = await reader.ReadToEndAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(ct);
                try
                {
                    await using var run = new NpgsqlCommand(sql, conn, tx);
                    await run.ExecuteNonQueryAsync(ct);
                }
                catch (PostgresException e) when (e.SqlState == CheckFailedSqlState) { throw new MigrationCheckException(e.MessageText, e); }
                await using (var rec = new NpgsqlCommand("INSERT INTO public.schema_migrations (name) VALUES (@n)", conn, tx))
                {
                    rec.Parameters.AddWithValue("n", name);
                    await rec.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                applied++;
            }
            return applied;
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(727001)", conn);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}

/// <summary>
/// Gives the revision counter a new epoch (ADR-0003: "epoch changes if the database is restored"). A restore brings back the epoch stored in the backup,
/// so it does NOT change by itself; the operator runs this after every restore. Needs only the API role (UPDATE on config.config_revision) and takes
/// the same row lock as writers, so it is safe to run while replicas are serving.
/// </summary>
public static class EpochRotation
{
    public static async Task<Revision> RotateAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("UPDATE config.config_revision SET epoch = gen_random_uuid() WHERE id = 1 RETURNING epoch, revision");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The revision row is missing; has the schema been migrated?");
        return new Revision(r.GetGuid(0), r.GetInt64(1));
    }
}

/// <summary>Advisory-lock implementation of <see cref="IJobLock"/> (session-level, on a dedicated connection).</summary>
public sealed class PostgreSqlJobLock(NpgsqlDataSource dataSource) : IJobLock
{
    public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default)
    {
        var conn = await dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(hashtextextended(@n, 0))", conn);
        cmd.Parameters.AddWithValue("n", "configuration-service:" + name);
        if ((bool)(await cmd.ExecuteScalarAsync(ct))!) return new Handle(conn, name);
        await conn.DisposeAsync();
        return null;
    }

    private sealed class Handle(NpgsqlConnection conn, string name) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended(@n, 0))", conn);
                cmd.Parameters.AddWithValue("n", "configuration-service:" + name);
                await cmd.ExecuteScalarAsync();
            }
            finally { await conn.DisposeAsync(); }
        }
    }
}

/// <summary>History pruning with its own data source (retention role: SELECT/DELETE on change_set only).</summary>
public sealed class PostgreSqlHistoryRetentionStore(NpgsqlDataSource dataSource) : IHistoryRetentionStore
{
    public async Task<IReadOnlyList<Guid>> ListExpiredChangeSetIdsAsync(DateTime createdBeforeUtc, int batchSize, CancellationToken ct = default)
    {
        await using var cmd = dataSource.CreateCommand("SELECT id FROM config.change_set WHERE created_utc < @c ORDER BY created_utc LIMIT @n");
        cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlTypes.NpgsqlDbType.TimestampTz) { Value = DateTime.SpecifyKind(createdBeforeUtc, DateTimeKind.Utc) });
        cmd.Parameters.AddWithValue("n", batchSize);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        var ids = new List<Guid>();
        while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
        return ids;
    }

    public async Task<bool> DeleteChangeSetAsync(Guid id, CancellationToken ct = default)
    {
        // One statement = one transaction: the change set and its operations (cascade) go together.
        await using var cmd = dataSource.CreateCommand("DELETE FROM config.change_set WHERE id = @id");
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }
}
