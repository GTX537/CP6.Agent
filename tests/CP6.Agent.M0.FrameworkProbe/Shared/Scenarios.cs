using System.Text.Json;

namespace CP6.Agent.M0.FrameworkProbe;

internal sealed record CaseResult(string Revision, int ModelEntries, int ModelCalls, int DispatchDenials,
    int ToolExecutions, int SdkToolExecutions, int? AdoptedAttempt, string? AdoptedProvider);

internal sealed record ProbeReport(string Adapter, string Run, bool NetworkIsolated, bool SchemaRemoved,
    CaseResult[] Cases, AdoptionRow[] Adoptions, TraceRow[] Trace);

internal sealed class Scenarios(Checkpoint db, Guid run)
{
    private readonly Probe probe = new(db);

    internal async Task<ProbeReport> Run()
    {
        await Read();
        await WriteSuggestion();
        await Reject("partial", Fault.Partial, Outcome.Partial, "partial-rejected");
        await Reject("tool-call", Fault.ToolCall, Outcome.Unauthorized, "unauthorized-content");
        await Reject("bad-draft", Fault.UnauthorizedDraft, Outcome.Unauthorized, "unauthorized-draft");
        await UnregisteredModel();
        await Transient();
        await Late();
        await Interrupted("prepare", "prepared", 0);
        await Interrupted("send", "sent", 1);
        await Interrupted("candidate", "candidate", 1);
        await Interrupted("adopt", "adopted", 1);

        var trace = await db.ReadTrace();
        var adoptions = await db.ReadAdoptions();
        CaseResult[] expected =
        [
            new("read",           1, 1, 0, 1, 0, 1,    "mock-a"),
            new("write",          1, 1, 0, 0, 0, 1,    "mock-a"),
            new("partial",        1, 1, 0, 0, 0, null, null),
            new("tool-call",      1, 1, 0, 0, 0, null, null),
            new("bad-draft",      1, 1, 0, 0, 0, null, null),
            new("unknown-model",  1, 0, 1, 0, 0, null, null),
            new("transient",      3, 2, 1, 0, 0, 2,    "mock-b"),
            new("late",           2, 2, 0, 0, 0, 2,    "mock-b"),
            new("crash-prepare",  1, 1, 0, 0, 0, 1,    "mock-a"),
            new("crash-send",     2, 2, 0, 0, 0, 2,    "mock-b"),
            new("crash-candidate",1, 1, 0, 0, 0, 1,    "mock-a"),
            new("crash-adopt",    1, 1, 0, 0, 0, 1,    "mock-a")
        ];
        Verify.That(!trace.Any(row => row.Event == "mock-non-stream-entry"), "禁止隐藏的非流式调用");
        Verify.That(trace.All(row => expected.Any(item => item.Revision == row.Revision)), "轨迹仅含已登记夹具");
        Verify.That(adoptions.Length == expected.Count(item => item.AdoptedAttempt.HasValue), "正式采用总数");

        var measured = expected.Select(item => Summarize(item.Revision, trace, adoptions)).ToArray();
        foreach (var (actual, target) in measured.Zip(expected))
        {
            Verify.That(actual == target, $"用例计数与采用记录一致 {target.Revision}，实际 {actual}");
        }

        foreach (var row in adoptions)
        {
            var operation = row.Revision == "read" ? Operation.Read : Operation.SuggestWrite;
            Verify.That(JsonSerializer.Deserialize<Draft>(row.Payload, Fixture.Json) == Fixture.Expected(operation),
                $"正式采用保留已验证载荷 {row.Revision}");
        }

        return new ProbeReport(Adapter.Name, run.ToString("N"), true, false, measured, adoptions, trace);
    }

    private async Task Read()
    {
        var attempt = await probe.Prepare("read");
        Verify.That(await probe.Run(attempt, Operation.Read) == Outcome.Candidate, "读取建议完整");
        Verify.That(await probe.Adopt(attempt), "采用读取建议");
        var row = (await db.ReadAdoptions()).Single(item => item.Revision == attempt.Revision);
        var adoptedDraft = JsonSerializer.Deserialize<Draft>(row.Payload, Fixture.Json)
            ?? throw new InvalidOperationException("采用记录缺少草案。");
        Verify.That(await probe.ExecuteReadTool(attempt, adoptedDraft) == 12, "CP6 分派合成读取一次");
    }

    private async Task WriteSuggestion()
    {
        var attempt = await probe.Prepare("write");
        Verify.That(await probe.Run(attempt, Operation.SuggestWrite) == Outcome.Candidate, "验证结构化写建议");
        var results = await Task.WhenAll(probe.Adopt(attempt), probe.Adopt(attempt));
        Verify.That(results.Count(adopted => adopted) == 1, "并发采用仅成功一次");
    }

