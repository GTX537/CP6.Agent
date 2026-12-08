using Microsoft.Extensions.AI;

namespace CP6.Agent.M0.FrameworkProbe;

internal static class Adapter
{
    internal const string Name = "lightweight";

    internal static async IAsyncEnumerable<Frame> Stream(
        IChatClient client, ChatMessage[] messages, ChatOptions options)
    {
        await foreach (var update in client.GetStreamingResponseAsync(messages, options))
        {
            yield return new Frame(update.Contents, update.FinishReason);
        }
    }
}
