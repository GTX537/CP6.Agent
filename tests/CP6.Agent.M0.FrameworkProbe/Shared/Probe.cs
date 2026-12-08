using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace CP6.Agent.M0.FrameworkProbe;

internal enum Outcome { Candidate, Partial, Transient, DispatchDenied, Unauthorized, Late }

internal sealed class Probe(Checkpoint db)
{
    internal Task<Attempt> Prepare(string revision, string provider = "mock-a") =>
        db.Prepare(revision, provider, Fixture.Model(provider));

    internal Task<Attempt> Retry(Attempt attempt, string provider) =>
        db.Retry(attempt, provider, Fixture.Model(provider));

    internal async Task<Outcome> Run(Attempt attempt, Operation operation,
        Fault fault = Fault.None, string? modelOverride = null, Arrival? arrival = null, bool stopAfterFirstFrame = false)
    {
        using var client = new FixtureClient(db, attempt, operation, fault, arrival);
        var options = new ChatOptions
        {
            ModelId = modelOverride ?? attempt.Model,
            ResponseFormat = ChatResponseFormat.ForJsonSchema<Draft>(Fixture.Json),
            Tools = fault == Fault.ToolCall ? [client.ToolCanary()] : null
        };
        var text = new StringBuilder();
        var stopped = false;
        var hasUnexpectedContent = false;
        var hasFrame = false;

        try
        {
            await foreach (var frame in Adapter.Stream(client, [new ChatMessage(ChatRole.User, Fixture.Prompt(operation))], options))
            {
                foreach (var content in frame.Contents)
                {
                    if (content is TextContent chunk)
                    {
                        text.Append(chunk.Text);
                    }
                    else
                    {
                        hasUnexpectedContent = true;
                    }
                }

                if (frame.FinishReason is { } finish)
                {
                    stopped = finish == ChatFinishReason.Stop;
                }

                if (!hasFrame)
                {
                    await db.Trace(attempt, "first-frame");
                    hasFrame = true;
                    if (stopAfterFirstFrame)
                    {
                        await Verify.StopWorker(db, attempt, "send");
                    }
                }
            }
        }
        catch (FixtureTransientException)
        {
            await db.Trace(attempt, "transient");
            return Outcome.Transient;
        }
        catch (DispatchDeniedException)
        {
            return Outcome.DispatchDenied;
        }
        finally
        {
            if (fault == Fault.ToolCall)
            {
                await db.Trace(attempt, "tool-canary-count", client.ToolExecutions.ToString());
                Verify.That(client.ToolExecutions == 0, "SDK 不得执行合成工具");
            }
        }

        if (hasUnexpectedContent)
        {
            await db.Trace(attempt, "unauthorized-content");
            return Outcome.Unauthorized;
        }

        if (!stopped)
        {
            await db.Trace(attempt, "partial-rejected");
            return Outcome.Partial;
        }

        Draft? draft;
        try
        {
            draft = JsonSerializer.Deserialize<Draft>(text.ToString(), Fixture.Json);
        }
        catch (JsonException)
        {
            await db.Trace(attempt, "unauthorized-draft");
            return Outcome.Unauthorized;
        }

        if (draft != Fixture.Expected(operation))
        {
            await db.Trace(attempt, "unauthorized-draft");
            return Outcome.Unauthorized;
        }

        var stored = await db.StoreCandidate(attempt, text.ToString());
        await db.Trace(attempt, stored ? "candidate" : "late-rejected");
        return stored ? Outcome.Candidate : Outcome.Late;
    }

    internal async Task<bool> Adopt(Attempt attempt)
    {
        var adopted = await db.Adopt(attempt);
        await db.Trace(attempt, adopted ? "adopted" : "adoption-denied");
        return adopted;
    }

    internal async Task<int> ExecuteReadTool(Attempt attempt, Draft draft)
    {
        Verify.That(draft == Fixture.Expected(Operation.Read), "仅允许 CP6 分派登记的合成读取");
        await db.Trace(attempt, "tool-executed", Fixture.Read);
        return 12;
    }
}
