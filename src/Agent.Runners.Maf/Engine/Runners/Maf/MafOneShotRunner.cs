using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Transport;
using Agent.Core.Models;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>呼び出しごとに新規セッションで単発実行する。</summary>
internal sealed class MafOneShotRunner(MafAgentFactory agents, AgentCallExecutor executor)
{
    /// <summary>
    /// 役割ごとのエージェントを作り、新規セッションで1回だけ実行して
    /// 応答テキストとトークン使用量を返す。実行中はセッションログを開く。
    /// tools が指定された場合、そのセッションにだけそのツール群を渡す。
    /// </summary>
    internal async Task<(string Text, TokenUsage Usage)> RunOnceAsync(
        AgentCallKind callKind, string instructions, string prompt,
        CancellationToken cancellationToken, string reasoningEffort, IList<AITool>? tools = null)
    {
        // エージェント名は観測側の役割名をそのまま使う（従来どおり）
        AIAgent agent = agents.CreateAgent(
            callKind.Observation().RoleName, instructions, tools, reasoningEffort);
        var session = await agent.CreateSessionAsync(cancellationToken);
        var run = await executor.RunObservedAsync(
            agent, session, prompt, callKind,
            compactionMarker: null, compactionRole: null,
            includeScopeTotal: false, cancellationToken);
        return (AgentResponseText.ExtractFinalText(run.Response), run.Usage);
    }
}
