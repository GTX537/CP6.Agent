using Npgsql;

namespace CP6.Agent.M0.FrameworkProbe;

internal sealed record Attempt(string Revision, int Number, string Provider, string Model, string State);

internal sealed class Checkpoint : IAsyncDisposable
{
    private const string Database = "cp6_agent_s2_test";
    private const string MigrationRole = "cp6_m003_b_migration";
    private const string RuntimeRole = "cp6_m003_b_runtime";
    private readonly NpgsqlDataSource source;

    private Checkpoint(NpgsqlDataSource source) => this.source = source;

    internal static string EnvironmentValue(string key) =>
        Environment.GetEnvironmentVariable(key) ?? throw new InvalidOperationException($"环境缺少 {key}。");

    internal static async Task<Checkpoint> Open(Guid run, bool migration = false)
    {
        var host = EnvironmentValue("CP6_AGENT_PROBE_HOST");
        if (host != "/srv/cp6/artifacts/cp6-agent/m0-03/b/socket-runtime"
            || EnvironmentValue("CP6_AGENT_PROBE_DATABASE") != Database)
        {
            throw new InvalidOperationException("仅允许线 B 专用 PostgreSQL 测试库。");
        }

        var role = migration ? MigrationRole : RuntimeRole;
        var options = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = 5432,
            Database = Database,
            Username = role,
            Password = (await File.ReadAllTextAsync(
                Path.Combine(EnvironmentValue("CP6_AGENT_PROBE_SECRETS"), role))).TrimEnd('\r', '\n'),
            SslMode = SslMode.Disable,
            SearchPath = Schema(run),
            CommandTimeout = 8
        };
        var db = new Checkpoint(NpgsqlDataSource.Create(options.ConnectionString));
        try
        {
            await using var command = db.source.CreateCommand("""
                SELECT pg_catalog.shobj_description(oid, 'pg_database')
                FROM pg_catalog.pg_database WHERE datname = current_database()
                """);
            if (await command.ExecuteScalarAsync() is not "cp6-agent-m0-03-b-runtime")
            {
                throw new InvalidOperationException("PostgreSQL 测试库标记不符。");
            }

            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    private static string Schema(Guid run) => $"m003_b_{run:N}";

    internal async Task Create(Guid run)
    {
        var schema = Schema(run);
        await using var command = source.CreateCommand($"""
            CREATE SCHEMA {schema};
            CREATE TABLE checkpoint (
                revision text NOT NULL,
                attempt int NOT NULL CHECK (attempt > 0),
                provider text NOT NULL,
                model text NOT NULL,
                active boolean NOT NULL DEFAULT true,
                state text NOT NULL DEFAULT 'prepared'
                    CHECK (state IN ('prepared', 'sent', 'candidate', 'adopted')),
                payload jsonb,
                PRIMARY KEY (revision, attempt)
            );
            CREATE UNIQUE INDEX one_active_attempt ON checkpoint(revision) WHERE active;
            CREATE TABLE adoption (
                revision text PRIMARY KEY,
                attempt int NOT NULL,
                payload jsonb NOT NULL,
                FOREIGN KEY (revision, attempt) REFERENCES checkpoint (revision, attempt)
            );
            CREATE TABLE trace (
                sequence bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                revision text NOT NULL,
                attempt int NOT NULL,
                event text NOT NULL,
                detail text NOT NULL,
                process int NOT NULL
            );
            GRANT USAGE ON SCHEMA {schema} TO {RuntimeRole};
            GRANT SELECT, INSERT, UPDATE ON checkpoint TO {RuntimeRole};
            GRANT SELECT, INSERT ON adoption, trace TO {RuntimeRole};
            """);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task Drop(Guid run)
    {
        await using var command = source.CreateCommand($"DROP SCHEMA IF EXISTS {Schema(run)} CASCADE");
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<bool> Exists(Guid run)
    {
        await using var command = Command(
            "SELECT EXISTS (SELECT FROM pg_catalog.pg_namespace WHERE nspname = $1)", Schema(run));
        return await command.ExecuteScalarAsync() is true;
    }

    internal async Task<Attempt> Prepare(string revision, string provider, string model)
    {
        await using var command = Command("""
            INSERT INTO checkpoint (revision, attempt, provider, model) VALUES ($1, 1, $2, $3)
            """, revision, provider, model);
        await command.ExecuteNonQueryAsync();
        return new Attempt(revision, 1, provider, model, "prepared");
    }

    internal async Task<Attempt> Current(string revision)
    {
        await using var command = Command("""
            SELECT attempt, provider, model, state FROM checkpoint WHERE revision = $1 AND active
            """, revision);
        await using var reader = await command.ExecuteReaderAsync();
        if (!await reader.ReadAsync())
        {
            throw new InvalidOperationException($"找不到检查点 {revision}。");
        }

        return new Attempt(revision, reader.GetInt32(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
    }

    internal async Task<Attempt> Retry(Attempt prior, string provider, string model)
    {
        await using var command = Command("""
            WITH retired AS (
                UPDATE checkpoint SET active = false
                WHERE revision = $1 AND attempt = $2 AND active AND state = 'sent'
                RETURNING revision, attempt
            )
            INSERT INTO checkpoint (revision, attempt, provider, model)
            SELECT revision, attempt + 1, $3, $4 FROM retired
            RETURNING attempt
            """, prior.Revision, prior.Number, provider, model);
        if (await command.ExecuteScalarAsync() is not int attempt)
        {
            throw new InvalidOperationException($"检查点拒绝重试 {prior.Revision}/{prior.Number}。");
        }

        return new Attempt(prior.Revision, attempt, provider, model, "prepared");
    }

    internal async Task<bool> PermitDispatch(Attempt attempt, string provider, string requestedModel)
    {
        await using var command = Command("""
            UPDATE checkpoint SET state = 'sent'
            WHERE revision = $1 AND attempt = $2 AND provider = $3 AND model = $4
              AND active AND state = 'prepared'
            """, attempt.Revision, attempt.Number, provider, requestedModel);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    internal async Task<bool> StoreCandidate(Attempt attempt, string payload)
    {
        await using var command = Command("""
            UPDATE checkpoint SET state = 'candidate', payload = $3::jsonb
            WHERE revision = $1 AND attempt = $2 AND active AND state = 'sent'
            """, attempt.Revision, attempt.Number, payload);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    internal async Task<bool> Adopt(Attempt attempt)
    {
        await using var command = Command("""
            WITH chosen AS (
                UPDATE checkpoint SET state = 'adopted'
                WHERE revision = $1 AND attempt = $2 AND active AND state = 'candidate'
                RETURNING revision, attempt, payload
            )
            INSERT INTO adoption (revision, attempt, payload)
            SELECT revision, attempt, payload FROM chosen
            """, attempt.Revision, attempt.Number);
        return await command.ExecuteNonQueryAsync() == 1;
    }

    internal async Task Trace(Attempt attempt, string name, string detail = "")
    {
        await using var command = Command("""
            INSERT INTO trace (revision, attempt, event, detail, process) VALUES ($1, $2, $3, $4, $5)
            """, attempt.Revision, attempt.Number, name, detail, Environment.ProcessId);
        await command.ExecuteNonQueryAsync();
    }

    internal async Task<TraceRow[]> ReadTrace()
    {
        await using var command = source.CreateCommand("""
            SELECT revision, attempt, event, detail, process FROM trace ORDER BY sequence
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<TraceRow>();
        while (await reader.ReadAsync())
        {
            result.Add(new TraceRow(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt32(4)));
        }

        return result.ToArray();
    }

    internal async Task<AdoptionRow[]> ReadAdoptions()
    {
        await using var command = source.CreateCommand("""
            SELECT a.revision, a.attempt, c.provider, a.payload::text
            FROM adoption a JOIN checkpoint c USING (revision, attempt)
            ORDER BY a.revision
            """);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<AdoptionRow>();
        while (await reader.ReadAsync())
        {
            result.Add(new AdoptionRow(reader.GetString(0), reader.GetInt32(1),
                reader.GetString(2), reader.GetString(3)));
        }

        return result.ToArray();
    }

    private NpgsqlCommand Command(string sql, params object[] values)
    {
        var command = source.CreateCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        }

        return command;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}

internal sealed record TraceRow(string Revision, int Attempt, string Event, string Detail, int Process);
internal sealed record AdoptionRow(string Revision, int Attempt, string Provider, string Payload);
