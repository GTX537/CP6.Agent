using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using CP6.Agent.Infrastructure;
using static Probe;

internal static class Intent
{
    internal static async Task Run()
    {
        await using var migration = Source(Migration);
        await using var db = await migration.OpenConnectionAsync();
        await VerifyDatabase(db, Migration);
        var schema = Schema();
        try
        {
            await Exec(db, Fixture("intent.sql", schema));
            await using var source = Source(TenantA);
            var ledger = new IntentLedger(source, schema);
            var body = """{"value": 1, "note":"synthetic"}"""u8.ToArray();
            var changed = """{"value": 2, "note":"synthetic"}"""u8.ToArray();
            var expires = DateTimeOffset.UtcNow.AddMinutes(3);
            var reader = new AuthenticationHeaderValue("Probe", "synthetic-read-a");
            var otherTenant = new AuthenticationHeaderValue("Probe", "synthetic-read-b");

            await using (var owner = await OwnerHost.Start(schema))
            {
                var beforeRound = await ledger.Register("before", body, expires);
                Expect(beforeRound == ("Registered", 1), "发送前持久登记首回合");
                var lost = await owner.Send("before", body, 1, expires);
                Expect(lost.StatusCode is null, "提交前进程退出且响应丢失");
                await owner.Crashed(73);
                await ledger.Observe("before", 1, lost);
            }

            await using (var owner = await OwnerHost.Start(schema))
            {
                var missing = await owner.Transport.ReadOriginalAsync("before", reader);
                await ledger.Observe("before", 1, missing);
                Expect(missing.StatusCode == HttpStatusCode.NotFound && missing.Body.IsEmpty &&
                    await ledger.Current("before", 1) == "OutcomeUnknown", "新进程回查 404 保持 OutcomeUnknown");
                Expect(await ledger.Register("before", body, expires) == ("OutcomeUnknown", 1) &&
                    !await ledger.Close("before", 1), "缺少封口的未知回合不能重放或直接关闭");
                Expect(await ledger.ConfirmNoEffect("before", 1) &&
                    await ledger.Register("before", body, expires) == ("NoEffectConfirmed", 1),
                    "确认无效果并封口后仍须关闭原回合");
                Expect(await ledger.Close("before", 1) && await ledger.Current("before", 1) == "ClosedNoEffect" &&
                    await ledger.Register("before", body, expires) == ("Registered", 2), "关闭原回合后才能登记新回合");
                var resumed = await owner.Send("before", body, 2, expires);
                Expect(resumed.StatusCode == HttpStatusCode.Created && resumed.Body.Span.SequenceEqual(body), "新回合保留原字节");
                await ledger.Observe("before", 2, resumed);

                Expect(await ledger.Register("after", body, expires) == ("Registered", 1), "提交后故障发生前已登记派发");
                var lost = await owner.Send("after", body, 1, expires);
                Expect(lost.StatusCode is null, "提交后进程退出且响应丢失");
                await owner.Crashed(74);
                await ledger.Observe("after", 1, lost);
                Expect(!await ledger.ConfirmNoEffect("after", 1) &&
                    await ledger.Register("after", body, expires) == ("OutcomeUnknown", 1), "已有原效果时拒绝封口及重放");
            }

            await using (var owner = await OwnerHost.Start(schema))
            {
                var recovered = await owner.Transport.ReadOriginalAsync("after", reader);
                Expect(recovered.StatusCode == HttpStatusCode.OK && recovered.Body.Span.SequenceEqual(body),
                    "新进程允许不同获授权主体按原键读取原字节");
                await ledger.Observe("after", 1, recovered);
                var denied = await owner.Transport.ReadOriginalAsync("after", otherTenant);
                Expect(denied.StatusCode == HttpStatusCode.Forbidden && denied.Body.IsEmpty, "未授权的其他租户主体无回执");
                Expect(await ledger.Current("after", 1) == "Committed", "原回执将持久状态恢复为 Committed");

                var duplicate = await Task.WhenAll(ledger.Register("stable", body, expires), ledger.Register("stable", body, expires));
                Expect(duplicate.Select(value => value.State).Order().SequenceEqual(new[] { "DispatchRegistered", "Registered" }) &&
                    duplicate.All(value => value.Round == 1), "同租户 Owner Intent 同摘要并发只登记一次");
                var applied = await owner.Send("stable", body, 1, expires);
                Expect(applied.StatusCode == HttpStatusCode.Created, "同键并发后单次实际派发");
                await ledger.Observe("stable", 1, applied);
                Expect(await ledger.Register("stable", body, expires) == ("Committed", 1) &&
                    await ledger.Register("stable", changed, expires) == ("Conflict", 0), "相同摘要引用原回合，变更摘要拒绝");
                var expired = DateTimeOffset.UtcNow.AddSeconds(-1);
                Expect(await ledger.Register("expired", body, expired) == ("Expired", 0), "过期授权拒绝登记");
                try
                {
                    await owner.Send("expired", body, 1, expired);
                    throw new InvalidDataException("过期授权错误地通过传输校验");
                }
                catch (InvalidOperationException error) when (error.Message == "发送授权已过期。")
                {
                    Pass("05 过期授权拒绝传输");
                }
            }

            await using var results = await source.OpenConnectionAsync();
            await VerifyDatabase(results, TenantA);
            var registered = await Value<long>(results, $"SELECT count(*) FROM {schema}.intent_round");
            var posts = await Value<long>(results, $"SELECT count(*) FROM {schema}.actual_http WHERE method='POST'");
            var gets = await Value<long>(results, $"SELECT count(*) FROM {schema}.actual_http WHERE method='GET'");
            var effects = await Value<long>(results, $"SELECT count(*) FROM {schema}.owner_effect");
            var receipts = await Value<long>(results, $"SELECT count(*) FROM {schema}.owner_receipt");
            var rounds = await Value<string>(results, $"""
                SELECT string_agg(intent_id || '/' || round_no || '=' || state || '/' || sealed, ',' ORDER BY intent_id,round_no)
                FROM {schema}.intent_round
                """);
            Expect(registered == 4 && posts == registered && gets == 3 && effects == 3 && receipts == 3,
                "每次 POST 均已登记，GET 没有增加业务效果，每个键唯一原回执");
            Expect(rounds == "after/1=Committed/false,before/1=ClosedNoEffect/true,before/2=Committed/false,stable/1=Committed/false",
                "四个回合可独立回查并保留封口");
            Pass($"05 登记={registered}，实际 POST={posts}，独立 GET={gets}，效果及回执={effects}/{receipts}，回合={rounds}");
        }
        finally
        {
            await Exec(db, $"DROP SCHEMA IF EXISTS {schema} CASCADE");
            Expect(await Value<bool>(db, $"SELECT to_regnamespace('{schema}') IS NULL"), "已清理模拟 Owner 的临时 schema");
        }
    }

