using System.Data.Common;
using CP6.Platform.Abstractions.Context;
using CP6.Platform.AspNetCore;
using CP6.Platform.AspNetCore.HttpV2;
using CP6.Platform.EntityFramework;
using CP6.Platform.EntityFramework.InboxV1;
using CP6.Platform.EntityFramework.OutboxV2;
using Microsoft.EntityFrameworkCore;

var trustedContext = typeof(TrustedContextExecutorV1);
if (trustedContext.GetMethod(nameof(TrustedContextExecutorV1.ExecuteAsync))?.IsGenericMethodDefinition != true)
{
    throw new InvalidOperationException("Trusted Context V1 缺少泛型执行入口。");
}

var httpProfile = new Cp6HttpV2Profile(
    "cp6-agent-platform-probe",
    Cp6HttpOperationKind.NonIdempotent,
    Cp6HttpRetryMode.Disabled);
if (httpProfile.RetryMode != Cp6HttpRetryMode.Disabled)
{
    throw new InvalidOperationException("HTTP V2 探针的重试设置应为 Disabled。");
}

AssertMethod(
    typeof(CallerTransactionInboxV1),
    nameof(CallerTransactionInboxV1.ProcessWithPreCheckpointV1),
    typeof(Task<PendingCommitResult>),
    typeof(DbContext), typeof(DbTransaction), typeof(Cp6InboxDelivery), typeof(CancellationToken));
AssertMethod(
    typeof(CallerTransactionOutboxV2),
    nameof(CallerTransactionOutboxV2.BindTransactionAsync),
    typeof(Task<OutboxTransactionV2>),
    typeof(DbContext), typeof(DbTransaction), typeof(OutboxRootKeyV2), typeof(bool), typeof(CancellationToken));

using var context = new DbContext(new DbContextOptionsBuilder().UseNpgsql().Options);
if (context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
{
    throw new InvalidOperationException("EF Core 未加载 Npgsql PostgreSQL 提供程序。");
}

Console.WriteLine("POC-R4-01 接口探针通过。已加载 Trusted Context V1、HTTP V2、Inbox V1、Outbox V2 和 Npgsql。");

if (args.SequenceEqual(["--m0-02"]))
{
    await ProbeIdentity.Verify();
    var env = new M0Environment();
    await ProbeDatabase.Run(env, async schema =>
    {
        await DatabaseChecks.Run(env, schema);
        await InboxChecks.Run(env, schema);
        await OutboxChecks.Run(env, schema);
        await HttpChecks.Run(env, schema);
    });
}

static void AssertMethod(Type owner, string method, Type result, params Type[] parameters)
{
    if (owner.GetMethod(method, parameters)?.ReturnType != result)
    {
        throw new InvalidOperationException($"公共接口签名不匹配：{owner.Name}.{method}。");
    }
}
