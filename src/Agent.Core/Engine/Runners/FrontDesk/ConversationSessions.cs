using System.Collections.Concurrent;
using Agent.Core.Engine.Runners.Shared;

namespace Agent.Core.Engine.Runners.FrontDesk;

/// <summary>窓口の会話ごとに直列化と配布状態を分ける。配達文はロックだけを共有する。</summary>
internal sealed class ConversationSessions
{
    private readonly ConcurrentDictionary<string, SessionGate> _sessions = new();

    internal Task<T> RunTurnAsync<T>(
        string conversationKey, Func<KnowledgeDistributionState, Task<T>> execute,
        CancellationToken cancellationToken, bool ephemeral = false)
    {
        var gate = _sessions.GetOrAdd(conversationKey, static _ => new SessionGate());
        return gate.RunAsync(() => execute(ephemeral ? new() : gate.Distribution),
            cancellationToken, ephemeral);
    }
}
