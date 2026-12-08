using System.Diagnostics;
using System.Reflection;
using Npgsql;

internal static class Program
{
    internal static async Task Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "worker")
        {
            await Kernel.Worker(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "wake-worker")
        {
            await Kernel.WakeWorker(args[1]);
            return;
        }
        if (args.Length == 2 && args[0] == "intent-owner")
        {
            await IntentOwner.Serve(args[1]);
            return;
        }
        if (args is ["ticket-signer", var signingSchema])
        {
            await TicketSigner.Serve(signingSchema);
            return;
        }
        if (args is ["ticket-fault-81" or "ticket-fault-82", var faultSchema])
        {
            await TicketAuthority.Fault(faultSchema, args[0] == "ticket-fault-81" ? 81 : 82);
            return;
        }
        switch (args)
        {
            case ["kernel"]:
                await Kernel.Run();
                break;
            case ["intent"]:
                await Intent.Run();
                break;
            case ["ticket"]:
                await Ticket.Run();
                break;
            default:
                throw new ArgumentException("用法：kernel | intent | ticket");
        }
    }
}

internal static class Probe
{
    internal const string Migration = "cp6_m003_a_migration";
    internal const string TenantA = "cp6_m003_a_runtime_a";
    internal const string TenantB = "cp6_m003_a_runtime_b";
    internal const string AnchorMigration = "cp6_m003_a_anchor_migration";
    internal const string AnchorWriter = "cp6_m003_a_anchor";

    internal static NpgsqlDataSource Source(string role, bool anchor = false)
    {
        var host = Required(anchor ? "CP6_AGENT_ANCHOR_HOST" : "CP6_AGENT_PROBE_HOST");
        var database = Required(anchor ? "CP6_AGENT_ANCHOR_DATABASE" : "CP6_AGENT_PROBE_DATABASE");
        Expect(Path.IsPathFullyQualified(host) && database == (anchor ? "cp6_agent_s1_anchor" : "cp6_agent_s1_test"),
            "只允许登记的 Unix socket 与线 A 临时数据库");
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder
        {
            Host = host, Port = 5432, Database = database, Username = role,
            Password = File.ReadAllText(Path.Combine(Required("CP6_AGENT_PROBE_SECRETS"), role)).TrimEnd('\r', '\n'),
            SslMode = SslMode.Disable, Timeout = 5, CommandTimeout = 8, MaxPoolSize = 4
        }.ConnectionString);
    }

    internal static async Task VerifyDatabase(NpgsqlConnection db, string role, bool anchor = false)
    {
        var marker = anchor ? "cp6-agent-m0-03-a-anchor" : "cp6-agent-m0-03-a-runtime";
        var proof = await Value<string>(db, """
            SELECT session_user || '|' || current_user || '|' ||
              shobj_description(oid, 'pg_database') || '|' || current_setting('server_version') || '|' || current_setting('server_version_num') ||
              '|' || (inet_server_addr() IS NULL)::text
            FROM pg_database WHERE datname = current_database()
            """);
        Expect(proof is not null && proof.StartsWith(role + "|" + role + "|" + marker + "|18.6", StringComparison.Ordinal)
            && proof.EndsWith("|180006|true", StringComparison.Ordinal), "核实身份、登记标记、PostgreSQL 18.6 和 Unix socket");
        Console.WriteLine("数据库身份 " + proof);
    }

    internal static string Schema() => "m003_a_" + Guid.NewGuid().ToString("N");

    internal static void ValidateSchema(string schema) =>
        Expect(schema.StartsWith("m003_a_", StringComparison.Ordinal) && schema.Length == 39 &&
            schema[7..].All(character => char.IsAsciiHexDigitLower(character)), "临时 schema 标识");

    internal static string Fixture(string file, string schema)
    {
        ValidateSchema(schema);
        return File.ReadAllText(Path.Combine(AppContext.BaseDirectory, file))
            .Replace("__schema__", schema, StringComparison.Ordinal);
    }

    internal static async Task<int> Exec(NpgsqlConnection db, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, db, tx);
        return await command.ExecuteNonQueryAsync();
    }

    internal static async Task<T?> Value<T>(NpgsqlConnection db, string sql, NpgsqlTransaction? tx = null)
    {
        await using var command = new NpgsqlCommand(sql, db, tx);
        var value = await command.ExecuteScalarAsync();
        return value is null or DBNull ? default : (T)value;
    }

    internal static async Task RejectSql(Func<Task> action, string sqlState, string message)
    {
        try
        {
            await action();
        }
        catch (PostgresException error) when (error.SqlState == sqlState)
        {
            Pass(message + " SQLSTATE=" + sqlState);
            return;
        }
        throw new InvalidOperationException(message);
    }

    internal static Process Child(string mode, string schema)
    {
        ValidateSchema(schema);
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(schema);
        return Process.Start(start) ?? throw new InvalidOperationException("无法创建探针子进程");
    }

    internal static Task<string?> Read(Process process) =>
        process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(14));

    internal static async Task Finish(Process process)
    {
        process.StandardInput.Close();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(14));
        Expect(process.ExitCode == 0, "探针子进程正常退出");
    }

    internal static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException("缺少隔离环境 " + name);

    internal static void Expect(bool passed, string message)
    {
        if (!passed)
            throw new InvalidOperationException(message);
    }

    internal static void Pass(string message) => Console.WriteLine("PASS " + message);
}
