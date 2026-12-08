using System.Data;
using System.Text;
using CP6.Platform.Abstractions.Context;
using CP6.Platform.EntityFramework;
using CP6.Platform.EntityFramework.OutboxV2;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using static M0Environment;

internal static class OutboxChecks
{
    internal static async Task Run(M0Environment env, string schema)
    {
        await using var source = env.Source(TestDb, Runtime);
        var tenant = Guid.NewGuid();
        var identity = new ProbeIdentity(tenant);
        var root = new OutboxRootKeyV2("agent-m0-owner", tenant, "agent-m0-queue", "agent-m0-route");
        var owner = new OutboxOwner(schema, root);
        var api = new CallerTransactionOutboxV2(identity.Scope, owner);
        var id = await Seed();

        await identity.Run(async _ =>
        {
            async Task<OutboxClaimResultV2> Read(Guid request, string shape)
            {
                await using var tcp = await source.OpenAsync();
                await using var db = new ProbeDatabase(tcp, schema);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
                var bound = await api.BindTransactionAsync(db, tx.GetDbTransaction(), root, readOnly: true);
                return await api.QueryClaimV2(bound, request, shape);
            }
            async Task<OutboxClaimResultV2> Claim(Guid request, int count, bool commit)
            {
                await using var tcp = await source.OpenAsync();
                await using var db = new ProbeDatabase(tcp, schema);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                var bound = await api.BindTransactionAsync(db, tx.GetDbTransaction(), root);
                var result = await api.ClaimBatchV2(bound, request, count);
                if (result.Prepared is { } p && !commit)
                    Check((await Read(request, p.Input)).Decision == OutboxDecisionV2.OutcomeUnknown, "Outbox 尚未提交不可见");
                if (commit)
                    await tx.CommitAsync();
                else
                    await tx.RollbackAsync();
                return result;
            }

            var abandoned = Guid.NewGuid();
            var rolled = await Claim(abandoned, 1, commit: false);
            Check(rolled.Decision == OutboxDecisionV2.PendingCommit && rolled.Prepared?.Tickets.Count == 1, "Outbox 待提交");
            Check((await Read(abandoned, rolled.Prepared!.Input)).Decision == OutboxDecisionV2.OutcomeUnknown, "Outbox 回滚后回查 Unknown");

            await using (var staleConnection = await source.OpenAsync())
            await using (var competingConnection = await source.OpenAsync())
            await using (var stale = new ProbeDatabase(staleConnection, schema))
            await using (var staleTransaction = await stale.Database.BeginTransactionAsync(IsolationLevel.Serializable))
            {
                Check(await stale.Set<ProbeFence>().AsNoTracking().SingleAsync() is not null, "Outbox 建立旧事务快照");
                await Sql(competingConnection, $"UPDATE {schema}.\"ProbeFence\" SET \"ReadAllowed\" = true");
                var serialization = await Reject<PostgresException>(
                    () => api.BindTransactionAsync(stale, staleTransaction.GetDbTransaction(), root), "Outbox 权威行并发变更");
                Check(serialization.SqlState == PostgresErrorCodes.SerializationFailure, "Outbox 原生并发冲突 40001");
                await staleTransaction.RollbackAsync();
            }

            var request = Guid.NewGuid();
            var claim = await Claim(request, 1, commit: true);
            var input = claim.Prepared!.Input;
            var original = await Read(request, input);
            Check(original.Decision == OutboxDecisionV2.Committed && original.Committed?.Single().Ticket.NativeId == id, "Outbox 恢复原票据");
            var replay = await Claim(request, 1, commit: true);
            Check(replay.Prepared?.Input == input &&
                  replay.Prepared?.Tickets.SequenceEqual(claim.Prepared.Tickets) == true, "Outbox 同键同内容重放");
            Check((await Claim(request, 2, commit: true)).Decision == OutboxDecisionV2.Conflict, "Outbox 同键变参拒绝");
            Check((await Read(request, input)).Committed?.Single().Ticket == original.Committed!.Single().Ticket, "Outbox 冲突后原票据不变");

            await using var tcp = await source.OpenAsync();
            await using var db = new ProbeDatabase(tcp, schema);
            Check(await db.Set<OutboxClaimReceiptV2>().CountAsync() == 1, "仅一条 Outbox 提交回执");
            var bypass = await Reject<PostgresException>(
                () => Sql(tcp, $"UPDATE {schema}.\"Cp6_OutboxMessage\" SET \"Status\" = \"Status\""), "Outbox 拒绝直写");
            Check(bypass.SqlState == "55000" && bypass.MessageText == "CP6_OUTBOX_V2_LEGACY_BYPASS", "Outbox 原生护栏");

            var authority = await db.Set<ProbeFence>().SingleAsync();
            authority.ReadAllowed = false;
            await db.SaveChangesAsync();
            var denied = await Reject<OutboxProtocolExceptionV2>(() => Read(request, input), "Outbox 查回授权撤销");
            Check(denied.Code == "PROBE_OUTBOX_READ_DENIED", "Outbox 不披露撤权后的票据");
            await using var invalid = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            var wrongMode = await Reject<OutboxProtocolExceptionV2>(
                () => api.BindTransactionAsync(db, invalid.GetDbTransaction(), root), "Outbox 写隔离级别不匹配");
            Check(wrongMode.Code == "CP6_OUTBOX_ISOLATION_INVALID", "Outbox 写入需要 Serializable");
        });
        Pass("OUTBOX-V2 调用方事务、提交、回滚、原票据、变参冲突、撤权、40001 及原生护栏");

        async Task<Guid> Seed()
        {
            await using var tcp = await source.OpenAsync();
            await using var db = new ProbeDatabase(tcp, schema);
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Add(new ProbeFence { Id = root.Id });
            db.Add(new OutboxRouteControlV2
            {
                Id = root.Id, OwnerId = root.OwnerId, TenantId = tenant, QueueDomainId = root.QueueDomainId,
                RouteId = root.RouteId, CurrentEpoch = 1, Phase = OutboxPhaseV2.Active,
                LockKey = OutboxOwner.RouteLock, PublisherSetReference = "m0-publishers"
            });
            var outbox = new Cp6OutboxStore<ProbeDatabase>(db, new ProbeEnvelopeValidator());
            var msg = outbox.Enqueue(new(Guid.NewGuid().ToString("N"), tenant, "probe-topic", "probe-partition",
                Encoding.UTF8.GetBytes("{\"data\":{\"simulated\":true}}"), "probe-correlation", "probe-causation", "probe-aggregate", 1));
            await db.SaveChangesAsync();
            db.Add(new OutboxLeaseBindingV2
            {
                NativeId = msg.Id, RootId = root.Id, MessageId = msg.MessageId,
                RawEnvelopeSha256 = msg.PayloadSha256, AssignedEpoch = 1
            });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return msg.Id;
        }
    }

