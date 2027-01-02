using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Verifier;
using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

public sealed partial class GoalCycleEngine
{
    // 評価・報告のたびに同じ報告を更新し、累計と確認待ちは公開直前に確定する。
    internal sealed record ReportResult(CycleReport Report, TokenUsage Usage, string? Escalation);

    internal ReportResult DraftReport(CycleExecutionContext cycle, GoalPlan plan, CheckedExecution outcome)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        var (goal, proposalsResult, _, blockedRevisionText, roadmapUsage, _) = plan;
        var (work, direction, directionRecord, majorDrift) = outcome;
        var (execution, feasibilityRecords, feasibilityExhausted) = work;
        // 5. 振り返りと状態更新
        SetPhase(cycle, CyclePhase.Updating);

        // トークン消費: サイクル合計（提案＋実行・方向確認＋ロードマップ生成）を
        // 報告へ、累計を状態へ積む。ロードマップ評価の分は評価後に加算し直すため、
        // 状態への累計反映とログ出力は報告の確定後（評価の後）に行う。
        var cycleUsage = (proposalsResult?.Usage ?? TokenUsage.Zero)
            .Add(cycle.AttemptsUsage).Add(roadmapUsage).Normalized();

        // 確認型事項の判定: ゴールの実現可能性が往復上限まで解消しない場合、
        // 重大な逸脱が検知された場合、実行自体が完了しなかった場合、または
        // 長期ゴールの変更提案がある場合は上司役の確認が要る。確認事項は
        // 「方針を教えて」ではなく、経過・残る論点・推奨案を添えた提案形式で出す。
        // 軽微な逸脱は確認待ちにせず、プランナーへの結果報告に含めて次の
        // 短期ゴールで軌道修正する。
        var escalationReasons = new List<string>();
        if (feasibilityExhausted)
        {
            escalationReasons.Add(BuildFeasibilityEscalation(feasibilityRecords));
        }
        else if (majorDrift)
        {
            escalationReasons.Add(BuildMajorDriftEscalation(goal, execution, direction!));
        }
        else if (!execution.Succeeded)
        {
            escalationReasons.Add(BuildExecutionFailureEscalation(goal, execution, direction));
        }
        // 適用できなかったロードマップ改訂案は、長期ゴール変更提案として確認待ちへ回す
        var goalChangeProposal = proposalsResult?.LongTermGoalChangeProposal ?? blockedRevisionText;
        if (goalChangeProposal is not null)
        {
            escalationReasons.Add("長期ゴールの変更提案があります。承認の可否を確認してください。");
        }
        string? escalation = escalationReasons.Count > 0 ? string.Join(" ", escalationReasons) : null;
        var minorDrift = direction is { OnTrack: false, Severity: DriftSeverity.Minor };
        string? noEscalationReason = escalation is null
            ? (minorDrift
                ? "方向確認で軽微な逸脱が検知されたが、プランナーへ報告して次の短期ゴールで軌道修正するため自己完結で進行。"
                : "方向確認で軌道上と判定され、不可逆操作も無かったため自己完結で進行。") +
              (feasibilityRecords.Count > 0
                  ? $"実現可能性の申告 {feasibilityRecords.Count} 件は作業開始前にプランナーが判断して解消した。"
                  : string.Empty)
            : null;

