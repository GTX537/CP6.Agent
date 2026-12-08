using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CP6.Platform.EntityFramework;
using CP6.Platform.EntityFramework.InboxV1;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using static M0Environment;

internal static class InboxChecks
{
    internal static async Task Run(M0Environment env, string schema)
    {
        await using var source = env.Source(TestDb, Runtime);
        var tenant = Guid.NewGuid();
        var identity = new ProbeIdentity(tenant);
        var owner = new InboxOwner();
        var api = new CallerTransactionInboxV1(identity.Scope, owner);

        await identity.Run(async _ =>
        {
            async Task<CommittedDeliveryOutcome?> Read(Cp6InboxDelivery delivery, PendingCommitResult pending, string? digest = null)
            {
                await using var tcp = await source.OpenAsync();
                await using var db = new ProbeDatabase(tcp, schema);
                await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY");
                return await api.ReadOriginalResultAsync(db, read.GetDbTransaction(), InboxOwner.Owner,
                    pending.OperationKey, "1", "probe", "probe-json", digest ?? InboxOwner.Digest(delivery.Payload),
                    pending.ReceiptId, owner);
            }

            async Task<PendingCommitResult> Process(Cp6InboxDelivery delivery, bool commit, PreCheckpointIdentityDecisionV1 expected)
            {
                await using var tcp = await source.OpenAsync();
                await using var db = new ProbeDatabase(tcp, schema);
                await using var write = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable);
                var pending = await api.ProcessWithPreCheckpointV1(db, write.GetDbTransaction(), delivery);
                Check(pending.Decision == expected && pending.ReceiptId != Guid.Empty, "Inbox 阶段结果");
                Check(await Read(delivery, pending) is null, "Inbox 收据提交前不可见");
                if (commit)
                    await write.CommitAsync();
                else
                    await write.RollbackAsync();
                return pending;
            }

            var rolled = Message(tenant, Guid.NewGuid().ToString("N"), 11);
            var rolledPending = await Process(rolled, false, PreCheckpointIdentityDecisionV1.FreshCandidate);
            Check(await Read(rolled, rolledPending) is null, "Inbox 回滚后收据仍不存在");
            await using (var tcp = await source.OpenAsync())
            await using (var db = new ProbeDatabase(tcp, schema))
                Check(!await db.Set<ProbeEffect>().AnyAsync(), "Inbox 回滚原事实");

            var delivery = Message(tenant, Guid.NewGuid().ToString("N"), 23);
            var committed = await Process(delivery, true, PreCheckpointIdentityDecisionV1.FreshCandidate);
            var original = await Read(delivery, committed);
            Check(original?.VisibleResult.Span.SequenceEqual(InboxOwner.Result) == true, "Inbox 原始结果逐字节回查");
            var duplicate = await Process(delivery, true, PreCheckpointIdentityDecisionV1.TransportDuplicate);
            Check((await Read(delivery, duplicate))?.VisibleResult.Span.SequenceEqual(InboxOwner.Result) == true, "Inbox 重投原结果");
            await Reject<InboxProtocolExceptionV1>(() => Read(delivery, committed, new string('a', 64)), "Inbox 原键不同摘要拒绝");
            owner.AllowRead = false;
            var denied = await Reject<InboxProtocolExceptionV1>(() => Read(delivery, committed), "Inbox 当前授权撤销");
            Check(denied.Code == "PROBE_READ_DENIED", "Inbox 不披露撤权后的结果");

            await using var a = await source.OpenAsync();
            await using var b = await source.OpenAsync();
            await using var first = new ProbeDatabase(a, schema);
            await using var second = new ProbeDatabase(b, schema);
            await using var foreign = await second.Database.BeginTransactionAsync(IsolationLevel.Serializable);
            var mismatch = await Reject<InboxProtocolExceptionV1>(
                () => api.ProcessWithPreCheckpointV1(first, foreign.GetDbTransaction(), delivery), "Inbox 异连接事务");
            Check(mismatch.Code == "CP6_INBOX_TRANSACTION_BINDING_INVALID", "Inbox 原生事务绑定失败");
            Check(await first.Set<ProbeEffect>().CountAsync() == 1, "Inbox 只提交一个模拟效果");
        });
        Pass("INBOX-V1 调用方事务、待提交不可见、回滚、重投、原字节回查、撤权和异连接拒绝");
    }

    private static Cp6InboxDelivery Message(Guid tenant, string key, int value) => new(
        "agent-m0-inbox", key, tenant, "probe-topic", "probe-partition",
        JsonSerializer.SerializeToUtf8Bytes(new { data = new { value } }), key, 1);
}

