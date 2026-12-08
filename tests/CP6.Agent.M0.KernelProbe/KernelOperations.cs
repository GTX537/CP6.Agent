using Npgsql;
using static Probe;

internal static partial class Kernel
{
    private static async Task Budgets(NpgsqlDataSource source, string schema)
    {
        await using var blocker = await source.OpenConnectionAsync();
        await using var parent = await source.OpenConnectionAsync();
        await using var child = await source.OpenConnectionAsync();
        await using var duplicate = await source.OpenConnectionAsync();
        Expect(await Value<string>(parent, $"SELECT {schema}.reserve('protected', 'parent', 'h5', 5)") == "Capacity",
            "父额度不能借用为子级保留的六个单位");
        await using var gate = await blocker.BeginTransactionAsync();
        var blockerPid = await Value<int>(blocker, "SELECT pg_backend_pid()", gate);
        var parentPid = await Value<int>(parent, "SELECT pg_backend_pid()");
        var childPid = await Value<int>(child, "SELECT pg_backend_pid()");
        var duplicatePid = await Value<int>(duplicate, "SELECT pg_backend_pid()");
        await Value<decimal>(blocker, $"SELECT cap FROM {schema}.budget WHERE bucket='parent' FOR UPDATE", gate);
        var reservations = new[]
        {
            Value<string>(parent, $"SELECT {schema}.reserve('parent','parent','p',4)"),
            Value<string>(child, $"SELECT {schema}.reserve('child','child','c',6)"),
            Value<string>(duplicate, $"SELECT {schema}.reserve('child','child','c',6)")
        };
        var blocked = 0L;
        for (var i = 0; i < 40 && blocked < 3; i++)
        {
            blocked = await Value<long>(blocker, $"""
                SELECT count(*) FROM unnest(ARRAY[{parentPid},{childPid},{duplicatePid}]) AS contender(pid)
                WHERE cardinality(pg_blocking_pids(contender.pid)) > 0
                """, gate);
            if (blocked < 3)
                await Task.Delay(50);
        }
        await gate.CommitAsync();
        var results = await Task.WhenAll(reservations);
        Expect(blocked == 3 && results[0] == "Reserved" && results.Skip(1).Order().SequenceEqual(new[] { "Existing", "Reserved" }),
            "数据库父锁下三者竞争，子级同键同摘要只新建一次");
        Expect(await Value<string>(child, $"SELECT {schema}.reserve('child','child','changed',6)") == "Conflict",
            "同键异摘要拒绝");
        Expect(await Value<decimal>(parent, $"SELECT sum(expected) FROM {schema}.reservation") == 10,
            "父子预留共十个单位");
        Expect(await Exec(child, $"UPDATE {schema}.reservation SET state='Unknown' WHERE request_id='child' AND state='Reserved'") == 1 &&
            await Value<string>(child, $"SELECT {schema}.reserve('another','child','new',1)") == "Capacity",
            "未决费用仍占用额度");
        Expect((await Task.WhenAll(
                Value<string>(parent, $"SELECT {schema}.settle('child',8)"),
                Value<string>(child, $"SELECT {schema}.settle('child',8)"))).Order().SequenceEqual(new[] { "Existing", "Settled" }),
            "子级未知费用并发结算只写入一次");
        Expect(await Value<string>(child, $"SELECT {schema}.settle('child',7)") == "Conflict" &&
            await Value<string>(parent, $"SELECT {schema}.settle('parent',4)") == "Settled",
            "冲突实际费用拒绝且父级单独结算");
        Expect(await Value<decimal>(parent, $"SELECT sum(actual) FROM {schema}.reservation WHERE state='Settled'") == 12 &&
            await Value<long>(parent, $"SELECT count(*) FROM {schema}.reservation") == 2 &&
            await Value<string>(parent, $"SELECT {schema}.reserve('later','parent','later',0.01)") == "Capacity",
            "实际费用十二个单位完整留存，超额后禁止新增预留");
        Pass($"04 父额度锁后端={blockerPid}，实测阻塞={blocked}，竞争结果={string.Join('/', results)}，未决金额=6，实际费用=12，超额=2");
    }