        var report = new CycleReport
        {
            CycleNumber = cycleNumber,
            StartedAt = cycle.StartedAt,
            FinishedAt = DateTimeOffset.Now,
            ShortTermGoalTitle = goal.Title,
            ShortTermGoalId = goal.Id,
            Outcome = goal.Status,
            CompletedSummary = execution.Summary,
            VerificationEvidence = goal.Evidence.ToList(),
            DirectionCheck = directionRecord,
            Attempts = cycle.Attempts,
            GoalFeasibilityRecords = feasibilityRecords,
            Phases = cycle.Phases,
            ProgressNote = $"長期ゴール『{framework.Goal.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。",
            RoadmapStepId = goal.RoadmapStepId,
            RoadmapStepTitle = ResolveStepTitle(framework, goal.RoadmapStepId),
            // 定時実行のサイクルには実行回と発火時刻を刻む（Issue #32）
            ScheduleRunNumber = framework.CurrentScheduleRunNumber,
            ScheduleScheduledFor = framework.CurrentScheduleRunScheduledFor,
            NextProposal = framework.Backlog
                .Where(i => i.Status == BacklogItemStatus.Pending)
                .OrderBy(i => i.Priority)
                .Select(i => i.Title)
                .FirstOrDefault() ?? "（バックログ空。次サイクルで新規生成）",
            LongTermGoalChangeProposal = goalChangeProposal,
            ProposedGoalTitle = proposalsResult?.ProposedGoalTitle,
            ProposedGoalDescription = proposalsResult?.ProposedGoalDescription,
            EscalationReason = escalation,
            NoEscalationReason = noEscalationReason,
            InputTokens = cycleUsage.InputTokens,
            OutputTokens = cycleUsage.OutputTokens,
            TotalTokens = cycleUsage.TotalTokens,
            CachedReadTokens = cycleUsage.CachedReadTokens,
            CacheWriteTokens = cycleUsage.CacheWriteTokens,
        };
        return new ReportResult(report, cycleUsage, escalation);
    }

    internal async Task<ReportResult> EvaluateReportAsync(
        CycleExecutionContext cycle, GoalPlan plan, ReportResult draft, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        var (report, cycleUsage, escalation) = draft;
        var roadmapRevisionNote = plan.RevisionNote;
        var completedStepsBefore = plan.CompletedStepsBefore;
        // ロードマップ評価: ステップ状態の更新と長期ゴールの達成判定。
        // 確認待ちに入るサイクルでは行わない（上司役の判断でゴール自体が変わりうるため、
        // 評価は次サイクル以降に持ち越す）。評価に失敗してもサイクルは止めず、
        // ステップ状態を据え置いて次サイクルで再評価する。
        if (framework.Roadmap is { } roadmap)
        {
            if (escalation is not null)
            {
                report.RoadmapNote =
                    $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                    "（確認待ちのためステップ評価は次サイクル以降に持ち越し）";
                RecordPhase(cycle, CyclePhaseKind.RoadmapEvaluation, "ロードマップ評価", "プランナー", null,
                    BeginPhaseTiming(), TokenUsage.Zero,
                    "確認待ちのためステップ評価は次サイクル以降に持ち越し");
            }
            else
            {
                var evaluationTiming = BeginPhaseTiming();
                RoadmapEvaluationResult? evaluation = null;
                var evaluationFailed = false;
                try
                {
                    evaluation = await _frameworkRunners.PlannerFor(framework).EvaluateRoadmapAsync(report, cancellationToken);
                    cycleUsage = cycleUsage.Add(evaluation.Usage).Normalized();
                    ApplyRoadmapEvaluation(framework, roadmap, evaluation, report, cycleNumber);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    evaluationFailed = true;
                    Log?.Invoke($"[cycle {cycleNumber}] ロードマップ評価に失敗しました" +
                                $"（ステップ状態は据え置き、次サイクルで再評価します）: {ex.Message}");
                    report.RoadmapNote =
                        $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                        "（このサイクルの評価に失敗したため状態は据え置き）";
                }
                var evaluationSummary = evaluationFailed
                    ? "評価に失敗したためステップ状態は据え置き（次サイクルで再評価）"
                    : $"ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (report.LongTermGoalAchieved ? "／長期ゴールの達成条件を満たす" : string.Empty) +
                      (evaluation is not null && !string.IsNullOrWhiteSpace(evaluation.RevisionNote)
                          ? "／ロードマップ改訂の申し送りあり（教訓に記録）"
                          : string.Empty);
                RecordPhase(cycle, CyclePhaseKind.RoadmapEvaluation, "ロードマップ評価", "プランナー", null,
                    evaluationTiming, evaluation?.Usage ?? TokenUsage.Zero, evaluationSummary);
            }
            // 進捗メモにもロードマップの現在地を残す（評価の成否にかかわらず）
            report.ProgressNote =
                (report.ScheduleRunNumber is { } runNumber
                    ? $"定時実行 第{runNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）: "
                    : string.Empty) +
                $"長期ゴール『{framework.Goal.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。" +
                $"ロードマップはステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了。" +
                (report.LongTermGoalAchieved
                    ? framework.ScheduleId is not null
                        ? "今回分を達成し、次回待ちへ戻ります。"
                        : "長期ゴールを達成しました。"
                    : string.Empty);
            // 評価で増えたトークンを報告へ反映する
            report.InputTokens = cycleUsage.InputTokens;
            report.OutputTokens = cycleUsage.OutputTokens;
            report.TotalTokens = cycleUsage.TotalTokens;
            report.CachedReadTokens = cycleUsage.CachedReadTokens;
            report.CacheWriteTokens = cycleUsage.CacheWriteTokens;
        }

        // 自律適用したロードマップ改訂があれば、報告のロードマップ欄へ併記する
        if (roadmapRevisionNote is not null)
        {
            report.RoadmapNote = report.RoadmapNote is null
                ? roadmapRevisionNote
                : roadmapRevisionNote + "\n" + report.RoadmapNote;
        }

        // 停滞検知（Issue #37）: 検知はプランナー任せにせずコード側で決定的に行う。
        // ロードマップ評価で完了ステップ数が増えた（または達成した）サイクルでは
        // カウンタをリセットし、増えなかったサイクルでは数える。ロードマップ改訂で
        // ステップが変わっても、完了数が増えていなければリセットしない
        // （改訂で検知を逃れられないようにするため）。確認待ちに入るサイクルは
        // 評価を持ち越すため数えず、既に止まっているので検知もしない。
        // 閾値に達したら、無限ループを止めて確認待ちへ回し、配達で伝える。
        if (escalation is null && framework.Roadmap is { } roadmapNow
            && completedStepsBefore is { } completedBefore)
        {
            if (report.LongTermGoalAchieved
                || roadmapNow.CompletedCount > completedBefore)
            {
                framework.CyclesWithoutStepProgress = 0;
            }
            else
            {
                framework.CyclesWithoutStepProgress++;
                if (_stagnationCycleLimit > 0
                    && framework.CyclesWithoutStepProgress >= _stagnationCycleLimit)
                {
                    var currentStep = roadmapNow.CurrentStep;
                    report.StagnationDetected = true;
                    escalation =
                        $"停滞を検知しました。ロードマップのステップ" +
                        (currentStep is not null
                            ? $"『{currentStep.Title}』"
                            : string.Empty) +
                        $"で、完了ステップ数が増えないまま {framework.CyclesWithoutStepProgress} サイクル回っています" +
                        $"（ステップ {roadmapNow.CompletedCount}/{roadmapNow.Steps.Count} 完了）。" +
                        "このままでは同じ作業を繰り返すおそれがあるため、確認待ちにしました。" +
                        "方向修正（進め方の指示）／やり直し／ゴール更新のいずれかで応答してください。" +
                        "ゴールやステップの完了条件が、与えられた手段では満たせない形になっていないかも" +
                        "あわせて確認してください（例:「伝える」こと自体は配達の仕組みが担うため、" +
                        "伝える内容を用意した時点で完了とする形が適切です）。";
                    report.EscalationReason = escalation;
                    report.NoEscalationReason = null;
                    Log?.Invoke($"[cycle {cycleNumber}] 停滞検知: 完了ステップ数が増えないまま " +
                                $"{framework.CyclesWithoutStepProgress} サイクル回ったため確認待ちへ回します。");
                }
            }
        }

        return new ReportResult(report, cycleUsage, escalation);
    }

    internal async Task<ReportResult> ReportToPlannerAsync(
        CycleExecutionContext cycle, ReportResult evaluated, CancellationToken cancellationToken)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        var (report, cycleUsage, escalation) = evaluated;
        // サイクル結果をプランナーへ報告し、次の提案の前に文脈へ蓄積させる（Phase A）。
        // 報告に失敗してもサイクルは止めない（事実は状態側にも残っている）。
        var feedTiming = BeginPhaseTiming();
        var feedUsage = TokenUsage.Zero;
        var feedFailed = false;
        try
        {
            feedUsage = await _frameworkRunners.PlannerFor(framework).ReportCycleResultAsync(report, cancellationToken);
            if (feedUsage.TotalTokens > 0 || feedUsage.InputTokens > 0 || feedUsage.OutputTokens > 0)
            {
                cycleUsage = cycleUsage.Add(feedUsage).Normalized();
                report.InputTokens = cycleUsage.InputTokens;
                report.OutputTokens = cycleUsage.OutputTokens;
                report.TotalTokens = cycleUsage.TotalTokens;
                report.CachedReadTokens = cycleUsage.CachedReadTokens;
                report.CacheWriteTokens = cycleUsage.CacheWriteTokens;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            feedFailed = true;
            Log?.Invoke($"[cycle {cycleNumber}] プランナーへのサイクル結果報告に失敗しました" +
                        $"（この回の文脈蓄積はスキップします）: {ex.Message}");
        }
        RecordPhase(cycle, CyclePhaseKind.CycleResultReport, "プランナーへの結果報告", "プランナー", null,
            feedTiming, feedUsage,
            feedFailed
                ? "プランナーへの報告に失敗（この回の文脈蓄積はスキップ）"
                : "サイクル結果をプランナーへ報告し、次の提案の文脈へ蓄積");

        return new ReportResult(report, cycleUsage, escalation);
    }

    // 作業完了後の外部取消では番号と消費量だけを確定し、下書きを配達対象にしない。
    private void CommitCycle(CycleExecutionContext cycle, TokenUsage usage, CycleReport? report)
    {
        var framework = cycle.Framework;
        framework.CycleCount = cycle.CycleNumber;
        if (report is not null)
        {
            framework.Reports.Add(report);
        }
        AddUsageTotals(framework, usage);
        cycle.LiveUsage = TokenUsage.Zero;
        _state.LastUpdatedAt = DateTimeOffset.Now;
    }

    internal CycleReport PublishReport(CycleExecutionContext cycle, ReportResult final)
    {
        var framework = cycle.Framework;
        var cycleNumber = cycle.CycleNumber;
        if (!cycle.TryClose(out var reason))
            throw new InvalidOperationException("サイクルは確定済みです。");
        if (reason is not null)
            return BuildSupervisorCancelledReport(cycle, reason);

        var (report, cycleUsage, escalation) = final;
        // トークン消費の累計を状態へ反映する（ロードマップ評価分を含む最終値で。
        // 全体累計と、この枠組みの累計の両方へ積む）
        CommitCycle(cycle, cycleUsage, report);
        if (report.LongTermGoalAchieved)
            CommitAchievement(framework, report);

        Log?.Invoke($"[cycle {cycleNumber}] トークン消費: 入力 {cycleUsage.InputTokens}" +
                    $"（読 {cycleUsage.CachedReadTokens}／書 {cycleUsage.CacheWriteTokens}） / " +
                    $"出力 {cycleUsage.OutputTokens} / 合計 {cycleUsage.TotalTokens}" +
                    $"（累計 {_state.TotalTokens}）");

        // 状態へ累計を反映したので、途中経過の見込みは確定値に一致させる
        EmitTokenProgress(cycle);

        if (escalation is not null)
        {
            // 確認待ちに入る。応答があるまで次サイクルへ進まない（状態に保存され、再起動後も維持される）
            framework.PendingAttentionCycleNumber = cycleNumber;
            SetPhase(cycle, CyclePhase.WaitingForSupervisor);
            Log?.Invoke($"[cycle {cycleNumber}] 確認待ち: {escalation}");
        }
        else
        {
            SetPhase(cycle, CyclePhase.Completed);
        }
        EndExecution(cycle, report.Outcome == ShortTermGoalStatus.Completed
            ? ExecutionStatus.Completed : ExecutionStatus.Failed, published: true);
        ReportProduced?.Invoke(report);
        if (escalation is not null)
        {
            AttentionRequired?.Invoke(report);
        }
        return report;
    }
}
