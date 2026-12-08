using System.Globalization;
using Npgsql;
using static Probe;

internal static partial class Kernel
{
    internal static async Task Run()
    {
        await using var migration = Source(Migration);
        await using var db = await migration.OpenConnectionAsync();
        await VerifyDatabase(db, Migration);
        var schema = Schema();
        var tables = Fixture("kernel-tables.sql", schema);
        var operations = Fixture("kernel-operations.sql", schema);
        await using (var rolledBack = await db.BeginTransactionAsync())
        {
            await Exec(db, tables, rolledBack);
            await Exec(db, operations, rolledBack);
            await rolledBack.RollbackAsync();
        }
        Expect(await Value<bool>(db, $"SELECT to_regnamespace('{schema}') IS NULL"), "事务回滚移除迁移对象");
        try
        {
            await using (var apply = await db.BeginTransactionAsync())
            {
                await Exec(db, tables, apply);
                await Exec(db, operations, apply);
                await apply.CommitAsync();
            }
            var forced = await Value<long>(db, $"""
                SELECT count(*) FROM pg_class JOIN pg_namespace ON pg_namespace.oid = relnamespace
                WHERE nspname='{schema}' AND relrowsecurity AND relforcerowsecurity
                """);
            Expect(forced == 6, "所有 Kernel 租户表均启用 FORCE RLS");
            Pass($"04 迁移回滚后重复应用成功，临时 schema={schema}，FORCE RLS 表={forced}");

            await using var a = Source(TenantA);
            await using var b = Source(TenantB);
            await Isolation(a, b, schema);
            await RaceWorkers(a, schema);
            await Budgets(a, schema);
            await WaitWake(a, schema);
        }
        finally
        {
            await Exec(db, $"DROP SCHEMA IF EXISTS {schema} CASCADE");
            Expect(await Value<bool>(db, $"SELECT to_regnamespace('{schema}') IS NULL"), "已按临时名称清理 Kernel schema");
            Pass("04 Kernel 临时 schema 已清理");
        }
    }

    private static async Task Isolation(NpgsqlDataSource a, NpgsqlDataSource b, string schema)
    {
        int aBackend;
        int bBackend;
        await using (var tenantA = await a.OpenConnectionAsync())
        await using (var tenantB = await b.OpenConnectionAsync())
        {
            await VerifyDatabase(tenantA, TenantA);
            await VerifyDatabase(tenantB, TenantB);
            aBackend = await Value<int>(tenantA, "SELECT pg_backend_pid()");
            bBackend = await Value<int>(tenantB, "SELECT pg_backend_pid()");
            Expect(aBackend != bBackend, "A/B 池使用不同的实体后端连接");
            Expect(await Value<string>(tenantA, $"SELECT string_agg(tenant_id, ',' ORDER BY task_id) FROM {schema}.task") == "A" &&
                await Value<string>(tenantB, $"SELECT string_agg(tenant_id, ',' ORDER BY task_id) FROM {schema}.task") == "B,B",
                "共享业务键隔离且两登录身份可见各自记录");
            await Exec(tenantA, "SELECT set_config('app.tenant_id','B',false)");
            await Exec(tenantB, "SELECT set_config('app.tenant_id','A',false)");
            Expect(await Value<long>(tenantA, $"SELECT count(*) FROM {schema}.task WHERE tenant_id='B'") == 0 &&
                await Value<long>(tenantB, $"SELECT count(*) FROM {schema}.task WHERE tenant_id='A'") == 0,
                "用户自定义租户 GUC 无权扩大 RLS 范围");
            Expect(await Exec(tenantA, $"UPDATE {schema}.task SET done=true WHERE tenant_id='B'") == 0, "A 无权更新 B 记录");
            await RejectSql(() => Exec(tenantA, $"SET ROLE {TenantB}"), "42501", "A 无权提升为 B 登录角色");
            await RejectSql(() => Exec(tenantA, $"UPDATE {schema}.tenant_roles SET tenant_id='B'"), "42501", "A 无权变更可信映射");
            await RejectSql(() => Exec(tenantA, $"INSERT INTO {schema}.task (tenant_id,task_id,scope_id) VALUES ('B','blocked','scope-3')"),
                "42501", "A 拒绝写入 B 记录");
            await RejectSql(() => Exec(tenantA, $"INSERT INTO {schema}.attempt (tenant_id,attempt_id,task_id) VALUES ('A','cross','only-b')"),
                "23503", "复合外键阻止引用 B 专有 Task");
            await RejectSql(() => Exec(tenantA, $"INSERT INTO {schema}.task (tenant_id,task_id,scope_id) VALUES ('A','duplicate','scope-1')"),
                "23505", "同租户与范围最多一个开放 Task");
            await RejectSql(() => Exec(tenantA, $"INSERT INTO {schema}.attempt (tenant_id,attempt_id,task_id) VALUES ('A','duplicate','shared')"),
                "23505", "同租户与 Task 最多一个开放 Attempt");
        }
        await using var reusedA = await a.OpenConnectionAsync();
        await using var reusedB = await b.OpenConnectionAsync();
        Expect(await Value<int>(reusedA, "SELECT pg_backend_pid()") == aBackend &&
            await Value<int>(reusedB, "SELECT pg_backend_pid()") == bBackend, "实测池重新使用各自后端连接");
        Expect(await Value<string>(reusedA, "SELECT NULLIF(current_setting('app.tenant_id',true),'')") is null &&
            await Value<string>(reusedB, "SELECT NULLIF(current_setting('app.tenant_id',true),'')") is null, "池归还后清除会话 GUC");
        Expect(await Value<string>(reusedA, $"SELECT {schema}.tenant()") == "A" && await Value<string>(reusedB, $"SELECT {schema}.tenant()") == "B",
            "池重用后仍使用各自认证角色");
        Pass($"04 RLS、租户复合外键、部分唯一索引和池隔离，A 后端={aBackend}，B 后端={bBackend}");
    }

