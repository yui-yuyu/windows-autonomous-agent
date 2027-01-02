using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

public sealed partial class GoalCycleEngine
{
    internal sealed record GoalPlan(
        ShortTermGoal Goal, ProposalsResult? Proposals, string? RevisionNote,
        string? BlockedRevision, TokenUsage RoadmapUsage, int? CompletedStepsBefore);

    internal async Task<GoalPlan> PrepareGoalAsync(
        CycleExecutionContext cycle, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;

        // 1. 現状把握
        var assessingTiming = BeginPhaseTiming();
        SetPhase(cycle, CyclePhase.Assessing);
        Log?.Invoke($"[cycle {cycleNumber}] 現状把握: 長期ゴール v{framework.Goal.Version} " +
                    $"『{framework.Goal.Title}』 / バックログ {framework.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");
        RecordPhase(cycle, CyclePhaseKind.Assessing, "現状把握", "エンジン", null,
            assessingTiming, TokenUsage.Zero,
            $"長期ゴール v{framework.Goal.Version}『{framework.Goal.Title}』／" +
            $"未完了バックログ {framework.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");

        // 1.5 ロードマップの用意: 長期ゴールが有効でロードマップが無い（または陳腐化した）
        // 場合は、短期ゴールを切り出す前に生成する。既存の進行中ゴールでも、ここで
        // 初めて生成される。
        var roadmapUsage = await EnsureRoadmapAsync(cycle, cancellationToken);
        // 停滞検知（Issue #37）の基準: このサイクル開始時点の完了ステップ数。
        // 評価後に増えていなければ「進んでいないサイクル」として数える
        var completedStepsBefore = framework.Roadmap?.CompletedCount;

        ShortTermGoal goal;
        ProposalsResult? proposalsResult = null;
        // ロードマップ改訂の処理結果（報告へ残すメモと、確認待ちへ回す却下テキスト）
        string? roadmapRevisionNote = null;
        string? blockedRevisionText = null;

        if (framework.Execution is { Status: ExecutionStatus.Interrupted } interrupted)
        {
            blockedRevisionText = interrupted.BlockedRevision;
            roadmapRevisionNote = interrupted.RevisionNote;
            goal = framework.ShortTermGoals.Single(g => g.Id == interrupted.GoalId);
            goal.Status = ShortTermGoalStatus.Running;
            cycle.GoalTitle = goal.Title;
            Log?.Invoke($"[cycle {cycleNumber}] 実行前に中断した短期ゴール『{goal.Title}』を再開");
        }
        else if (framework.PendingRetryGoalId is { } retryGoalId)
        {
            // やり直し: 提案をやり直さず、同じ短期ゴールを再実行する
            goal = framework.ShortTermGoals.FirstOrDefault(g => g.Id == retryGoalId)
                   ?? throw new InvalidOperationException("やり直し対象の短期ゴールが見つかりません。");
            framework.PendingRetryGoalId = null;
            goal.Status = ShortTermGoalStatus.Running;
            cycle.GoalTitle = goal.Title;
            goal.StartedAt = DateTimeOffset.Now;
            goal.CompletedAt = null;
            goal.ResultSummary = string.Empty;
            goal.Evidence = new List<string>();
            MarkStepInProgress(framework, goal);
            Log?.Invoke($"[cycle {cycleNumber}] やり直し: 短期ゴール『{goal.Title}』を再実行");
            RecordPhase(cycle, CyclePhaseKind.Proposing, "提案", "プランナー", null,
                BeginPhaseTiming(), TokenUsage.Zero,
                $"やり直しのため提案を省略し、短期ゴール『{goal.Title}』を再実行");
        }
        else
        {
            // 2. 短期ゴール生成（候補→優先順位付け、落選はバックログへ）
            SetPhase(cycle, CyclePhase.Proposing);
            var proposingTiming = BeginPhaseTiming();
            proposalsResult = await _frameworkRunners.PlannerFor(framework).ProposeShortTermGoalsAsync(cancellationToken);
            var proposals = proposalsResult.Proposals;
            if (proposals.Count == 0)
            {
                throw new InvalidOperationException("短期ゴール候補が生成されませんでした。");
            }

            // ロードマップ改訂案の処理: 軽微な改訂は理由つきで自律適用し、版と改訂記録を
            // 更新する。自動適用の範囲を超える改訂（完了済みステップの変更、進行中ステップの
            // 完了条件の変更、長期ゴールの完了条件の変更など）は適用せず、長期ゴール変更
            // 提案として確認待ちへ回す。
            if (proposalsResult.RoadmapRevision is { Revisions.Count: > 0 } revision
                && framework.Roadmap is { } currentRoadmap)
            {
                if (RoadmapRevisionService.CreatePlan(currentRoadmap, revision, out var blockedReason) is { } plan)
                {
                    roadmapRevisionNote = CommitRoadmapRevision(
                        framework, currentRoadmap, revision, plan, cycleNumber);
                }
                else
                {
                    blockedRevisionText =
                        $"ロードマップの見直し提案がありましたが、自動適用の範囲を超えるため確認が必要です。" +
                        $"理由: {revision.Reason} / 適用できない理由: {blockedReason} / " +
                        $"内容: {SummarizeRevision(currentRoadmap, revision)}";
                    Log?.Invoke($"[cycle {cycleNumber}] ロードマップ改訂案を適用せず確認待ちへ回します: {blockedReason}");
                }
            }

            var chosen = proposals[0];
            foreach (var rest in proposals.Skip(1))
            {
                framework.Backlog.Add(new BacklogItem
                {
                    Title = rest.Title,
                    Reason = $"落選候補として保持: {rest.Rationale}",
                    Priority = 100 + framework.Backlog.Count,
                });
            }

            // ロードマップがある場合は、候補が示したステップリンクを検証し、
            // 無ければ現在のステップへ紐づける。
            goal = new ShortTermGoal
            {
                Title = chosen.Title,
                Rationale = chosen.Rationale,
                ExpectedArtifact = chosen.ExpectedArtifact,
                BudgetSteps = chosen.BudgetSteps,
                SkillName = chosen.SkillName,
                ToolIds = chosen.ToolIds.ToList(),
                RoadmapStepId = ResolveStepLink(framework, chosen.RoadmapStepId),
                Status = ShortTermGoalStatus.Running,
                StartedAt = DateTimeOffset.Now,
            };
            framework.ShortTermGoals.Add(goal);
            cycle.GoalTitle = goal.Title;
            MarkStepInProgress(framework, goal);
            Log?.Invoke($"[cycle {cycleNumber}] 短期ゴール決定: 『{goal.Title}』" +
                        (goal.RoadmapStepId is not null
                            ? $" / ロードマップ: ステップ『{ResolveStepTitle(framework, goal.RoadmapStepId)}』を前進させる"
                            : string.Empty));
            var proposingSummary =
                $"候補 {proposals.Count} 件から『{chosen.Title}』を採用";
            if (roadmapRevisionNote is not null)
            {
                proposingSummary += $"／{TruncateText(roadmapRevisionNote, 120)}";
            }
            else if (blockedRevisionText is not null)
            {
                proposingSummary += "／ロードマップ改訂案は自動適用せず確認待ちへ回した";
            }
            RecordPhase(cycle, CyclePhaseKind.Proposing, "提案", "プランナー", null,
                proposingTiming, proposalsResult.Usage, proposingSummary);
        }

        return new GoalPlan(goal, proposalsResult, roadmapRevisionNote, blockedRevisionText,
            roadmapUsage, completedStepsBefore);
    }

