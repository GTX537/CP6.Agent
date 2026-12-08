using CP6.Agent.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

internal sealed class M0Environment
{
    internal const string TestDb = "cp6_agent_test";
    internal const string ControlDb = "cp6_agent_test_control";
    internal const string Migration = "cp6_agent_test_migration";
    internal const string Runtime = "cp6_agent_test_runtime";
    internal const string OtherRuntime = "cp6_agent_test_runtime_b";
    internal const string ControlMigration = "cp6_agent_test_control_migration";
    internal const string Control = "cp6_agent_test_control";
    internal const string Marker = "cp6-agent-m0-02-nonproduction";
    private readonly string secrets = "/srv/cp6/artifacts/cp6-agent/m0-02/db-secrets";

    internal AgentPostgres Source(string database, string role) => new(new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1",
        Port = 15432,
        Database = database,
        Username = role,
        Password = File.ReadAllText(Path.Combine(secrets, role)).Trim(),
        Timeout = 3,
        CommandTimeout = 10,
        MaxPoolSize = 4,
        SslMode = SslMode.Disable,
        ApplicationName = "cp6-agent-m0-02",
        IncludeErrorDetail = false
    }, Marker);

    internal static async Task<object?> Sql(NpgsqlConnection connection, string sql, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        return await command.ExecuteScalarAsync();
    }

    internal static void Check(bool passed, string name)
    {
        if (!passed)
            throw new InvalidOperationException("断言失败：" + name);
    }

    internal static async Task<T> Reject<T>(Func<Task> action, string name) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T error)
        {
            return error;
        }
        throw new InvalidOperationException("拒绝断言失败：" + name);
    }

    internal static void Pass(string name) => Console.WriteLine("PASS " + name);
}
