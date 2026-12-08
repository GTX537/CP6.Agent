using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace CP6.Agent.M0.FrameworkProbe;

internal static class Adapter
{
    internal const string Name = "maf";

    internal static async IAsyncEnumerable<Frame> Stream(
        IChatClient client, ChatMessage[] messages, ChatOptions options)
    {
        var agent = new ChatClientAgent(client, new ChatClientAgentOptions
        {
            ChatOptions = options,
            UseProvidedChatClientAsIs = true
        });
        if (!ReferenceEquals(agent.ChatClient, client))
        {
            throw new InvalidOperationException("框架改写了已计量的聊天客户端。");
        }

        await foreach (var update in agent.RunStreamingAsync(messages, session: null))
        {
            yield return new Frame(update.Contents, update.FinishReason);
        }
    }
}