    private static async Task RaceWorkers(NpgsqlDataSource source, string schema)
    {
        using var first = Child("worker", schema);
        using var second = Child("worker", schema);
        Expect(first.Id != second.Id && await Read(first) == $"ready|{first.Id}" && await Read(second) == $"ready|{second.Id}",
            "两个独立 Worker 已连接并到达竞争起点");
        await Task.WhenAll(first.StandardInput.WriteLineAsync("claim"), second.StandardInput.WriteLineAsync("claim"));
        var race = await Task.WhenAll(Read(first), Read(second));
        var wins = race.Select(line => line!.StartsWith("1|", StringComparison.Ordinal)).ToArray();
        Expect(wins.Count(won => won) == 1 && race.Count(line => line == "miss") == 1, "两个 Worker 仅一个获得开放 Attempt");
        var winner = wins[0] ? first : second;
        var later = wins[0] ? second : first;
        var initial = wins[0] ? race[0] : race[1];
        await using var db = await source.OpenConnectionAsync();
        Expect(await Value<long>(db, $"SELECT count(*) FROM {schema}.attempt WHERE NOT finished AND lease_owner={winner.Id} AND generation=1") == 1,
            "已持久化首个获胜 Worker");
        for (var i = 0; i < 40; i++)
        {
            if (await Value<bool>(db, $"SELECT valid_until <= clock_timestamp() FROM {schema}.attempt WHERE attempt_id='first'"))
                break;
            await Task.Delay(100);
        }
        await later.StandardInput.WriteLineAsync("claim");
        var replaced = await Read(later);
        Expect(replaced?.StartsWith("2|", StringComparison.Ordinal) == true, "数据库租约到期后另一 Worker 接管");
        await winner.StandardInput.WriteLineAsync("complete 1");
        Expect(await Read(winner) == "rows|0", "旧 Worker 的 fencing CAS 更新零行");
        await later.StandardInput.WriteLineAsync("complete 2");
        Expect(await Read(later) == "rows|1" &&
            await Value<long>(db, $"SELECT count(*) FROM {schema}.attempt WHERE finished AND generation=2 AND lease_owner={later.Id}") == 1,
            "新 Worker 单次完成 Attempt 并保存新代次");
        await Finish(first);
        await Finish(second);
        Pass($"04 Worker PID={first.Id}/{second.Id}，首获租约={initial}，接管租约={replaced}，旧/新 CAS=0/1");
    }

    internal static async Task Worker(string schema)
    {
        ValidateSchema(schema);
        await using var source = Source(TenantA);
        await using var db = await source.OpenConnectionAsync();
        var pid = Environment.ProcessId;
        Console.WriteLine($"ready|{pid}");
        while (await Console.In.ReadLineAsync() is { } text)
        {
            if (text == "claim")
            {
                // 使用 PostgreSQL 的时间及行锁重新判定租约。
                var claimed = await Value<string>(db, $"""
                    UPDATE {schema}.attempt SET lease_owner={pid}, generation=generation+1, valid_until=clock_timestamp()+interval '2 seconds'
                    WHERE tenant_id='A' AND attempt_id='first' AND NOT finished
                        AND (valid_until IS NULL OR valid_until <= clock_timestamp())
                    RETURNING generation::text || '|' || clock_timestamp()::text || '|' || valid_until::text
                    """);
                Console.WriteLine(claimed ?? "miss");
                continue;
            }
            var generation = int.Parse(text.AsSpan("complete ".Length), CultureInfo.InvariantCulture);
            var changed = await Exec(db, $"""
                UPDATE {schema}.attempt SET finished=true WHERE tenant_id='A' AND attempt_id='first'
                    AND NOT finished AND generation={generation} AND lease_owner={pid} AND valid_until > clock_timestamp()
                """);
            Console.WriteLine($"rows|{changed}");
        }
    }
}
