using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.Worker.Dummy;

internal sealed class DummyWorkerTurnContext(ShortTermGoal goal, string? feasibilityDirective)
{
    internal ShortTermGoal Goal => goal;
    internal string? FeasibilityDirective => feasibilityDirective;

    private DummyWorkerSession.PreparedSession? _prepared;
    private KnowledgeDistributionState? _distribution;
    private int? _knowledgeLength;

    internal DummyWorkerSession.PreparedSession Prepared =>
        _prepared ?? throw new InvalidOperationException("ワーカーセッションが未準備です。");

    internal KnowledgeDistributionState Distribution =>
        _distribution ?? throw new InvalidOperationException("配布状態が未設定です。");

    internal void SetSession(DummyWorkerSession.PreparedSession prepared, KnowledgeDistributionState distribution)
    {
        _prepared = prepared;
        _distribution = distribution;
    }

    internal int KnowledgeLength
    {
        get => _knowledgeLength ?? throw new InvalidOperationException("ナレッジの文字数が未設定です。");
        set => _knowledgeLength = value;
    }
}
