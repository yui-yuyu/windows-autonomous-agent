using Agent.Core.Engine.Runners.Verifier;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

public sealed partial class GoalCycleEngine
{
    private async Task SaveExecutionAsync()
    {
        if (_persistExecution is not null && await _persistExecution() != Agent.Core.State.StateSaveResult.Saved)
            throw new IOException("実行チェックポイントを保存できませんでした。");
    }

    private static void EndExecution(CycleExecutionContext cycle, ExecutionStatus status, bool published = false)
    {
        if (cycle.SelectedGoal is not { } goal || cycle.Framework.Execution is not { Status: ExecutionStatus.Running } run)
            return;
        if (!published && goal.Status == ShortTermGoalStatus.Running)
            goal.Status = status == ExecutionStatus.Cancelled ? ShortTermGoalStatus.Cancelled : ShortTermGoalStatus.Failed;
        cycle.Framework.Execution = run with { Status = status, Stage = published ? ExecutionStage.Published : run.Stage };
    }

    internal sealed record GoalExecution(
        ExecutionResult Execution, List<GoalFeasibilityRecord> FeasibilityRecords, bool FeasibilityExhausted);

    internal async Task<GoalExecution> ExecuteGoalAsync(
        CycleExecutionContext cycle, ShortTermGoal goal, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        // ゴールの実現可能性の申告（Issue #27、#30 で再定義）: 実行冒頭でワーカーが
        // 「与えられたツールではゴール自体を実現できない」と申告した場合は、作業に
        // 入る前にプランナーが判断する（ゴール修正／スキル変更／却下）。ゴール修正は
        // 作業開始前の是正として記録し、作業途中の緩和には使わない。往復には上限が
        // あり、上限まで解消しない場合は実行へ進まず確認待ち（提案形式）へ回す。
        // 実行自体の例外は従来どおり呼び出し側へ伝播させる。
        var feasibilityRecords = new List<GoalFeasibilityRecord>();
        var feasibilityRounds = 0;
        var feasibilityExhausted = false;
        string? feasibilityDirective = null;
        ExecutionResult execution;
        cycle.AttemptNumber = 1;

        // 実行。実現可能性の申告が出たらプランナーの判断を挟んで実行し直す
        // （申告ターンは試行として数えない）。
        while (true)
        {
            if (framework.Execution is { Status: ExecutionStatus.Running } run)
            {
                framework.Execution = run with { Stage = ExecutionStage.Executing,
                    AttemptId = feasibilityRounds == 0 ? run.AttemptId : Guid.NewGuid() };
                await SaveExecutionAsync();
                cancellationToken.ThrowIfCancellationRequested();
                if (framework.Status != GoalFrameworkStatus.Active || framework.Id != run.FrameworkId
                    || framework.Goal.Status != LongTermGoalStatus.Active || goal.Id != run.GoalId
                    || framework.Goal.Version != run.GoalVersion || framework.CurrentScheduleRunNumber != run.ScheduleRunNumber)
                    throw new InvalidOperationException("実行対象が変更されました。");
            }
            SetPhase(cycle, CyclePhase.Executing, 1);
            var executingTiming = BeginPhaseTiming();
            execution = await _frameworkRunners.WorkerFor(framework).ExecuteAsync(
                goal, feasibilityDirective, cancellationToken);
            var declarations = FilterFeasibilityDeclarations(execution.GoalInfeasibility);
            if (declarations.Count == 0)
            {
                RecordPhase(cycle, CyclePhaseKind.Executing, "実行", "ワーカー", 1,
                    executingTiming, execution.Usage,
                    $"ステップ {execution.Steps?.Count ?? 0} 件／{TruncateText(execution.Summary, 140)}",
                    execution.Steps?.Sum(step => step.DurationMilliseconds) ?? 0);
                break;
            }

            feasibilityRounds++;
            cycle.AttemptsUsage = cycle.AttemptsUsage.Add(execution.Usage);
            Log?.Invoke($"[cycle {cycleNumber}] ゴールの実現可能性の申告（{feasibilityRounds} 回目）: " +
                        string.Join(" / ", declarations.Select(
                            d => $"「{TruncateText(d.Target, 60)}」: {TruncateText(d.Reason, 80)}")));
            RecordPhase(cycle, CyclePhaseKind.FeasibilityCheck, "ゴールの実現可能性確認", "ワーカー",
                1, executingTiming, execution.Usage,
                $"実現可能性の申告 {declarations.Count} 件: " +
                string.Join(" / ", declarations.Select(d => $"「{TruncateText(d.Target, 60)}」")),
                execution.Steps?.Sum(step => step.DurationMilliseconds) ?? 0);

            var judgment = await JudgeFeasibilityAsync(
                cycle, goal, declarations, feasibilityRounds, cancellationToken);
            feasibilityRecords.Add(judgment.Record);
            if (judgment.Directive is null)
            {
                feasibilityExhausted = true;
                break;
            }
            feasibilityDirective = judgment.Directive;
        }
        return new GoalExecution(execution, feasibilityRecords, feasibilityExhausted);
    }