    private sealed class OwnerHost(Process process, AgentOwnerTransport transport) : IAsyncDisposable
    {
        internal AgentOwnerTransport Transport { get; } = transport;

        internal static async Task<OwnerHost> Start(string schema)
        {
            var process = Child("intent-owner", schema);
            try
            {
                var ready = await Read(process);
                Expect(ready?.StartsWith("owner|http://127.0.0.1:", StringComparison.Ordinal) == true,
                    "Owner 仅监听容器内登记的回环地址");
                var address = new Uri(ready![6..]);
                return new OwnerHost(process, new AgentOwnerTransport(
                    new(address, "/probe/owner-a/dispatch"), new(address, "/probe/owner-a/original"), TimeSpan.FromSeconds(5)));
            }
            catch
            {
                if (!process.HasExited)
                    process.Kill();
                process.Dispose();
                throw;
            }
        }

        internal Task<AgentHttpObservation> Send(string intent, byte[] body, int round, DateTimeOffset expires) =>
            Transport.SendOnceAsync(intent, body, new("Probe", $"synthetic-writer.{round}"), expires);

        internal async Task Crashed(int expected)
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Expect(process.ExitCode == expected, "模拟 Owner 进程到达约定故障点");
            Pass($"05 模拟 Owner PID={process.Id}，故障退出码={process.ExitCode}");
        }

        public async ValueTask DisposeAsync()
        {
            Transport.Dispose();
            try
            {
                if (!process.HasExited)
                    await Finish(process);
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill();
                process.Dispose();
            }
        }
    }
}