    internal sealed record FeasibilityResult(GoalFeasibilityRecord Record, string? Directive);

    internal async Task<FeasibilityResult> JudgeFeasibilityAsync(
        CycleExecutionContext cycle, ShortTermGoal goal, List<GoalInfeasibilityDeclaration> declarations,
        int feasibilityRounds, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        var artifactBefore = goal.ExpectedArtifact;
        var skillBefore = goal.SkillName;
        if (feasibilityRounds > _maxFeasibilityRounds)
        {
            // 往復上限: 判断を重ねず、確認待ち（提案形式）へ回す
            var exhaustedRecord = new GoalFeasibilityRecord
            {
                Round = feasibilityRounds,
                Declarations = declarations,
                Decision = GoalFeasibilityDecision.Escalated,
                DecisionReason =
                    $"申告→判断の往復上限（{_maxFeasibilityRounds} 回）に達したため、" +
                    "判断を重ねず確認待ち（提案形式）へ回しました。",
                ExpectedArtifactsBefore = new List<string> { artifactBefore },
                ExpectedArtifactsAfter = new List<string> { artifactBefore },
                SkillBefore = skillBefore,
                SkillAfter = skillBefore,
            };
            goal.FeasibilityRecords.Add(exhaustedRecord);
            Log?.Invoke($"[cycle {cycleNumber}] 実現可能性の往復上限に達したため確認待ちへ回します。");
            return new FeasibilityResult(exhaustedRecord, null);
        }

        var judgingTiming = BeginPhaseTiming();
        var judgment = await _frameworkRunners.PlannerFor(framework).JudgeGoalFeasibilityAsync(
            goal, declarations, cancellationToken);
        cycle.AttemptsUsage = cycle.AttemptsUsage.Add(judgment.Usage);
        string feasibilityDirective;

        // 判断の適用。成立しない判断（空の修正後ゴール、変更になっていない
        // スキル変更）は却下として扱い、理由を記録に残す
        // （自己申告の鵜呑みも、空の是正もしない）。
        var decision = judgment.Decision;
        var decisionReason = judgment.Reason;
        var revisedArtifact = judgment.RevisedExpectedArtifact?.Trim();
        if (decision == GoalFeasibilityDecision.RevisedGoal
            && string.IsNullOrWhiteSpace(revisedArtifact))
        {
            decision = GoalFeasibilityDecision.Rejected;
            decisionReason += "（修正後の期待成果物が空だったため、エンジン側で却下として扱いました）";
        }
        if (decision == GoalFeasibilityDecision.ChangedSkill
            && string.Equals(judgment.NewSkillName, goal.SkillName,
                StringComparison.OrdinalIgnoreCase))
        {
            decision = GoalFeasibilityDecision.Rejected;
            decisionReason += "（変更後のスキルが現在と同じだったため、エンジン側で却下として扱いました）";
        }

        switch (decision)
        {
            case GoalFeasibilityDecision.RevisedGoal:
                goal.ExpectedArtifact = revisedArtifact!;
                if (!string.IsNullOrWhiteSpace(judgment.RevisedRationale))
                {
                    goal.Rationale = judgment.RevisedRationale.Trim();
                }
                feasibilityDirective =
                    "ゴールの実現可能性の申告を受け、プランナーが作業開始前の是正として" +
                    $"ゴールを修正しました。理由: {decisionReason}\n" +
                    $"修正後の期待する成果物: {goal.ExpectedArtifact}\n" +
                    $"狙い: {goal.Rationale}\n" +
                    "この修正後のゴールで実行してください。";
                break;
            case GoalFeasibilityDecision.ChangedSkill:
                goal.SkillName = judgment.NewSkillName;
                goal.ToolIds = judgment.ToolIds.ToList();
                feasibilityDirective =
                    "ゴールの実現可能性の申告を受け、プランナーがスキル（使えるツール）を" +
                    $"変更しました。変更後のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}。" +
                    $"理由: {decisionReason}\nゴールは変更されていません。この構成で実行してください。";
                break;
            default:
                feasibilityDirective =
                    "ゴールの実現可能性の申告は、プランナーの判断で退けられました。" +
                    $"理由: {decisionReason}\nゴールとスキルは変更されていません。" +
                    "与えられたツールの範囲で工夫して、そのまま実行してください。";
                break;
        }
        // ゴール修正・スキル変更でもワーカー文脈は破棄しない（Issue #29）。
        // 判断の指示（修正後のゴール・変更後のスキル）は次の実行プロンプトで
        // 明示され、スキル変更時は実行側が履歴を保持したままエージェント
        // （指示＋ツール）だけを作り直す

        var record = new GoalFeasibilityRecord
        {
            Round = feasibilityRounds,
            Declarations = declarations,
            Decision = decision,
            DecisionReason = decisionReason,
            ExpectedArtifactsBefore = new List<string> { artifactBefore },
            ExpectedArtifactsAfter = new List<string> { goal.ExpectedArtifact },
            SkillBefore = skillBefore,
            SkillAfter = goal.SkillName,
        };
        goal.FeasibilityRecords.Add(record);
        Log?.Invoke($"[cycle {cycleNumber}] 実現可能性の判断: {FeasibilityDecisionLabel(decision)}" +
                    $" - {TruncateText(decisionReason, 120)}");
        RecordPhase(cycle, CyclePhaseKind.FeasibilityCheck, "ゴールの実現可能性確認", "プランナー",
            1, judgingTiming, judgment.Usage,
            $"{FeasibilityDecisionLabel(decision)}: {TruncateText(decisionReason, 140)}");
        return new FeasibilityResult(record, feasibilityDirective);
    }
}
