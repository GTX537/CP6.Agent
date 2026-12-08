using Npgsql;
using static Probe;
using static TicketAuthority;

internal static class Ticket
{
    internal static async Task Run()
    {
        await using var migration = Source(Migration);
        await using var anchorMigration = Source(AnchorMigration, true);
        await using var db = await migration.OpenConnectionAsync();
        await using var anchorAdmin = await anchorMigration.OpenConnectionAsync();
        await VerifyDatabase(db, Migration);
        await VerifyDatabase(anchorAdmin, AnchorMigration, true);
        var schema = Schema();
        try
        {
            await Exec(db, Fixture("ticket-runtime.sql", schema));
            await Exec(anchorAdmin, Fixture("ticket-anchor.sql", schema));
            await using var runtime = Source(TenantA);
            await using var deniedRuntime = Source(TenantB);
            await using var anchor = Source(AnchorWriter, true);
            await using var anchorDb = await anchor.OpenConnectionAsync();
            await VerifyDatabase(anchorDb, AnchorWriter, true);
            await DeniedAnchor(schema);

            var authority = new TicketAuthority(runtime, anchor, schema);
            var denied = new TicketAuthority(deniedRuntime, anchor, schema);
            await using var signer = await TicketSigner.Start(schema);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var baseline = Draft("baseline", now, now + 15);
            Expect(await denied.Issue(baseline, now, signer) is null, "没有业务许可的 NHI 登录角色拒绝签发");
            var token = await authority.Issue(baseline, now, signer);
            Expect(token is not null && baseline.Exp == now + 15 && await authority.Verify(token, signer, "owner-a", now) == "Accepted",
                "真实角色映射、目标登记、PDP 候选及 ES256 校验允许正确固定作用域");
            var retry = await authority.Issue(baseline, now, signer);
            Expect(retry is not null && await Value<long>(db, $"SELECT count(*) FROM {schema}.issue_registration") == 1 &&
                await authority.Issue(baseline with { Exp = baseline.Exp + 1 }, now, signer) is null,
                "重试使用原绑定，已有登记不能扩大授权");
            await Claims(authority, signer, baseline, token!, now);

            var newRoute = Draft("new-route", now, now + 15, "owner-new");
            Expect(await authority.Issue(newRoute, now, signer) is null, "未登记的新目标拒绝签发");
            await Exec(db, $"INSERT INTO {schema}.enrolled_target VALUES ('owner-new')");
            var enrolled = await authority.Issue(newRoute, now, signer);
            Expect(enrolled is not null && await authority.Verify(enrolled, signer, "owner-new", now) == "Accepted",
                "独立明确登记后才能发放该目标的授权");

            await Exec(db, $"UPDATE {schema}.current_control SET current_scope='fixture/site-b'");
            await Exec(anchorDb, $"UPDATE {schema}.current_control SET current_scope='fixture/site-b'");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Scope", "当前授权范围变更后拒绝旧作用域");
            await Exec(db, $"UPDATE {schema}.current_control SET current_scope='fixture/site-a', key_version='test-v2'");
            await Exec(anchorDb, $"UPDATE {schema}.current_control SET current_scope='fixture/site-a', key_version='test-v2'");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Signature", "当前信任版本切换后拒绝旧 key");
            await Exec(db, $"UPDATE {schema}.current_control SET key_version='test-v1'");
            await Exec(anchorDb, $"UPDATE {schema}.current_control SET key_version='test-v1'");
            Pass("08 PRE NHI 允许及拒绝、目标登记、当前范围和信任版本反例");

            await RegistrationCrash(db, schema, 81, expectedRows: 0);
            await RegistrationCrash(db, schema, 82, expectedRows: 1);
            var preRelease = Draft("before-release", now, now + 15);
            var suppressed = await authority.Issue(preRelease, now, signer, async () =>
            {
                await Exec(anchorDb, $"""
                    UPDATE {schema}.current_control
                    SET mode='Stopped', recovery_generation=recovery_generation+1, authority_epoch=authority_epoch+1
                    """);
            });
            Expect(suppressed is null && await Value<long>(db, $"SELECT count(*) FROM {schema}.issue_registration WHERE registration_id='before-release'") == 1,
                "签名后发放前紧急停止，已经持久登记但禁止发放");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Freshness", "独立锚停止且本地旧状态拒绝旧票据");
            await using (var restartedAnchor = Source(AnchorWriter, true))
            await using (var restarted = await restartedAnchor.OpenConnectionAsync())
            {
                var durable = await Value<string>(restarted, $"""
                    SELECT mode || '/' || recovery_generation::text || '/' || authority_epoch::text FROM {schema}.current_control
                    """);
                Expect(durable == "Stopped/11/51", "重新连接独立锚可观察已持久撤权");
                Pass($"08 PRE 独立锚重新连接持久状态={durable}，签名后撤权抑制发放");
            }
            await Exec(db, $"UPDATE {schema}.current_control SET mode='Stopped', recovery_generation=11, authority_epoch=51");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Freshness", "本地同步紧急停止也不会自行恢复");
            await Exec(anchorDb, $"UPDATE {schema}.current_control SET mode='Unknown'");
            await Exec(db, $"UPDATE {schema}.current_control SET mode='Unknown'");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Freshness", "两边状态一致但新鲜度未知时失败关闭");
            await Exec(anchorDb, $"DELETE FROM {schema}.current_control");
            await Exec(db, $"UPDATE {schema}.current_control SET mode='Fresh', recovery_generation=10, authority_epoch=50");
            Expect(await authority.Verify(token!, signer, "owner-a", now) == "Freshness" &&
                await authority.Issue(Draft("missing-anchor", now, now + 15), now, signer) is null,
                "锚缺失时拒绝验票和新签发");
            Pass("08 PRE 紧急停止、本地旧状态、未知或缺失独立锚均失败关闭");
        }
        finally
        {
            try
            {
                await Exec(db, $"DROP SCHEMA IF EXISTS {schema} CASCADE");
            }
            finally
            {
                await Exec(anchorAdmin, $"DROP SCHEMA IF EXISTS {schema} CASCADE");
            }
            Expect(await Value<bool>(db, $"SELECT to_regnamespace('{schema}') IS NULL") &&
                await Value<bool>(anchorAdmin, $"SELECT to_regnamespace('{schema}') IS NULL"), "Runtime 与锚临时 schema 均已清理");
        }
    }