internal sealed class InboxOwner : ICp6InboxPreCheckpointV1, IInboxResultReaderV1
{
    internal const string Owner = "agent-m0-owner";
    internal static readonly byte[] Result = Encoding.UTF8.GetBytes(" {\"amount\":1.00} \n");
    internal bool AllowRead { get; set; } = true;

    internal static string Digest(ReadOnlyMemory<byte> payload) =>
        Convert.ToHexStringLower(SHA256.HashData(payload.Span));

    public ValueTask<InboxLockPlanV1> GetLockPlanAsync(InboxTransactionV1 tx, Cp6InboxDelivery delivery,
        InboxTransportV1? original, CancellationToken ct) => ValueTask.FromResult(
        new InboxLockPlanV1("m0-probe-locks", "m0-probe-writers",
            Enum.GetValues<InboxLockStageV1>().Select((stage, i) => new InboxLockV1(stage, 120000L + i)).ToArray()));

    public ValueTask<InboxContractBindingV1> ValidateContractAsync(InboxTransactionV1 tx, Cp6InboxDelivery delivery,
        CancellationToken ct) => ValueTask.FromResult(new InboxContractBindingV1(Owner, delivery.AggregateId,
        "1", "probe", "probe-json", Digest(delivery.Payload), "probe.event", "probe-source", "probe-region",
        "probe-schema-v1", "probe-bundle-v1", "probe-registration"));

    public async ValueTask<InboxAuthoritySnapshotV1> ReadAuthorityAsync(InboxTransactionV1 tx, InboxInputV1 input,
        CancellationToken ct)
    {
        var row = await tx.Context.Set<ProbeEffect>().AsNoTracking().SingleOrDefaultAsync(
            x => x.TenantId == tx.TenantId && x.Aggregate == input.Delivery.AggregateId, ct);
        if (row is null)
            return new(true, null, []);
        var observed = new InboxAuthorityVersionV1(row.TenantId, row.Aggregate, row.Version, "probe.event", row.Hash, "probe-native");
        return new(true, observed, [observed]);
    }

    public ValueTask<InboxOwnerResultV1> ApplyDecisionAsync(InboxTransactionV1 tx, InboxInputV1 input,
        PreCheckpointIdentityDecisionV1 decision, InboxTransportV1? original, CancellationToken ct)
    {
        if (decision is PreCheckpointIdentityDecisionV1.TransportIdentityConflict or PreCheckpointIdentityDecisionV1.SameVersionConflict)
            return ValueTask.FromResult(new InboxOwnerResultV1("probe-input-conflict", ReadOnlyMemory<byte>.Empty));
        if (decision == PreCheckpointIdentityDecisionV1.FreshCandidate)
            tx.Context.Add(new ProbeEffect
            {
                TenantId = tx.TenantId, Aggregate = input.Delivery.AggregateId, Version = input.Delivery.AggregateVersion,
                Hash = input.DataPayloadSha256, Receipt = Result
            });
        return ValueTask.FromResult(new InboxOwnerResultV1("probe-receipt-" + input.Delivery.AggregateId, Result));
    }

    public ValueTask<ReadOnlyMemory<byte>> AuthorizeAndFilterAsync(InboxTransactionV1 tx, InboxDeliveryOutcomeV1 outcome,
        InboxOriginalResultV1? original, CancellationToken ct)
    {
        if (!AllowRead || tx.TenantId != outcome.TenantId)
            throw new InboxProtocolExceptionV1("PROBE_READ_DENIED");
        return ValueTask.FromResult<ReadOnlyMemory<byte>>(original?.Result ?? []);
    }
}
