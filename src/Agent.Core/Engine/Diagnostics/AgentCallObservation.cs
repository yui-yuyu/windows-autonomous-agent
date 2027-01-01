using Agent.Core.Engine.Runners.Shared;

namespace Agent.Core.Engine.Diagnostics;

/// <summary>
/// 呼び出し種別に対する観測用の文字列一式。
/// LogKind はセッションログのファイル名と session フィールド、
/// RoleName はセッションログの role（単発実行ではエージェント名も兼ねる）、
/// TimingRole / TimingOperation は計測記録の表示名。
/// </summary>
internal readonly record struct AgentCallObservation(
    string LogKind,
    string RoleName,
    string TimingRole,
    string TimingOperation);

/// <summary>
/// <see cref="AgentCallKind"/> から観測用文字列への対応表（観測側の関心事）。
/// ログを継続して分析できるよう、出力する文字列は固定する。
/// </summary>
internal static class AgentCallKindObservation
{
    internal static AgentCallObservation Observation(this AgentCallKind kind) => kind switch
    {
        AgentCallKind.WorkerExecuteNew =>
            new("execute", AgentNames.Worker, "ワーカー", "実行"),
        AgentCallKind.WorkerExecuteSameGoal =>
            new("execute-continue", AgentNames.Worker, "ワーカー", "実行"),
        AgentCallKind.WorkerExecuteNextGoal =>
            new("execute-next-goal", AgentNames.Worker, "ワーカー", "実行"),
        AgentCallKind.PlannerRoadmap =>
            new("planner-roadmap", AgentNames.Planner, "プランナー", "ロードマップ生成"),
        AgentCallKind.PlannerRoadmapEvaluation =>
            new("planner-roadmap-eval", AgentNames.Planner, "プランナー", "ロードマップ評価"),
        AgentCallKind.PlannerProposal =>
            new("planner-propose", AgentNames.Planner, "プランナー", "提案"),
        AgentCallKind.PlannerCycleReport =>
            new("planner-report", AgentNames.Planner, "プランナー", "結果報告"),
        AgentCallKind.PlannerSupervisorInstruction =>
            new("planner-supervisor-instruction", AgentNames.Planner, "プランナー", "上司指示の投入"),
        AgentCallKind.PlannerFeasibility =>
            new("planner-feasibility", AgentNames.Planner, "プランナー", "実現可能性判断"),
        AgentCallKind.PlannerRoadmapOneShot =>
            new("roadmap", AgentNames.RoadmapPlanner, "プランナー", "ロードマップ生成"),
        AgentCallKind.PlannerRoadmapEvaluationOneShot =>
            new("roadmap-eval", AgentNames.RoadmapEvaluator, "プランナー", "ロードマップ評価"),
        AgentCallKind.PlannerProposalOneShot =>
            new("propose", AgentNames.Proposer, "プランナー", "提案"),
        AgentCallKind.PlannerFeasibilityOneShot =>
            new("feasibility", AgentNames.Planner, "プランナー", "実現可能性判断"),
        AgentCallKind.FrontDeskChat =>
            new("front-chat", AgentNames.FrontDesk, "窓口", "窓口チャット"),
        AgentCallKind.FrontDeskReport =>
            new("front-report", AgentNames.FrontDesk, "窓口", "報告配達文生成"),
        AgentCallKind.VerifierDirectionCheck =>
            new("direction-check", AgentNames.Verifier, "検証者", "方向確認"),
        AgentCallKind.CuratorKnowledgeCuration =>
            new("knowledge-curate", AgentNames.KnowledgeCurator, "整理役", "ナレッジ整理"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };
}
