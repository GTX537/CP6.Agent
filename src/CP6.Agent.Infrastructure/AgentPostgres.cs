using Npgsql;

namespace CP6.Agent.Infrastructure;

public sealed class AgentPostgres : IAsyncDisposable
{
    private readonly NpgsqlDataSource source;
    private readonly string databaseMarker;

    public AgentPostgres(NpgsqlConnectionStringBuilder settings, string databaseMarker)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseMarker);
        this.databaseMarker = databaseMarker;
        source = NpgsqlDataSource.Create(settings.ConnectionString);
    }

    public async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken = default)
    {
        var connection = await source.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT shobj_description(oid, 'pg_database')
                FROM pg_database WHERE datname = current_database()
                """;
            if (await command.ExecuteScalarAsync(cancellationToken) as string != databaseMarker)
                throw new InvalidOperationException("PostgreSQL 数据库标记不匹配。");

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
