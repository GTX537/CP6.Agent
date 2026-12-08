using System.Net;
using System.Security.Cryptography;
using CP6.Agent.Infrastructure;
using Npgsql;
using static IntentOwner;
using static Probe;

internal sealed class IntentLedger(NpgsqlDataSource source, string schema)
{
    internal async Task<(string State, int Round)> Register(string intent, byte[] body, DateTimeOffset expires)
    {
        if (expires <= DateTimeOffset.UtcNow)
            return ("Expired", 0);
        var digest = SHA256.HashData(body);
        await using var db = await source.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        await Write(db, $"""
            INSERT INTO {schema}.intent_key VALUES ('A','owner-a',@intent,@digest)
            ON CONFLICT (tenant_id,owner_id,intent_id) DO NOTHING
            """, tx, ("intent", intent), ("digest", digest));
        var bound = await Scalar<byte[]>(db, $"""
            SELECT digest FROM {schema}.intent_key WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent FOR UPDATE
            """, tx, ("intent", intent));
        if (bound is null || !CryptographicOperations.FixedTimeEquals(bound, digest))
            return ("Conflict", 0);
        var round = await Scalar<int>(db, $"""
            SELECT COALESCE(max(round_no),0) FROM {schema}.intent_round
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent
            """, tx, ("intent", intent));
        var state = await State(db, tx, intent, round);
        if (state is not (null or "ClosedNoEffect"))
            return (state, round);
        round++;
        await Write(db, $"""
            INSERT INTO {schema}.intent_round (tenant_id,owner_id,intent_id,round_no,state)
            VALUES ('A','owner-a',@intent,@round,'DispatchRegistered')
            """, tx, ("intent", intent), ("round", round));
        await tx.CommitAsync();
        return ("Registered", round);
    }

    internal async Task Observe(string intent, int round, AgentHttpObservation observed)
    {
        var transition = observed.StatusCode switch
        {
            HttpStatusCode.Created or HttpStatusCode.OK => "Committed",
            null => "OutcomeUnknown",
            _ => null
        };
        if (transition is null)
            return;
        await using var db = await source.OpenConnectionAsync();
        var rows = await Write(db, $"""
            UPDATE {schema}.intent_round SET state=@state
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round
              AND state IN ('DispatchRegistered','OutcomeUnknown') AND NOT sealed
            """, null, ("intent", intent), ("round", round), ("state", transition));
        Expect(rows == 1, "仅允许推进已登记且未封口的回合");
    }

    internal async Task<string?> Current(string intent, int round)
    {
        await using var db = await source.OpenConnectionAsync();
        return await State(db, null, intent, round);
    }

    private Task<string?> State(NpgsqlConnection db, NpgsqlTransaction? tx, string intent, int round) =>
        Scalar<string>(db, $"""
            SELECT state FROM {schema}.intent_round WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round
            """, tx, ("intent", intent), ("round", round));

    internal async Task<bool> ConfirmNoEffect(string intent, int round)
    {
        await using var db = await source.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        // 与 Owner 提交共用同一回合锁。取得锁以后另起语句检查原效果。
        var state = await Scalar<string>(db, $"""
            SELECT state FROM {schema}.intent_round
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round FOR UPDATE
            """, tx, ("intent", intent), ("round", round));
        if (state != "OutcomeUnknown" || await Scalar<bool>(db, $"""
            SELECT EXISTS (SELECT 1 FROM {schema}.owner_effect WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent)
            """, tx, ("intent", intent)))
            return false;
        var sealedRows = await Write(db, $"""
            UPDATE {schema}.intent_round SET state='NoEffectConfirmed', sealed=true
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round
            """, tx, ("intent", intent), ("round", round));
        Expect(sealedRows == 1, "模拟 Owner 确认无效果并持久封口");
        await tx.CommitAsync();
        return true;
    }

    internal async Task<bool> Close(string intent, int round)
    {
        await using var db = await source.OpenConnectionAsync();
        return await Write(db, $"""
            UPDATE {schema}.intent_round SET state='ClosedNoEffect'
            WHERE tenant_id='A' AND owner_id='owner-a' AND intent_id=@intent AND round_no=@round
                AND state='NoEffectConfirmed' AND sealed
            """, null, ("intent", intent), ("round", round)) == 1;
    }
}
