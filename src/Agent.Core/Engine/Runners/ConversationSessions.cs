using System.Collections.Concurrent;

namespace Agent.Core.Engine.Runners;

/// <summary>窓口の会話ごとに直列化と配布状態を分ける。配達文はロックだけを共有する。</summary>
internal sealed class ConversationSessions
{
    private readonly ConcurrentDictionary<string, SessionGate> _sessions = new();

    internal Task<T> RunSerializedAsync<T>(
        string conversationKey, Func<KnowledgeDistributionState, Task<T>> action,
        CancellationToken cancellationToken, bool ephemeral = false)
    {
        var gate = _sessions.GetOrAdd(conversationKey, static _ => new SessionGate());
        return gate.RunAsync(() => action(ephemeral ? new() : gate.Distribution),
            cancellationToken, ephemeral);
    }
}
