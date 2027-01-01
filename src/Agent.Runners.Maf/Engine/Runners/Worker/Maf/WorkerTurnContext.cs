using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Worker.Maf;

internal sealed class WorkerTurnContext(ShortTermGoal goal, string? feasibilityDirective)
{
    internal ShortTermGoal Goal => goal;
    internal string? FeasibilityDirective => feasibilityDirective;

    private WorkerSession.PreparedSession? _prepared;
    private KnowledgeDistributionState? _distribution;
    private string? _knowledgeSection;

    internal WorkerSession.PreparedSession Prepared =>
        _prepared ?? throw new InvalidOperationException("ワーカーセッションが未準備です。");

    internal KnowledgeDistributionState Distribution =>
        _distribution ?? throw new InvalidOperationException("配布状態が未設定です。");

    internal void SetSession(WorkerSession.PreparedSession prepared, KnowledgeDistributionState distribution)
    {
        _prepared = prepared;
        _distribution = distribution;
    }

    internal string KnowledgeSection
    {
        get => _knowledgeSection ?? throw new InvalidOperationException("ナレッジセクションが未設定です。");
        set => _knowledgeSection = value;
    }
}
