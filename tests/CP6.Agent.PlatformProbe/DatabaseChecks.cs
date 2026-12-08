using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static M0Environment;

internal static class DatabaseChecks
{
    internal static async Task Run(M0Environment env, string schema)
    {
        await using var runtime = env.Source(TestDb, Runtime);
        await using var other = env.Source(TestDb, OtherRuntime);
        await using var control = env.Source(ControlDb, Control);
        await using var migrate = env.Source(TestDb, Migration);
        await using var controlMigrate = env.Source(ControlDb, ControlMigration);
        foreach (var pair in new[]
        {
            (runtime, TestDb, Runtime), (other, TestDb, OtherRuntime), (control, ControlDb, Control),
            (migrate, TestDb, Migration), (controlMigrate, ControlDb, ControlMigration)
        })
        {
            await using var db = await pair.Item1.OpenAsync();
            Check((string?)await Sql(db, "SELECT current_database() || ':' || session_user") == pair.Item2 + ":" + pair.Item3, pair.Item3);
            Check((bool?)await Sql(db, """
                SELECT NOT (rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
                FROM pg_roles WHERE rolname=session_user
                """) == true, pair.Item3 + " 普通角色权限");
        }

        foreach (var pair in new[]
        {
            (ControlDb, Runtime), (TestDb, Control), (ControlDb, Migration), (TestDb, ControlMigration),
            ("cp6_agent_dev", Runtime), ("cp6_agent_dev_control", Control)
        })
        {
            await using var source = env.Source(pair.Item1, pair.Item2);
            var error = await Reject<PostgresException>(async () => { await using var _ = await source.OpenAsync(); }, "跨库连接");
            Check(error.SqlState == PostgresErrorCodes.InsufficientPrivilege, "跨库 SQLSTATE");
        }
        await using var a = await runtime.OpenAsync();
        await using var b = await other.OpenAsync();
        await using var m = await migrate.OpenAsync();
        await using var c = await control.OpenAsync();
        foreach (var item in new[]
        {
            (a, $"CREATE TABLE {schema}.illegal (id int)"),
            (a, $"ALTER TABLE {schema}.claims DISABLE ROW LEVEL SECURITY"),
            (a, "SET ROLE cp6_agent_test_migration"),
            (c, "CREATE TABLE agent_control.illegal (id int)")
        })
        {
            var error = await Reject<PostgresException>(() => Sql(item.Item1, item.Item2), "普通角色 DDL 或提权");
            Check(error.SqlState == PostgresErrorCodes.InsufficientPrivilege, "权限拒绝 SQLSTATE");
        }
        Check((bool?)await Sql(c, "SELECT has_schema_privilege('agent_control','USAGE') AND NOT has_schema_privilege('agent_control','CREATE')") == true, "Control schema");
        Check((bool?)await Sql(m, $"SELECT relforcerowsecurity AND relrowsecurity FROM pg_class WHERE oid='{schema}.claims'::regclass") == true, "FORCE RLS 已启用");
        Pass("DB-权限 CONNECT、DDL、SET ROLE、FORCE RLS");

        var tenantA = "11111111-1111-4111-8111-111111111111";
        var tenantB = "22222222-2222-4222-8222-222222222222";
        await Sql(a, $"INSERT INTO {schema}.claims VALUES ('{tenantA}', 'seed', 'open', 'hash-a', '原结果 A')");
        await Sql(b, $"INSERT INTO {schema}.claims VALUES ('{tenantB}', 'seed', 'open', 'hash-b', '原结果 B')");
        await Sql(a, $"SELECT set_config('agent.tenant_id','{tenantB}',false)");
        Check((long?)await Sql(a, $"SELECT count(*) FROM {schema}.claims WHERE tenant_id='{tenantB}'") == 0, "伪造 GUC 跨租户读取");
        var denied = await Reject<PostgresException>(() => Sql(a, $"INSERT INTO {schema}.claims VALUES ('{tenantB}','forged','open','hash','')"), "伪造 GUC 跨租户写入");
        Check(denied.SqlState == PostgresErrorCodes.InsufficientPrivilege, "RLS 拒绝写入");
        Check((long?)await Sql(m, $"SELECT count(*) FROM {schema}.claims") == 0, "表所有者受 FORCE RLS 限制");
        var pid = a.ProcessID;
        await a.CloseAsync();
        await using var reconnected = await runtime.OpenAsync();
        Check(reconnected.ProcessID == pid && (bool?)await Sql(reconnected, "SELECT coalesce(current_setting('agent.tenant_id',true),'') = ''") == true, "连接池重置");
        Check((string?)await Sql(reconnected, $"SELECT result FROM {schema}.claims WHERE claim_key='seed'") == "原结果 A" &&
              (string?)await Sql(b, $"SELECT result FROM {schema}.claims WHERE claim_key='seed'") == "原结果 B", "池中 A、B 租户隔离");
        Pass("DB-RLS 合成 A/B、伪造 GUC、连接池重用");

        await using var competitor = await runtime.OpenAsync();
        await using var first = await reconnected.BeginTransactionAsync();
        await using var second = await competitor.BeginTransactionAsync();
        var insert = $"INSERT INTO {schema}.claims VALUES ('{tenantA}','race','open','same-hash','原竞争结果')";
        await Sql(reconnected, insert, first);
        var waiting = Sql(competitor, insert, second);
        for (var attempt = 0; ; attempt++)
        {
            if ((bool?)await Sql(reconnected, $"SELECT pg_backend_pid() = ANY(pg_blocking_pids({competitor.ProcessID}))", first) == true)
                break;
            Check(attempt < 100 && !waiting.IsCompleted, "真实并发锁等待");
            await Task.Delay(20);
        }
        var dbTime = await Sql(reconnected, "SELECT clock_timestamp()", first);
        await first.CommitAsync();
        var conflict = await Reject<PostgresException>(async () => { await waiting; }, "并发部分唯一约束");
        Check(conflict.SqlState == PostgresErrorCodes.UniqueViolation, "并发 SQLSTATE");
        await second.RollbackAsync();
        Check((long?)await Sql(reconnected, $"SELECT count(*) FROM {schema}.claims WHERE claim_key='race'") == 1 &&
              (string?)await Sql(reconnected, $"SELECT result FROM {schema}.claims WHERE claim_key='race' AND request_hash='same-hash'") == "原竞争结果", "唯一结果回查");
        await using (var rolled = await reconnected.BeginTransactionAsync())
        {
            await Sql(reconnected, $"INSERT INTO {schema}.claims VALUES ('{tenantA}','rolled','open','hash','暂存')", rolled);
            Check((long?)await Sql(competitor, $"SELECT count(*) FROM {schema}.claims WHERE claim_key='rolled'") == 0, "待提交不可见");
            await rolled.RollbackAsync();
        }
        Check((long?)await Sql(competitor, $"SELECT count(*) FROM {schema}.claims WHERE claim_key='rolled'") == 0, "回滚无残留");
        Pass($"DB-并发 23505、提交、回滚、原键查回；数据库时间 {dbTime:O}");
    }
}
