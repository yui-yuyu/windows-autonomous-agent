using Agent.Core.Engine.Diagnostics;

namespace Agent.Core.Engine.Runners.Shared;

/// <summary>
/// エージェント名・役割名の正本（Issue #53 続き）。
/// エージェント生成時の Name と、観測側の役割名
/// （<see cref="AgentCallKindObservation"/> の RoleName）の両方がここを参照し、
/// 同じ文字列を複数箇所に書かない。単発実行のエージェント名は
/// 対応表の RoleName をそのまま使うため、ここが単一の定義になる。
/// </summary>
internal static class AgentNames
{
    internal const string Worker = "Worker";
    internal const string Planner = "Planner";
    internal const string FrontDesk = "FrontDesk";
    internal const string RoadmapPlanner = "RoadmapPlanner";
    internal const string RoadmapEvaluator = "RoadmapEvaluator";
    internal const string Proposer = "Proposer";
    internal const string Verifier = "Verifier";
    internal const string KnowledgeCurator = "KnowledgeCurator";
}

/// <summary>
/// エージェント呼び出しの意味上の種別（Issue #53 続き）。
/// Runner はこの種別だけを観測側へ渡し、セッションログの種別名や
/// 役割名、計測表示名といった観測用の文字列は持たない。
/// 文字列への対応付けは <see cref="AgentCallKindObservation"/> に集約する。
/// </summary>
internal enum AgentCallKind
{
    /// <summary>ワーカー実行（新規セッション）。</summary>
    WorkerExecuteNew,

    /// <summary>ワーカー実行（同じ短期ゴールの継続）。</summary>
    WorkerExecuteSameGoal,

    /// <summary>ワーカー実行（次の短期ゴール）。</summary>
    WorkerExecuteNextGoal,

    /// <summary>プランナーのロードマップ生成（継続セッション）。</summary>
    PlannerRoadmap,

    /// <summary>プランナーのロードマップ評価（継続セッション）。</summary>
    PlannerRoadmapEvaluation,

    /// <summary>プランナーの短期ゴール提案（継続セッション）。</summary>
    PlannerProposal,

    /// <summary>プランナーへのサイクル結果報告（継続セッション）。</summary>
    PlannerCycleReport,

    /// <summary>プランナーへの上司指示投入（継続セッション）。</summary>
    PlannerSupervisorInstruction,

    /// <summary>プランナーの実現可能性判断（継続セッション）。</summary>
    PlannerFeasibility,

    /// <summary>プランナーのロードマップ生成（応答解釈失敗時の単発再試行）。</summary>
    PlannerRoadmapOneShot,

    /// <summary>プランナーのロードマップ評価（応答解釈失敗時の単発再試行）。</summary>
    PlannerRoadmapEvaluationOneShot,

    /// <summary>プランナーの短期ゴール提案（応答解釈失敗時の単発再試行）。</summary>
    PlannerProposalOneShot,

    /// <summary>プランナーの実現可能性判断（応答解釈失敗時の単発再試行）。</summary>
    PlannerFeasibilityOneShot,

    /// <summary>窓口チャット（継続セッション）。</summary>
    FrontDeskChat,

    /// <summary>窓口の報告配達文生成（使い捨てセッション）。</summary>
    FrontDeskReport,

    /// <summary>検証者の方向確認（単発）。</summary>
    VerifierDirectionCheck,

    /// <summary>整理役の共有ナレッジ整理（単発）。</summary>
    CuratorKnowledgeCuration,
}
