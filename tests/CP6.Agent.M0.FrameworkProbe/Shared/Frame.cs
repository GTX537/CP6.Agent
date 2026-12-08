using Microsoft.Extensions.AI;

namespace CP6.Agent.M0.FrameworkProbe;

internal sealed record Frame(IList<AIContent> Contents, ChatFinishReason? FinishReason);