    private static async Task WaitWake(NpgsqlDataSource source, string schema)
    {
        await using var db = await source.OpenConnectionAsync();
        Expect(await Value<string>(db, $"SELECT {schema}.record_event('early','e1')") == "Running" &&
            await Value<string>(db, $"SELECT {schema}.record_event('early','e1')") == "Running", "提前到达与重复都持久保留单份事件");
        await Exec(db, $"UPDATE {schema}.wait_slot SET state='Waiting', deadline=clock_timestamp()+interval '5 seconds' WHERE slot_id='early'");
        Expect(await Value<string>(db, $"SELECT {schema}.wake('early')") == "Awakened" &&
            await Value<string>(db, $"SELECT {schema}.record_event('early','e1')") == "Awakened" &&
            await Value<long>(db, $"SELECT count(*) FROM {schema}.wait_event WHERE slot_id='early'") == 1, "提前事件唤醒一次，重复调用保持已决状态");

        await Value<string>(db, $"SELECT {schema}.record_event('equal','cutoff')");
        // 从真实事件时间设置相等的截止点，确定性验证边界。
        await Exec(db, $"""
            UPDATE {schema}.wait_slot SET state='Waiting', deadline=(
                SELECT recorded_at FROM {schema}.wait_event WHERE slot_id='equal' AND event_id='cutoff')
            WHERE slot_id='equal'
            """);
        Expect(await Value<string>(db, $"SELECT {schema}.wake('equal')") == "TimedOut", "RecordedAt 等于 TimeoutAt 时超时获胜");
        var equalInstant = await Value<string>(db, $"SELECT deadline::text FROM {schema}.wait_slot WHERE slot_id='equal'");

        await Exec(db, $"UPDATE {schema}.wait_slot SET state='Waiting', deadline=clock_timestamp()+interval '30 seconds' WHERE slot_id='restart'");
        await using (var rollback = await db.BeginTransactionAsync())
        {
            Expect(await Value<string>(db, $"SELECT {schema}.record_event('restart','rollback')", rollback) == "Awakened",
                "同事务内事件和释放槽同步可见");
            await rollback.RollbackAsync();
        }
        Expect(await Value<long>(db, $"SELECT count(*) FROM {schema}.wait_event WHERE slot_id='restart'") == 0 &&
            await Value<bool>(db, $"SELECT held AND winner IS NULL AND state='Waiting' FROM {schema}.wait_slot WHERE slot_id='restart'"),
            "回滚后同时复原事件、等待状态及槽位");
        using var worker = Child("wake-worker", schema);
        await using (var slotGate = await db.BeginTransactionAsync())
        {
            var blocker = await Value<int>(db, "SELECT pg_backend_pid()", slotGate);
            await Value<string>(db, $"SELECT slot_id FROM {schema}.wait_slot WHERE slot_id='restart' FOR UPDATE", slotGate);
            await worker.StandardInput.WriteLineAsync("resume");
            var ready = (await Read(worker))?.Split('|');
            if (ready is not ["waiting", var observedProcess, var workerBackend, "Waiting"] ||
                observedProcess != worker.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                !int.TryParse(workerBackend, out var workerPid))
            {
                throw new InvalidOperationException("新进程从数据库恢复 Waiting");
            }
            var blocked = false;
            for (var i = 0; i < 40 && !blocked; i++)
            {
                blocked = await Value<bool>(db, $"SELECT {blocker}=ANY(pg_blocking_pids({workerPid}))", slotGate);
                if (!blocked)
                    await Task.Delay(50);
            }
            Expect(blocked, "事件写入先取得等待槽的行锁");
            await slotGate.CommitAsync();
            Pass($"04 等待槽锁后端={blocker}，事件写入后端={workerPid}，实测阻塞");
        }
        Expect(await Read(worker) == $"wake|{worker.Id}|Awakened", "新进程从数据库接续并唤醒");
        await Finish(worker);
        var slots = await Value<string>(db, $"""
            SELECT string_agg(slot_id || '=' || state || '/' || held::text || '/' || COALESCE(winner,'∅'), ',' ORDER BY slot_id)
            FROM {schema}.wait_slot
            """);
        Expect(slots == "early=Awakened/false/e1,equal=TimedOut/false/∅,restart=Awakened/false/durable", "三个终态都释放槽且只保留一个获胜事件");
        Pass($"04 等值数据库时间={equalInstant}，恢复进程={worker.Id}，终态={slots}");
    }

    internal static async Task WakeWorker(string schema)
    {
        ValidateSchema(schema);
        await using var source = Source(TenantA);
        await using var db = await source.OpenConnectionAsync();
        Expect(await Console.In.ReadLineAsync() == "resume", "控制器已取得等待槽锁");
        var state = await Value<string>(db, $"SELECT state FROM {schema}.wait_slot WHERE slot_id='restart'");
        var backend = await Value<int>(db, "SELECT pg_backend_pid()");
        Console.WriteLine($"waiting|{Environment.ProcessId}|{backend}|{state}");
        var after = await Value<string>(db, $"SELECT {schema}.record_event('restart','durable')");
        Console.WriteLine($"wake|{Environment.ProcessId}|{after}");
    }
}
