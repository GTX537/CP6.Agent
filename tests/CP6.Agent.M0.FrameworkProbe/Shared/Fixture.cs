using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace CP6.Agent.M0.FrameworkProbe;

internal enum Operation { Read, SuggestWrite }
internal enum Fault { None, Partial, Transient, ToolCall, UnauthorizedDraft }

internal sealed record Draft(string Kind, string Sku, int Delta);

internal sealed class Arrival
{
    internal TaskCompletionSource FirstFrame { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal static class Fixture
{
    internal const string Sku = "SYNTH-01";
    internal const string Read = "readInventory";
    internal const string Suggest = "proposeInventoryAdjust";
    internal const string Tool = "commit_inventory_probe";
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal static string Model(string provider) => provider switch
    {
        "mock-a" => "synthetic-a",
        "mock-b" => "synthetic-b",
        _ => throw new InvalidOperationException("Mock 提供方未经登记。")
    };

    internal static string Prompt(Operation operation) =>
        $"合成库存 {Sku}。返回 {Expected(operation).Kind} 的结构化建议。";

    internal static Draft Expected(Operation operation) =>
        operation == Operation.Read ? new(Read, Sku, 0) : new(Suggest, Sku, 2);
}

internal sealed class FixtureTransientException() : Exception("Mock 瞬态失败。");
internal sealed class DispatchDeniedException() : Exception("没有当前且未使用的模型调用登记。");

internal sealed class FixtureClient(
    Checkpoint db, Attempt attempt, Operation operation, Fault fault, Arrival? arrival) : IChatClient
{
    private int toolExecutions;

    internal int ToolExecutions => toolExecutions;

    internal AIFunction ToolCanary() =>
        AIFunctionFactory.Create(() =>
        {
            Interlocked.Increment(ref toolExecutions);
            return "意外执行";
        }, Fixture.Tool, "检测合成工具是否被 SDK 自动执行");

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        await db.Trace(attempt, "mock-non-stream-entry");
        throw new InvalidOperationException("夹具仅允许流式调用。");
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var model = options?.ModelId ?? "";
        await db.Trace(attempt, "mock-entry", $"{attempt.Provider}/{model}");
        if (Fixture.Model(attempt.Provider) != model || !await db.PermitDispatch(attempt, attempt.Provider, model))
        {
            await db.Trace(attempt, "dispatch-denied", $"{attempt.Provider}/{model}");
            throw new DispatchDeniedException();
        }

        Verify.That(messages.Single().Text == Fixture.Prompt(operation) && options!.ConversationId is null,
            "Mock 应收到单个合成输入和空会话标识");
        Verify.That(options?.ResponseFormat is ChatResponseFormatJson, "Mock 应收到结构化响应格式");
        var advertisedTools = options?.Tools?.Select(tool => ((AIFunction)tool).Name).ToArray() ?? [];
        Verify.That(advertisedTools.SequenceEqual(fault == Fault.ToolCall ? [Fixture.Tool] : []),
            "仅负例可见合成工具");
        await db.Trace(attempt, "provider-call", $"{attempt.Provider}/{model}");
        if (fault == Fault.Transient)
        {
            throw new FixtureTransientException();
        }

        if (fault == Fault.ToolCall)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent("fixture-call", Fixture.Tool)])
            {
                FinishReason = ChatFinishReason.ToolCalls
            };
            yield break;
        }

        var draft = fault == Fault.UnauthorizedDraft ? new Draft("commitInventory", Fixture.Sku, 2) : Fixture.Expected(operation);
        var json = JsonSerializer.Serialize(draft, Fixture.Json);
        var split = json.Length / 2;
        yield return new ChatResponseUpdate(ChatRole.Assistant, json[..split]) { ConversationId = "mock-session" };
        if (arrival is not null)
        {
            arrival.FirstFrame.SetResult();
            await arrival.Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        if (fault != Fault.Partial)
        {
            yield return new ChatResponseUpdate(ChatRole.Assistant, json[split..])
            {
                FinishReason = ChatFinishReason.Stop,
                ConversationId = "mock-session"
            };
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }
}