    private sealed class ProbeEnvelopeValidator : ICp6OutboxEnvelopeValidator
    {
        public Cp6MessageValidationResult Validate(Cp6OutboxEnvelope envelope) => Cp6MessageValidationResult.Valid;
    }
}

internal sealed class OutboxOwner(string schema, OutboxRootKeyV2 root) : IOutboxOwnerV2
{
    internal const long RouteLock = 121001;
    private static readonly OutboxPolicyV2 Policy = new("probe-v1", 5, 2,
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(2), TimeSpan.FromMinutes(2));

    public ValueTask<OutboxRegistrationV2> ResolveAsync(DbContext db, TrustedRequestContextV1 trusted,
        OutboxRootKeyV2 key, CancellationToken ct)
    {
        Check(key == root && trusted.Context.TenantId == root.TenantId, "Outbox 登记租户");
        return ValueTask.FromResult(new OutboxRegistrationV2(root, schema, "m0-worker", "m0-publishers",
            "m0-migration", OutboxEncodingV2.Mapping, "m0-writers", "m0-cutover",
            [121000L], RouteLock, Policy, [new(schema, "ProbeFence", "Id", root.Id)]));
    }

    public async ValueTask AuthorizeAsync(OutboxTransactionV2 tx, OutboxAccessV2 access, CancellationToken ct)
    {
        var fence = await tx.Context.Set<ProbeFence>().AsNoTracking().SingleAsync(x => x.Id == root.Id, ct);
        if (access == OutboxAccessV2.ReadReceipt && !fence.ReadAllowed)
            throw new OutboxProtocolExceptionV2("PROBE_OUTBOX_READ_DENIED");
    }

    public ValueTask<OutboxHandoverV2?> VerifyHandoverAsync(OutboxTransactionV2 tx, Guid switchId,
        CancellationToken ct) => ValueTask.FromResult<OutboxHandoverV2?>(null);

    public ValueTask<OutboxRetentionEvidenceV1?> RetentionEligibilityAsync(OutboxTransactionV2 tx,
        OutboxRetentionCandidateV1 candidate, CancellationToken ct) => ValueTask.FromResult<OutboxRetentionEvidenceV1?>(null);
}
