using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Planner;

internal sealed record PlannerOperation<T>(
    AgentCallKind CallKind,
    AgentCallKind OneShotKind,
    string Prompt,
    string OneShotInstructions,
    string OneShotBody,
    Func<string, T?> TryParse,
    string RetryMessage,
    Func<Exception, string> ErrorMessage,
    Func<string, T> OnParseFailure) where T : class;

internal sealed class PlannerOneShotFallback(
    TurnDelegate<PlannerTurnContext, PlannerResponse> structured,
    AgentSettings settings, IAgentCallObserver observer,
    KnowledgeDistributor distributor, MafOneShotRunner oneShot)
{
    internal async Task<(T Value, TokenUsage Usage)> RunAsync<T>(
        PlannerOperation<T> operation, CancellationToken cancellationToken) where T : class
    {
        try
        {
            var response = await structured(
                new PlannerTurnContext(operation.CallKind, operation.Prompt), cancellationToken);
            if (operation.TryParse(response.Text) is { } parsed)
            {
                return (parsed, response.Usage);
            }
            observer.OnDiagnosticLog(operation.RetryMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            observer.OnDiagnosticLog(operation.ErrorMessage(ex));
            throw;
        }

        // 単発セッションには継続セッションの配布状態を使わず、全文を渡す。
        var (text, usage) = await oneShot.RunOnceAsync(
            operation.OneShotKind, operation.OneShotInstructions,
            KnowledgeDistributor.WithKnowledge(operation.OneShotBody,
                distributor.KnowledgeSectionFor(KnowledgeRole.Planner)),
            cancellationToken, settings.ResolvedReasoningEffortPlanner);
        return (operation.TryParse(text) ?? operation.OnParseFailure(text), usage);
    }
}
