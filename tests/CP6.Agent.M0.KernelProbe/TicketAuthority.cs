using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;
using static IntentOwner;
using static Probe;

internal sealed record ControlSnapshot(Fence Fence, string Scope, string KeyVersion, string Mode);

internal sealed class TicketAuthority(NpgsqlDataSource runtime, NpgsqlDataSource anchor, string schema)
{
    internal const string Issuer = "fixture-control";
    internal const string Principal = "fixture-agent";
    internal const string Action = "fixture-write";
    internal const string Approval = "fixture-approval";
    internal const string Scope = "fixture/site-a";
    internal static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData("合成操作"u8));
    internal static readonly Fence Initial = new(10, 20, 30, 40, 50);

    internal static TicketClaims Draft(string registration, long now, long upstreamExpires, string target = "owner-a") =>
        new(Issuer, Principal, "A", target, Action, Scope, Approval, Digest,
            registration, now, Math.Min(now + 30, upstreamExpires), Initial);

    internal async Task<string?> Issue(TicketClaims claims, long now, TicketSigner signer, Func<Task>? afterSign = null)
    {
        var state = await Fresh();
        if (state is null || Match(claims, state, claims.Aud, now) is not null || !await Register(claims, state))
            return null;
        var signed = await signer.Sign(claims);
        if (afterSign is not null)
            await afterSign();
        if (await Fresh() != state)
            return null;
        await using var db = await runtime.OpenConnectionAsync();
        return await Admitted(db, null, claims.Aud) ? signed : null;
    }

    internal async Task<string> Verify(string token, TicketSigner verifier, string audience, long now)
    {
        var state = await Fresh();
        if (state is null)
            return "Freshness";
        var claims = verifier.Verify(token, state.KeyVersion);
        if (claims is null)
            return "Signature";
        var mismatch = Match(claims, state, audience, now);
        if (mismatch is not null)
            return mismatch;
        await using var db = await runtime.OpenConnectionAsync();
        return await Admitted(db, null, audience) && await Binding(db, null, claims.Jti) == Hash(claims) ? "Accepted" : "Registration";
    }

    private static string? Match(TicketClaims claims, ControlSnapshot state, string audience, long now)
    {
        if (claims.Iss != Issuer || claims.Sub != Principal || claims.Tenant != "A")
            return "Identity";
        if (claims.Aud != audience)
            return "Audience";
        if (claims.Iat < now - 30 || claims.Iat > now + 2 || claims.Exp <= now ||
            claims.Exp <= claims.Iat || claims.Exp - claims.Iat > 30)
            return "Expiry";
        if (claims.Fence != state.Fence)
            return "Fence";
        if (claims.Scope != state.Scope || claims.Act != Action || claims.Approval != Approval || claims.Digest != Digest)
            return "Scope";
        return string.IsNullOrWhiteSpace(claims.Jti) ? "Registration" : null;
    }

    internal async Task<ControlSnapshot?> Fresh()
    {
        try
        {
            await using var local = await runtime.OpenConnectionAsync();
            await using var remote = await anchor.OpenConnectionAsync();
            var localState = await Snapshot(local, null);
            var anchored = await Snapshot(remote, null);
            return anchored?.Mode == "Fresh" && localState == anchored ? localState : null;
        }
        catch (NpgsqlException)
        {
            return null;
        }
    }

    private async Task<ControlSnapshot?> Snapshot(NpgsqlConnection db, NpgsqlTransaction? tx)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT recovery_generation,identity_epoch,assignment_epoch,execution_epoch,authority_epoch,current_scope,key_version,mode
            FROM {schema}.current_control
            """, db, tx);
        await using var row = await command.ExecuteReaderAsync();
        return await row.ReadAsync() ? new(
            new(row.GetInt32(0), row.GetInt32(1), row.GetInt32(2), row.GetInt32(3), row.GetInt32(4)),
            row.GetString(5), row.GetString(6), row.GetString(7)) : null;
    }

    private Task<bool> Admitted(NpgsqlConnection db, NpgsqlTransaction? tx, string target) =>
        Scalar<bool>(db, $"""
            SELECT EXISTS(SELECT 1 FROM {schema}.principal WHERE role_name=SESSION_USER AND tenant_id='A'
                AND principal_id='fixture-agent' AND admitted)
            AND EXISTS(SELECT 1 FROM {schema}.enrolled_target WHERE target_id=@target)
            """, tx, ("target", target));

    internal async Task<bool> Register(TicketClaims claims, ControlSnapshot state, int? crash = null)
    {
        await using var db = await runtime.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        // 登记在同一个事务中核对本地状态、当前 NHI 及目标登记。
        await Exec(db, $"SELECT pg_advisory_xact_lock(hashtextextended('{schema}', 0))", tx);
        if (await Snapshot(db, tx) != state || !await Admitted(db, tx, claims.Aud))
            return false;
        var digest = Hash(claims);
        await Write(db, $"""
            INSERT INTO {schema}.issue_registration (registration_id,tenant_id,principal_id,target_id,binding_hash)
            VALUES (@id, 'A', 'fixture-agent', @target, @hash) ON CONFLICT (registration_id) DO NOTHING
            """, tx, ("id", claims.Jti), ("target", claims.Aud), ("hash", digest));
        if (await Binding(db, tx, claims.Jti) != digest)
            return false;
        if (crash == 81)
            Environment.Exit(81);
        await tx.CommitAsync();
        if (crash == 82)
            Environment.Exit(82);
        return true;
    }

    private Task<string?> Binding(NpgsqlConnection db, NpgsqlTransaction? tx, string id) =>
        Scalar<string>(db, $"SELECT binding_hash FROM {schema}.issue_registration WHERE registration_id=@id", tx, ("id", id));

    private static string Hash(TicketClaims claims) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(claims)));

    internal static async Task Fault(string schema, int code)
    {
        ValidateSchema(schema);
        await using var runtime = Source(TenantA);
        await using var anchor = Source(AnchorWriter, true);
        var authority = new TicketAuthority(runtime, anchor, schema);
        var previous = await authority.Fresh() ?? throw new InvalidOperationException("故障注入前要求有效锚");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await authority.Register(Draft($"fault-{code}", now, now + 20), previous, code);
        throw new InvalidOperationException("未到达登记故障点");
    }
}
