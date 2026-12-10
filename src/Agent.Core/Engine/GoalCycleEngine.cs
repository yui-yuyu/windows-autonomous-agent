using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>ゴールサイクルのフェーズ（外側の状態遷移はコードで固定）。</summary>
public enum CyclePhase
{
    Assessing,
    Proposing,
    Executing,
    Verifying,
    Updating,
    Completed,
    Escalated,
    /// <summary>確認型事項について上司役の応答を待っている（次サイクルへ進まない）。</summary>
    WaitingForSupervisor,
}

/// <summary>
/// ゴールサイクル: 現状把握 → 短期ゴール生成 → 実行 → 自己検証 → 振り返り・状態更新 → 継続判定。
/// 内側の実行だけを IAgentRunner（将来はMAF）に委ねる。
/// 検証が不合格の場合は、まず検証の指摘をフィードバックして改善・再実行を上限まで
/// 自分で試す（検証フィードバックループ）。それでも不合格なら、試行の経過と残る論点・
/// 推奨案を添えた「提案形式」で確認待ちにする。
/// 確認型事項（リトライ上限後も検証不合格・長期ゴール変更提案など）が出たサイクルでは
/// 確認待ちで停止し、上司役の応答（承認／方向修正／やり直し／ゴール更新）があるまで次へ進まない。
/// ロードマップ: 長期ゴールが有効でロードマップが無い場合はサイクル開始前に生成し、
/// 短期ゴールはロードマップのステップに紐づけて切り出す。振り返りではステップ状態を
/// 評価・更新し、全ステップ完了かつ完了条件を満たせば長期ゴールを達成（Achieved）と
/// して完了報告を出し、連続実行を止める。
/// </summary>
public sealed class GoalCycleEngine
{
    private readonly IAgentRunner _runner;
    private readonly AgentState _state;
    private readonly int _maxVerificationRetries;