    internal sealed record CheckedExecution(
        GoalExecution Work, DirectionCheckResult? Direction, DirectionCheckRecord? DirectionRecord, bool MajorDrift);

    internal async Task<CheckedExecution> CheckDirectionAsync(
        CycleExecutionContext cycle, ShortTermGoal goal, GoalExecution work, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        var (execution, _, feasibilityExhausted) = work;
        // 3. 実行 → 4. 方向確認（Issue #30）
        // 検証者は完了判定をせず、作業が目的・範囲から外れていないかだけを粗い2値で
        // 確認する。検証不合格→改善リトライのループは無く、実行は1回だけ。
        // 方向確認。実現可能性が往復上限まで解消しなかった場合は実行自体が
        // 行われていないため、方向確認も行わない。
        DirectionCheckResult? direction = null;
        if (!feasibilityExhausted)
        {
            SetPhase(cycle, CyclePhase.DirectionChecking, 1);
            var directionTiming = BeginPhaseTiming();
            direction = await _verifier.CheckDirectionAsync(framework, goal, execution, cancellationToken);
            RecordPhase(cycle, CyclePhaseKind.DirectionCheck, "方向確認", "検証者", 1,
                directionTiming, direction.Usage, BuildDirectionPhaseSummary(direction));
            Log?.Invoke($"[cycle {cycleNumber}] 方向確認: " +
                        $"{(direction.OnTrack ? "軌道上" : DirectionText.SeverityLabel(direction.Severity))}" +
                        $" - {direction.Notes}");
        }

        var directionRecord = direction is null
            ? null
            : new DirectionCheckRecord
            {
                OnTrack = direction.OnTrack,
                Severity = direction.OnTrack ? DriftSeverity.None : direction.Severity,
                DriftReason = direction.DriftReason,
                Evidence = direction.Evidence,
                Notes = direction.Notes,
                CheckedAt = DateTimeOffset.Now,
            };
        // 往復上限で終わった場合、最後の execution は申告ターンであり、その使用量は
        // 申告フェーズとして既に計上済み。二重計上しないよう試行分には含めない
        // （フェーズ合計＝サイクル合計を保つ）
        var attemptUsage = (feasibilityExhausted ? TokenUsage.Zero : execution.Usage)
            .Add(direction?.Usage ?? TokenUsage.Zero).Normalized();
        cycle.AttemptsUsage = cycle.AttemptsUsage.Add(attemptUsage);
        cycle.Attempts.Add(new CycleAttempt
        {
            AttemptNumber = 1,
            ExecutionSummary = execution.Summary,
            Evidence = execution.Evidence.ToList(),
            Steps = execution.Steps?.ToList() ?? new List<AttemptStep>(),
            DirectionCheck = directionRecord,
            InputTokens = attemptUsage.InputTokens,
            OutputTokens = attemptUsage.OutputTokens,
            TotalTokens = attemptUsage.TotalTokens,
            CachedReadTokens = attemptUsage.CachedReadTokens,
            CacheWriteTokens = attemptUsage.CacheWriteTokens,
        });

        goal.ResultSummary = execution.Summary;
        goal.Evidence = execution.Evidence.ToList();
        // 完了の判断はワーカーの自己確認とプランナーのステップ評価で行う。
        // 重大な逸脱・実行失敗・実現可能性の往復上限は確認待ち（Escalated）にする。
        var majorDrift = direction is { OnTrack: false, Severity: DriftSeverity.Major };
        goal.Status = feasibilityExhausted || majorDrift || !execution.Succeeded
            ? ShortTermGoalStatus.Escalated
            : ShortTermGoalStatus.Completed;
        goal.CompletedAt = DateTimeOffset.Now;

        // ワーカー文脈は短期ゴールをまたいで維持する（Issue #29）。方向確認の結果や
        // 確認待ちの有無にかかわらずセッションは破棄せず、次の短期ゴール
        // （またはやり直し）へ引き継ぐ。作り直しは長期ゴールの版上げ
        // （紐づけ不一致）・枠組みアーカイブ・実行中止のときだけ

        return new CheckedExecution(work, direction, directionRecord, majorDrift);
    }
}