    private async Task Reject(string revision, Fault fault, Outcome expected, string eventName)
    {
        var attempt = await probe.Prepare(revision);
        Verify.That(await probe.Run(attempt, Operation.SuggestWrite, fault) == expected, $"拒绝 {revision}");
        Verify.That(!await probe.Adopt(attempt), $"拒绝 {revision} 正式采用");
        var trace = await db.ReadTrace();
        Verify.That(trace.Count(row => row.Revision == revision && row.Event == eventName) == 1, $"记录 {revision} 拒绝");
        if (fault == Fault.ToolCall)
        {
            Verify.That(trace.Single(row => row.Revision == revision && row.Event == "tool-canary-count").Detail == "0",
                "合成工具计数为零");
        }
    }

    private async Task UnregisteredModel()
    {
        var attempt = await probe.Prepare("unknown-model");
        Verify.That(await probe.Run(attempt, Operation.SuggestWrite, modelOverride: "not-registered")
            == Outcome.DispatchDenied, "在模型边界拒绝未登记模型");
        Verify.That((await db.Current(attempt.Revision)).State == "prepared" && !await probe.Adopt(attempt),
            "阻断调用保留待发送检查点");
    }

    private async Task Transient()
    {
        var attempt = await probe.Prepare("transient");
        Verify.That(await probe.Run(attempt, Operation.SuggestWrite, Fault.Transient) == Outcome.Transient,
            "Mock 注入瞬态失败");
        var trace = await db.ReadTrace();
        Verify.That(trace.Count(row => row.Revision == attempt.Revision && row.Event == "mock-entry") == 1,
            "瞬态错误后 SDK 连续入口仅一次");
        Verify.That(await probe.Run(attempt, Operation.SuggestWrite) == Outcome.DispatchDenied,
            "模拟 SDK 同登记重试时阻断");
        Verify.That(!await probe.Adopt(attempt), "失败的调用无法采用");

        var retry = await probe.Retry(attempt, "mock-b");
        Verify.That(retry.Number == 2 && await probe.Run(retry, Operation.SuggestWrite) == Outcome.Candidate,
            "CP6 重新登记调用并切换 Mock 提供方");
        Verify.That(await probe.Adopt(retry), "采用经过 CP6 登记的重试结果");
    }

    private async Task Late()
    {
        var attempt = await probe.Prepare("late");
        var arrival = new Arrival();
        var inFlight = probe.Run(attempt, Operation.SuggestWrite, arrival: arrival);
        try
        {
            await arrival.FirstFrame.Task.WaitAsync(TimeSpan.FromSeconds(8));
            var retry = await probe.Retry(attempt, "mock-b");
            Verify.That(await probe.Run(retry, Operation.SuggestWrite) == Outcome.Candidate && await probe.Adopt(retry),
                "在旧流完成前采用新调用");
        }
        finally
        {
            arrival.Release.SetResult();
        }

        Verify.That(await inFlight == Outcome.Late && !await probe.Adopt(attempt), "迟到结果无法覆盖已采用的修订");
    }

    private async Task Interrupted(string boundary, string state, int callsBeforeRecovery)
    {
        var revision = $"crash-{boundary}";
        var stopped = await Verify.Child(run, "interrupt", revision, boundary);
        var current = await db.Current(revision);
        Verify.That(current.State == state, $"{revision} 恢复前数据库状态");
        var before = await db.ReadTrace();
        Verify.That(before.Count(row => row.Revision == revision && row.Event == "provider-call") == callsBeforeRecovery,
            $"{revision} 恢复前实际模型调用数");
        Verify.That(before.Single(row => row.Revision == revision && row.Event == "worker-stopped").Process == stopped,
            $"{revision} 原进程持久中断标记");

        var restarted = await Verify.Child(run, "recover", revision, boundary);
        var after = await db.ReadTrace();
        var recovered = after.Single(row => row.Revision == revision && row.Event == "worker-recovered");
        Verify.That(stopped != restarted && recovered.Process == restarted && recovered.Detail == state,
            $"{revision} 新进程从 PostgreSQL 恢复");
    }

    private static CaseResult Summarize(string revision, TraceRow[] trace, AdoptionRow[] adoptions)
    {
        var events = trace.Where(row => row.Revision == revision).ToArray();
        var adoption = adoptions.SingleOrDefault(row => row.Revision == revision);
        return new CaseResult(revision, events.Count(row => row.Event == "mock-entry"),
            events.Count(row => row.Event == "provider-call"),
            events.Count(row => row.Event == "dispatch-denied"),
            events.Count(row => row.Event == "tool-executed"),
            events.Where(row => row.Event == "tool-canary-count").Sum(row => int.Parse(row.Detail)),
            adoption?.Attempt, adoption?.Provider);
    }
}