    public GoalCycleEngine(IAgentRunner runner, AgentState state, int maxVerificationRetries = 2)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _maxVerificationRetries = Math.Max(0, maxVerificationRetries);
    }

    /// <summary>検証不合格時の改善リトライ上限（回数）。実行は最大で 1＋この値 回まで行う。</summary>
    public int MaxVerificationRetries => _maxVerificationRetries;

    public AgentState State => _state;
    public CyclePhase Phase { get; private set; } = CyclePhase.Assessing;
    public bool IsPaused { get; private set; }

    /// <summary>上司役の応答待ちで停止中かどうか。状態に保存されるため再起動後も維持される。</summary>
    public bool IsAwaitingSupervisorResponse => _state.PendingAttentionCycleNumber is not null;

    /// <summary>確認待ち中の報告（なければ null）。</summary>
    public CycleReport? PendingAttentionReport =>
        _state.PendingAttentionCycleNumber is { } cycle
            ? _state.Reports.FirstOrDefault(r => r.CycleNumber == cycle)
            : null;

    /// <summary>フェーズ遷移や判断理由のログ（「相談しなかった理由」の記録先も兼ねる）。</summary>
    public event Action<string>? Log;
    /// <summary>サイクル完了ごとに報告を発行する。</summary>
    public event Action<CycleReport>? ReportProduced;
    /// <summary>確認型事項で確認待ちに入ったときに発行する（通知用）。</summary>
    public event Action<CycleReport>? AttentionRequired;
    /// <summary>上司役の応答が記録されたときに発行する。</summary>
    public event Action<CycleReport, SupervisorResponseRecord>? SupervisorResponded;

    public void Pause() => IsPaused = true;
    public void Resume() => IsPaused = false;

    /// <summary>1サイクルを実行し、サイクル報告を返す。確認待ち中は実行できない。</summary>
    public async Task<CycleReport> RunOneCycleAsync(CancellationToken cancellationToken = default)
    {
        if (IsAwaitingSupervisorResponse)
        {
            throw new InvalidOperationException(
                $"サイクル {_state.PendingAttentionCycleNumber} の報告が確認待ちです。上司役の応答があるまで次サイクルへ進めません。");
        }
        if (_state.CurrentGoal?.Status == LongTermGoalStatus.Achieved)
        {
            throw new InvalidOperationException("長期ゴールは達成済みです。これ以上サイクルは実行しません。");
        }

        var startedAt = DateTimeOffset.Now;
        var cycleNumber = _state.CycleCount + 1;

        // 1. 現状把握
        Phase = CyclePhase.Assessing;
        Log?.Invoke($"[cycle {cycleNumber}] 現状把握: 長期ゴール v{_state.CurrentGoal?.Version} " +
                    $"『{_state.CurrentGoal?.Title}』 / バックログ {_state.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");

        // 1.5 ロードマップの用意: 長期ゴールが有効でロードマップが無い（または陳腐化した）
        // 場合は、短期ゴールを切り出す前に生成する。既存の進行中ゴールでも、ここで
        // 初めて生成される（旧 state.json からの移行もこの経路で吸収する）。
        var roadmapUsage = await EnsureRoadmapAsync(cycleNumber, cancellationToken);

        ShortTermGoal goal;
        ProposalsResult? proposalsResult = null;

        if (_state.PendingRetryGoalId is { } retryGoalId)
        {
            // やり直し: 提案をやり直さず、同じ短期ゴールを再実行する
            goal = _state.ShortTermGoals.FirstOrDefault(g => g.Id == retryGoalId)
                   ?? throw new InvalidOperationException("やり直し対象の短期ゴールが見つかりません。");
            _state.PendingRetryGoalId = null;
            goal.Status = ShortTermGoalStatus.Running;
            goal.StartedAt = DateTimeOffset.Now;
            goal.CompletedAt = null;
            goal.ResultSummary = string.Empty;
            goal.Evidence = new List<string>();
            goal.VerificationNotes = string.Empty;
            MarkStepInProgress(goal);
            Log?.Invoke($"[cycle {cycleNumber}] やり直し: 短期ゴール『{goal.Title}』を再実行（検証基準は固定のまま）");
        }
        else
        {
            // 2. 短期ゴール生成（候補→優先順位付け、落選はバックログへ）
            Phase = CyclePhase.Proposing;
            proposalsResult = await _runner.ProposeShortTermGoalsAsync(_state, cancellationToken);
            var proposals = proposalsResult.Proposals;
            if (proposals.Count == 0)
            {
                throw new InvalidOperationException("短期ゴール候補が生成されませんでした。");
            }

            var chosen = proposals[0];
            foreach (var rest in proposals.Skip(1))
            {
                _state.Backlog.Add(new BacklogItem
                {
                    Title = rest.Title,
                    Reason = $"落選候補として保持: {rest.Rationale}",
                    Priority = 100 + _state.Backlog.Count,
                });
            }

            // 検証基準は実行前に固定する。ロードマップがある場合は、候補が示した
            // ステップリンクを検証し、無ければ現在のステップへ紐づける。
            goal = new ShortTermGoal
            {
                Title = chosen.Title,
                Rationale = chosen.Rationale,
                ExpectedArtifact = chosen.ExpectedArtifact,
                Criteria = chosen.Criteria.ToList(),
                BudgetSteps = chosen.BudgetSteps,
                SkillName = chosen.SkillName,
                RoadmapStepId = ResolveStepLink(chosen.RoadmapStepId),
                Status = ShortTermGoalStatus.Running,
                StartedAt = DateTimeOffset.Now,
            };
            _state.ShortTermGoals.Add(goal);
            MarkStepInProgress(goal);
            Log?.Invoke($"[cycle {cycleNumber}] 短期ゴール決定: 『{goal.Title}』 検証基準 {goal.Criteria.Count} 件を固定" +
                        (goal.RoadmapStepId is not null
                            ? $" / ロードマップ: ステップ『{ResolveStepTitle(goal.RoadmapStepId)}』を前進させる"
                            : string.Empty));
        }

        // 3. 実行 → 4. 自己検証（検証フィードバックループ）
        // 不合格なら検証の指摘を次の実行へ渡して改善・再実行し、再検証までを1試行とする。
        // 検証基準はリトライを通じて固定したまま（事後に緩めない）。実行自体の例外は
        // 従来どおり呼び出し側へ伝播させ、リトライ対象にしない。
        var attempts = new List<CycleAttempt>();
        var attemptsUsage = TokenUsage.Zero;
        ExecutionResult execution = null!;
        VerificationResult verification = null!;
        string? verificationFeedback = null;
        var maxAttempts = 1 + _maxVerificationRetries;
        for (var attemptNo = 1; ; attemptNo++)
        {
            if (attemptNo > 1)
            {
                Log?.Invoke($"[cycle {cycleNumber}] 改善リトライ {attemptNo - 1}/{_maxVerificationRetries}: " +
                            "前回の検証指摘をフィードバックして再実行します（検証基準は固定のまま）");
            }
            Phase = CyclePhase.Executing;
            execution = await _runner.ExecuteAsync(goal, verificationFeedback, cancellationToken);

            Phase = CyclePhase.Verifying;
            goal.Status = ShortTermGoalStatus.Verifying;
            verification = await _runner.VerifyAsync(goal, execution, cancellationToken);

            var attemptUsage = execution.Usage.Add(verification.Usage).Normalized();
            attemptsUsage = attemptsUsage.Add(attemptUsage);
            attempts.Add(new CycleAttempt
            {
                AttemptNumber = attemptNo,
                ExecutionSummary = execution.Summary,
                Evidence = execution.Evidence.ToList(),
                Steps = execution.Steps?.ToList() ?? new List<AttemptStep>(),
                VerificationPassed = verification.Passed,
                VerificationNotes = verification.Notes,
                InputTokens = attemptUsage.InputTokens,
                OutputTokens = attemptUsage.OutputTokens,
                TotalTokens = attemptUsage.TotalTokens,
                CachedReadTokens = attemptUsage.CachedReadTokens,
                CacheWriteTokens = attemptUsage.CacheWriteTokens,
            });
            Log?.Invoke($"[cycle {cycleNumber}] 試行 {attemptNo}/{maxAttempts}: " +
                        $"自己検証 {(verification.Passed ? "合格" : "不合格")} - {verification.Notes}");

            if (verification.Passed || attemptNo >= maxAttempts)
            {
                break;
            }
            // 次の試行へ、不合格だった基準と理由（検証メモ）をそのまま渡す
            verificationFeedback = verification.Notes;
        }

        goal.ResultSummary = execution.Summary;
        goal.Evidence = execution.Evidence.ToList();
        goal.VerificationNotes = verification.Notes;
        goal.Status = verification.Passed ? ShortTermGoalStatus.Completed : ShortTermGoalStatus.Failed;
        goal.CompletedAt = DateTimeOffset.Now;

        // リトライ上限まで不合格なら、上司役へは「質問」ではなく提案形式で出す材料を作る。
        // 生成に失敗してもエスカレーション自体は止めず、テンプレート文へフォールバックする。
        EscalationSummaryResult? escalationSummary = null;
        if (!verification.Passed)
        {
            try
            {
                escalationSummary = await _runner.SummarizeEscalationAsync(
                    goal, attempts, cancellationToken);
                attemptsUsage = attemptsUsage.Add(escalationSummary.Usage);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log?.Invoke($"[cycle {cycleNumber}] 推奨案の生成に失敗したためテンプレートで代替します: {ex.Message}");
                escalationSummary = null;
            }
        }

        // 5. 振り返りと状態更新
        Phase = CyclePhase.Updating;
        _state.CycleCount = cycleNumber;
        _state.LastUpdatedAt = DateTimeOffset.Now;

        // トークン消費: サイクル合計（提案＋全試行＋推奨案生成＋ロードマップ生成）を
        // 報告へ、累計を状態へ積む。ロードマップ評価の分は評価後に加算し直すため、
        // 状態への累計反映とログ出力は報告の確定後（評価の後）に行う。
        var cycleUsage = (proposalsResult?.Usage ?? TokenUsage.Zero)
            .Add(attemptsUsage).Add(roadmapUsage).Normalized();

        // 確認型事項の判定: リトライ上限まで行っても検証不合格、または長期ゴールの
        // 変更提案がある場合は上司役の確認が要る。検証不合格の場合は「方針を教えて」
        // ではなく、試行の経過・残る論点・推奨案を添えた提案形式で出す。
        var escalationReasons = new List<string>();
        if (!verification.Passed)
        {
            escalationReasons.Add(BuildVerificationEscalation(attempts, escalationSummary));
            goal.Status = ShortTermGoalStatus.Escalated;
        }
        var goalChangeProposal = proposalsResult?.LongTermGoalChangeProposal;
        if (goalChangeProposal is not null)
        {
            escalationReasons.Add("長期ゴールの変更提案があります。承認の可否を確認してください。");
        }
        string? escalation = escalationReasons.Count > 0 ? string.Join(" ", escalationReasons) : null;
        string? noEscalationReason = escalation is null
            ? attempts.Count > 1
                ? $"検証不合格から改善リトライ {attempts.Count - 1} 回で立て直し、検証基準を満たしたため自己完結で進行。"
                : "検証基準を満たし、不可逆操作も無かったため自己完結で進行。"
            : null;

        var report = new CycleReport
        {
            CycleNumber = cycleNumber,
            StartedAt = startedAt,
            FinishedAt = DateTimeOffset.Now,
            ShortTermGoalTitle = goal.Title,
            ShortTermGoalId = goal.Id,
            Outcome = goal.Status,
            CompletedSummary = execution.Summary,
            VerificationEvidence = goal.Evidence.ToList(),
            VerificationPassed = verification.Passed,
            VerificationNotes = verification.Notes,
            Attempts = attempts,
            ProgressNote = $"長期ゴール『{_state.CurrentGoal?.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。",
            RoadmapStepId = goal.RoadmapStepId,
            RoadmapStepTitle = ResolveStepTitle(goal.RoadmapStepId),
            NextProposal = _state.Backlog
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
        _state.Reports.Add(report);

        // ロードマップ評価: ステップ状態の更新と長期ゴールの達成判定。
        // 確認待ちに入るサイクルでは行わない（上司役の判断でゴール自体が変わりうるため、
        // 評価は次サイクル以降に持ち越す）。評価に失敗してもサイクルは止めず、
        // ステップ状態を据え置いて次サイクルで再評価する。
        if (_state.Roadmap is { } roadmap)
        {
            if (escalation is not null)
            {
                report.RoadmapNote =
                    $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                    "（確認待ちのためステップ評価は次サイクル以降に持ち越し）";
            }
            else
            {
                try
                {
                    var evaluation = await _runner.EvaluateRoadmapAsync(_state, report, cancellationToken);
                    cycleUsage = cycleUsage.Add(evaluation.Usage).Normalized();
                    ApplyRoadmapEvaluation(roadmap, evaluation, report, cycleNumber);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Log?.Invoke($"[cycle {cycleNumber}] ロードマップ評価に失敗しました" +
                                $"（ステップ状態は据え置き、次サイクルで再評価します）: {ex.Message}");
                    report.RoadmapNote =
                        $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                        "（このサイクルの評価に失敗したため状態は据え置き）";
                }
            }
            // 進捗メモにもロードマップの現在地を残す（評価の成否にかかわらず）
            report.ProgressNote =
                $"長期ゴール『{_state.CurrentGoal?.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。" +
                $"ロードマップはステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了。" +
                (report.LongTermGoalAchieved ? "長期ゴールを達成しました。" : string.Empty);
            // 評価で増えたトークンを報告へ反映する
            report.InputTokens = cycleUsage.InputTokens;
            report.OutputTokens = cycleUsage.OutputTokens;
            report.TotalTokens = cycleUsage.TotalTokens;
            report.CachedReadTokens = cycleUsage.CachedReadTokens;
            report.CacheWriteTokens = cycleUsage.CacheWriteTokens;
        }

        // トークン消費の累計を状態へ反映する（ロードマップ評価分を含む最終値で）
        _state.TotalInputTokens += cycleUsage.InputTokens;
        _state.TotalOutputTokens += cycleUsage.OutputTokens;
        _state.TotalTokens += cycleUsage.TotalTokens;
        _state.TotalCachedReadTokens += cycleUsage.CachedReadTokens;
        _state.TotalCacheWriteTokens += cycleUsage.CacheWriteTokens;
        Log?.Invoke($"[cycle {cycleNumber}] トークン消費: 入力 {cycleUsage.InputTokens}" +
                    $"（読 {cycleUsage.CachedReadTokens}／書 {cycleUsage.CacheWriteTokens}） / " +
                    $"出力 {cycleUsage.OutputTokens} / 合計 {cycleUsage.TotalTokens}" +
                    $"（累計 {_state.TotalTokens}）");

        if (escalation is not null)
        {
            // 確認待ちに入る。応答があるまで次サイクルへ進まない（状態に保存され、再起動後も維持される）
            _state.PendingAttentionCycleNumber = cycleNumber;
            Phase = CyclePhase.WaitingForSupervisor;
            Log?.Invoke($"[cycle {cycleNumber}] 確認待ち: {escalation}");
        }
        else
        {
            Phase = CyclePhase.Completed;
        }
        ReportProduced?.Invoke(report);
        if (escalation is not null)
        {
            AttentionRequired?.Invoke(report);
        }
        return report;
    }

    /// <summary>
    /// 長期ゴールが有効でロードマップが無い（またはゴール／版がずれて陳腐化した）場合に
    /// ロードマップを生成して状態へ保存し、消費トークンを返す。
    /// 既存の進行中ゴール（旧 state.json）でも、サイクル開始前のこの経路で初めて生成される。
    /// 生成に失敗してもサイクル自体は止めず、次サイクルで再試行する。
    /// </summary>
    private async Task<TokenUsage> EnsureRoadmapAsync(int cycleNumber, CancellationToken cancellationToken)
    {
        var goal = _state.CurrentGoal;
        if (goal is null || goal.Status != LongTermGoalStatus.Active)
        {
            return TokenUsage.Zero;
        }
        var roadmap = _state.Roadmap;
        if (roadmap is not null && roadmap.GoalId == goal.Id && roadmap.GoalVersion == goal.Version)
        {
            return TokenUsage.Zero;
        }
        try
        {
            var created = await _runner.CreateRoadmapAsync(_state, cancellationToken);
            // 生成結果の紐づけはエンジン側でも保証する（ランナーの返し間違いに引きずられない）
            created.Roadmap.GoalId = goal.Id;
            created.Roadmap.GoalVersion = goal.Version;
            _state.Roadmap = created.Roadmap;
            if (created.GoalCompletionCriteria.Count > 0)
            {
                goal.CompletionCriteria = created.GoalCompletionCriteria.ToList();
            }
            Log?.Invoke($"[cycle {cycleNumber}] ロードマップ生成: ステップ {created.Roadmap.Steps.Count} 件" +
                        $"（現在のステップ: {created.Roadmap.CurrentStep?.Title ?? "（なし）"}）");
            return created.Usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"[cycle {cycleNumber}] ロードマップ生成に失敗しました（次サイクルで再試行します）: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    /// <summary>
    /// 候補が示したステップリンクを検証して確定する。リンクが無い／対象ステップが
    /// 見つからない／既に完了している場合は、現在のステップ（最も手前の未完了）へ倒す。
    /// </summary>
    private string? ResolveStepLink(string? proposedStepId)
    {
        var roadmap = _state.Roadmap;
        if (roadmap is null)
        {
            return null;
        }
        var proposed = proposedStepId is not null
            ? roadmap.Steps.FirstOrDefault(s => s.Id == proposedStepId)
            : null;
        var step = proposed is { Status: not RoadmapStepStatus.Completed }
            ? proposed
            : roadmap.CurrentStep;
        return step?.Id;
    }

    /// <summary>短期ゴールが紐づくステップを、未着手なら進行中にする。</summary>
    private void MarkStepInProgress(ShortTermGoal goal)
    {
        if (goal.RoadmapStepId is null || _state.Roadmap is null)
        {
            return;
        }
        var step = _state.Roadmap.Steps.FirstOrDefault(s => s.Id == goal.RoadmapStepId);
        if (step is { Status: RoadmapStepStatus.NotStarted })
        {
            step.Status = RoadmapStepStatus.InProgress;
            _state.Roadmap.UpdatedAt = DateTimeOffset.Now;
        }
    }

    /// <summary>ステップ Id からタイトルを引く（表示用）。</summary>
    private string? ResolveStepTitle(string? stepId) =>
        stepId is null || _state.Roadmap is null
            ? null
            : _state.Roadmap.Steps.FirstOrDefault(s => s.Id == stepId)?.Title;

    /// <summary>
    /// ロードマップ評価を状態と報告へ反映する。ステップ状態の更新、報告への進捗メモ、
    /// 改訂の申し送り（教訓への記録。自動では組み替えない）、達成判定を行う。
    /// 達成は「評価が達成と言い、かつ全ステップ完了」の両方が揃った場合のみ遷移させる。
    /// </summary>
    private void ApplyRoadmapEvaluation(
        Roadmap roadmap, RoadmapEvaluationResult evaluation, CycleReport report, int cycleNumber)
    {
        foreach (var stepEval in evaluation.StepEvaluations)
        {
            var step = roadmap.Steps.FirstOrDefault(s => s.Id == stepEval.StepId);
            if (step is null)
            {
                continue;
            }
            if (step.Status != stepEval.Status)
            {
                Log?.Invoke($"[cycle {cycleNumber}] ロードマップ: ステップ{step.Order}『{step.Title}』" +
                            $" {step.Status} → {stepEval.Status}（{stepEval.Rationale}）");
                step.Status = stepEval.Status;
            }
            step.EvaluatedAt = DateTimeOffset.Now;
            step.EvaluationNote = stepEval.Rationale;
        }
        roadmap.UpdatedAt = DateTimeOffset.Now;

        var achievedNow = evaluation.LongTermGoalAchieved
                          && roadmap.AllStepsCompleted
                          && _state.CurrentGoal is { Status: LongTermGoalStatus.Active };
        if (achievedNow)
        {
            _state.CurrentGoal!.Status = LongTermGoalStatus.Achieved;
            _state.CurrentGoal.UpdatedAt = DateTimeOffset.Now;
            report.LongTermGoalAchieved = true;
            Log?.Invoke($"[cycle {cycleNumber}] 長期ゴール『{_state.CurrentGoal.Title}』を達成しました。" +
                        "全ステップ完了かつ完了条件を満たしたため、完了報告を出して連続実行を止めます。");
        }

        var noteLines = new List<string>
        {
            $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
            (roadmap.CurrentStep is { } current
                ? $"（現在のステップ: ステップ{current.Order}『{current.Title}』）"
                : "（全ステップ完了）"),
        };
        if (!string.IsNullOrWhiteSpace(evaluation.Notes))
        {
            noteLines.Add($"評価: {evaluation.Notes}");
        }
        if (achievedNow)
        {
            noteLines.Add($"長期ゴール『{_state.CurrentGoal?.Title}』の完了条件を満たし、達成と判定しました。");
        }
        if (!string.IsNullOrWhiteSpace(evaluation.RevisionNote))
        {
            // ロードマップの大幅な組み替えは自動実行せず、申し送りとして教訓に残す
            _state.Lessons.Add($"[ロードマップ改訂の申し送り サイクル {cycleNumber}] {evaluation.RevisionNote}");
            noteLines.Add($"改訂の申し送り: {evaluation.RevisionNote}（教訓に記録。自動では組み替えません）");
        }
        report.RoadmapNote = string.Join("\n", noteLines);
    }

    /// <summary>
    /// 検証不合格時の確認事項を「提案形式」で組み立てる。
    /// 試行ごとの改善経過の要約＋残る論点＋推奨案を含める。
    /// 推奨案の生成に失敗していた場合（summary が null）は、試行要約と最後の検証指摘から
    /// テンプレートで代替し、エスカレーション自体は止めない。
    /// </summary>
    private static string BuildVerificationEscalation(
        IReadOnlyList<CycleAttempt> attempts, EscalationSummaryResult? summary)
    {
        var lines = new List<string>
        {
            attempts.Count > 1
                ? $"自己検証が不合格で、改善リトライ {attempts.Count - 1} 回（計 {attempts.Count} 回実行）でも合格に届きませんでした。"
                : "自己検証が不合格でした（改善リトライ上限 0 回のため、そのまま確認に回します）。",
            "【試行の経過】",
        };
        lines.AddRange(attempts.Select(a =>
            $"- {a.AttemptNumber}回目: {TruncateForEscalation(a.ExecutionSummary)}" +
            $" → {(a.VerificationPassed ? "合格" : "不合格")}（{TruncateForEscalation(a.VerificationNotes)}）"));
        if (summary is not null)
        {
            lines.Add("【残る論点】");
            lines.Add(summary.RemainingIssues);
            lines.Add("【推奨案】");
            lines.Add(summary.Recommendation);
        }
        else
        {
            // テンプレート代替: 最後の検証指摘を残る論点とし、応答の選択肢を推奨欄に示す
            var lastNotes = attempts.Count > 0 ? attempts[^1].VerificationNotes : string.Empty;
            lines.Add("【残る論点】");
            lines.Add(string.IsNullOrWhiteSpace(lastNotes) ? "（検証メモなし）" : lastNotes);
            lines.Add("【推奨案】");
            lines.Add("（推奨案を自動生成できませんでした）上記の試行経過と残る論点を確認のうえ、" +
                      "承認／方向修正／やり直しのいずれかで応答してください。");
        }
        return string.Join("\n", lines);
    }

    /// <summary>確認事項の経過欄向けに、1項目を短く丸める（全文は試行履歴側に残る）。</summary>
    private static string TruncateForEscalation(string text) =>
        text.Length <= 120 ? text : text[..120] + "…";

    /// <summary>
    /// 確認待ちの報告へ上司役の応答を記録し、確認待ちを解除する。
    /// やり直しの場合は次サイクルで同じ短期ゴールが再実行される。ゴール更新は変更提案を採用して長期ゴールを新版にする。
    /// </summary>
    public Task RespondToSupervisorAsync(SupervisorResponseKind kind, string? note = null)
    {
        var report = PendingAttentionReport
                     ?? throw new InvalidOperationException("確認待ちの報告がありません。");
        var trimmedNote = note?.Trim() ?? string.Empty;

        if (kind == SupervisorResponseKind.UpdateGoal)
        {
            // 変更提案の無い報告ではゴール更新できない（画面側でもボタンを無効化する前提）
            if (report.LongTermGoalChangeProposal is null && report.ProposedGoalTitle is null)
            {
                throw new InvalidOperationException("この報告には長期ゴールの変更提案が無いため、ゴール更新はできません。");
            }
            if (_state.CurrentGoal is null)
            {
                throw new InvalidOperationException("長期ゴールが設定されていないため、ゴール更新はできません。");
            }
        }
        if (kind == SupervisorResponseKind.Retry && report.ShortTermGoalId is null &&
            !_state.ShortTermGoals.Any(g => g.Title == report.ShortTermGoalTitle))
        {
            throw new InvalidOperationException("やり直し対象の短期ゴールが見つかりません。");
        }

        var record = new SupervisorResponseRecord
        {
            Kind = kind,
            Note = trimmedNote,
            RespondedAt = DateTimeOffset.Now,
            RespondedBy = "上司役",
        };
        report.SupervisorResponses.Add(record);

        switch (kind)
        {
            case SupervisorResponseKind.Approve:
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: 承認。そのまま続行します。");
                break;
            case SupervisorResponseKind.Redirect:
                if (trimmedNote.Length > 0)
                {
                    _state.Lessons.Add($"[方向修正 サイクル {report.CycleNumber}] {trimmedNote}");
                }
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: 方向修正。メモを教訓に残して続行します。");
                break;
            case SupervisorResponseKind.Retry:
                var retryGoal = report.ShortTermGoalId is not null
                    ? _state.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
                    : _state.ShortTermGoals.LastOrDefault(g => g.Title == report.ShortTermGoalTitle);
                _state.PendingRetryGoalId = retryGoal!.Id;
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: やり直し。次サイクルで『{retryGoal.Title}』を再実行します。");
                break;
            case SupervisorResponseKind.UpdateGoal:
                var goal = _state.CurrentGoal!;
                var fromVersion = goal.Version;
                if (!string.IsNullOrWhiteSpace(report.ProposedGoalTitle))
                {
                    goal.Title = report.ProposedGoalTitle;
                }
                if (report.ProposedGoalDescription is not null)
                {
                    goal.Description = report.ProposedGoalDescription;
                }
                goal.Version = fromVersion + 1;
                goal.UpdatedAt = DateTimeOffset.Now;
                goal.ChangeHistory.Add(new GoalChangeRecord
                {
                    ChangedAt = DateTimeOffset.Now,
                    FromVersion = fromVersion,
                    ToVersion = goal.Version,
                    Reason = report.LongTermGoalChangeProposal ?? trimmedNote,
                    ApprovedBy = record.RespondedBy,
                });
                // ゴールが変わったため、旧ゴールのロードマップと完了条件は破棄し、
                // 次サイクル開始時に新しいゴールで作り直す。
                _state.Roadmap = null;
                goal.CompletionCriteria = new List<string>();
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: ゴール更新。長期ゴールを v{fromVersion} → v{goal.Version} にしました（ロードマップは作り直します）。");
                break;
        }

        _state.PendingAttentionCycleNumber = null;
        _state.LastUpdatedAt = DateTimeOffset.Now;
        if (Phase == CyclePhase.WaitingForSupervisor)
        {
            Phase = CyclePhase.Completed;
        }
        SupervisorResponded?.Invoke(report, record);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 一時停止・キャンセルまでサイクルを回し続ける。確認待ちの間は応答があるまで待機する。
    /// 長期ゴールが達成（Achieved）になったら、完了報告を出したところで停止する。
    /// </summary>
    public async Task RunContinuouslyAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_state.CurrentGoal?.Status == LongTermGoalStatus.Achieved)
            {
                Log?.Invoke("長期ゴールを達成したため、連続実行を停止します。");
                return;
            }

            if (IsPaused)
            {
                await Task.Delay(500, cancellationToken);
                continue;
            }

            if (IsAwaitingSupervisorResponse)
            {
                // 確認待ち: 応答があるまで次サイクルへ進まない
                await Task.Delay(500, cancellationToken);
                continue;
            }

            await RunOneCycleAsync(cancellationToken);

            // 骨格段階では暴走防止に短い待機を挟む（待機中はLLMを回さない設計）
            await Task.Delay(1000, cancellationToken);
        }
    }
}