    private static async Task Claims(TicketAuthority authority, TicketSigner signer, TicketClaims baseline, string token, long now)
    {
        async Task Check(TicketClaims claims, string expected, TicketHeader? header = null)
        {
            var signed = await signer.Sign(claims, header);
            Expect(await authority.Verify(signed, signer, "owner-a", now) == expected, "签名反例判定 " + expected);
        }

        await Check(baseline with { Aud = "owner-new" }, "Audience");
        await Check(baseline with { Tenant = "B" }, "Identity");
        await Check(baseline with { Scope = "fixture/site-b" }, "Scope");
        await Check(baseline with { Approval = "other-fixture" }, "Scope");
        await Check(baseline with { Digest = "different-fixture" }, "Scope");
        await Check(baseline with { Jti = "unregistered" }, "Registration");
        await Check(baseline, "Signature", TicketSigner.Header with { Alg = "HS256" });
        await Check(baseline, "Signature", TicketSigner.Header with { Typ = "cp6-agent-control+jws" });
        await Check(baseline, "Signature", TicketSigner.Header with { Kid = "test-v0" });
        await Check(baseline with { Exp = now + 31 }, "Expiry");
        await Check(baseline with { Iat = now + 3 }, "Expiry");
        Expect(await authority.Verify(token, signer, "owner-a", baseline.Exp) == "Expiry" &&
            await authority.Verify(token[..(token.LastIndexOf('.') + 1)] + "AA", signer, "owner-a", now) == "Signature",
            "过期边界及异常 ES256 签名均拒绝");
        var invalidFences = new[]
        {
            Initial with { RecoveryGeneration = 9 },
            Initial with { IdentityEpoch = 19 },
            Initial with { AssignmentEpoch = 29 },
            Initial with { ExecutionEpoch = 39 },
            Initial with { AuthorityEpoch = 49 },
            Initial with { AuthorityEpoch = 51 }
        };
        foreach (var fence in invalidFences)
            await Check(baseline with { Fence = fence }, "Fence");
        Pass("08 PRE ES256 test-v1，aud/typ/alg/kid/exp/iat/身份/范围/审批/摘要/登记反例均拒绝，五类 Fence 精确匹配");
    }

    private static async Task RegistrationCrash(NpgsqlConnection db, string schema, int code, long expectedRows)
    {
        using var crashing = Child($"ticket-fault-{code}", schema);
        await crashing.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(14));
        var rows = await Value<long>(db, $"SELECT count(*) FROM {schema}.issue_registration WHERE registration_id='fault-{code}'");
        Expect(crashing.ExitCode == code && rows == expectedRows, "登记交易前后独立进程故障及持久计数");
        Pass($"08 PRE 登记故障 PID={crashing.Id}，退出码={code}，持久登记={rows}");
    }

    private static async Task DeniedAnchor(string schema)
    {
        try
        {
            await using var source = Source(TenantA, true);
            await using var db = await source.OpenConnectionAsync();
            await Exec(db, $"UPDATE {schema}.current_control SET mode='Fresh'");
        }
        catch (PostgresException error) when (error.SqlState is "42501" or "28000" or "28P01")
        {
            Pass($"08 PRE Runtime A 无权连入或变更独立锚 SQLSTATE={error.SqlState}");
            return;
        }
        throw new InvalidOperationException("Runtime A 错误地取得独立锚写权限");
    }
}
