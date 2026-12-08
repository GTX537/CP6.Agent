using CP6.Platform.Abstractions.Context;
using CP6.Platform.Contracts.Context;
using static M0Environment;

internal sealed class ProbeIdentity(Guid tenant, ContextEntryKindV1 kind = ContextEntryKindV1.Message)
    : IContextSourceVerifierV1<string>, IContextBindingAuthorityV1
{
    private readonly ContextActorV1 actor = new(tenant, "https://agent-m0.invalid", "fixture-workload", ContextActorKindV1.Service, null);
    internal ContextScopeAccessorV1 Scope { get; } = new();
    internal bool Authenticated { get; set; } = true;
    internal bool Active { get; set; } = true;
    internal bool Expired { get; set; }
    internal Guid? RegisteredTenant { get; set; }

    internal Task Run(Func<CancellationToken, Task> work) =>
        new TrustedContextExecutorV1(this, Scope).ExecuteAsync(kind, "fixture", this, work);

    public ValueTask<ContextResolutionInputV1?> VerifyAsync(string nativeInput, CancellationToken cancellationToken = default)
    {
        if (!Authenticated || nativeInput != "fixture")
            return ValueTask.FromResult<ContextResolutionInputV1?>(null);

        var now = DateTimeOffset.UtcNow;
        return ValueTask.FromResult<ContextResolutionInputV1?>(new(
            new(kind, "m0-host", "m0-profile", "m0-audience", "probe", tenant, "probe-operation", "probe-correlation", ["probe"]),
            new(actor, actor, "m0-audience", "m0-region", now.AddMinutes(-2),
                Expired ? now.AddMinutes(-1) : now.AddMinutes(5), "m0-proof", null, ["probe"])));
    }

    public ValueTask<ContextBindingRegistrationV1?> ResolveCurrentAsync(ContextOperationV1 operation,
        AuthenticatedContextSourceV1 source, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        return ValueTask.FromResult<ContextBindingRegistrationV1?>(new(RegisteredTenant ?? tenant, tenant,
            "m0-host", "m0-profile", actor.Issuer, "m0-region", "m0-audience", "probe", kind, actor, actor,
            "m0-registration", "1", now.AddMinutes(-5), now.AddMinutes(5), Active, ["probe"]));
    }

    internal static async Task Verify()
    {
        var tenant = Guid.NewGuid();
        var identity = new ProbeIdentity(tenant, ContextEntryKindV1.Http);
        var calls = 0;
        Task Observe(CancellationToken _)
        {
            Check(identity.Scope.CurrentTrusted?.Context.TenantId == tenant, "可信租户绑定");
            calls++;
            return Task.CompletedTask;
        }
        await identity.Run(Observe);
        Check(calls == 1 && identity.Scope.CurrentTrusted is null, "上下文退出即清除");
        identity.Authenticated = false;
        await Reject<ContextResolutionExceptionV1>(() => identity.Run(Observe), "无认证拒绝");
        identity.Authenticated = true;
        identity.Active = false;
        await Reject<ContextResolutionExceptionV1>(() => identity.Run(Observe), "撤销绑定拒绝");
        identity.Active = true;
        identity.Expired = true;
        await Reject<ContextResolutionExceptionV1>(() => identity.Run(Observe), "过期身份拒绝");
        identity.Expired = false;
        identity.RegisteredTenant = Guid.NewGuid();
        await Reject<ContextResolutionExceptionV1>(() => identity.Run(Observe), "错误租户绑定拒绝");
        Check(calls == 1 && identity.Scope.CurrentTrusted is null, "拒绝处理器调用及作用域泄漏");
        Pass("CTX-V1 可信绑定、缺认证、过期、撤销、越租户、作用域清除");
    }
}
