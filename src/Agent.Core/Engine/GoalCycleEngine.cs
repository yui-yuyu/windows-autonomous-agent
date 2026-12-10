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
/// 確認型事項（検証不合格・長期ゴール変更提案など）が出たサイクルでは確認待ちで停止し、
/// 上司役の応答（承認／方向修正／やり直し／ゴール更新）があるまで次へ進まない。
/// </summary>
public sealed class GoalCycleEngine
{
    private readonly IAgentRunner _runner;
    private readonly AgentState _state;

    public GoalCycleEngine(IAgentRunner runner, AgentState state)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _state = state ?? throw new ArgumentNullException(nameof(state));
    }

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

        var startedAt = DateTimeOffset.Now;
        var cycleNumber = _state.CycleCount + 1;

        // 1. 現状把握
        Phase = CyclePhase.Assessing;
        Log?.Invoke($"[cycle {cycleNumber}] 現状把握: 長期ゴール v{_state.CurrentGoal?.Version} " +
                    $"『{_state.CurrentGoal?.Title}』 / バックログ {_state.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");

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

            // 検証基準は実行前に固定する
            goal = new ShortTermGoal
            {
                Title = chosen.Title,
                Rationale = chosen.Rationale,
                ExpectedArtifact = chosen.ExpectedArtifact,
                Criteria = chosen.Criteria.ToList(),
                BudgetSteps = chosen.BudgetSteps,
                SkillName = chosen.SkillName,
                Status = ShortTermGoalStatus.Running,
                StartedAt = DateTimeOffset.Now,
            };
            _state.ShortTermGoals.Add(goal);
            Log?.Invoke($"[cycle {cycleNumber}] 短期ゴール決定: 『{goal.Title}』 検証基準 {goal.Criteria.Count} 件を固定");
        }

        // 3. 実行
        Phase = CyclePhase.Executing;
        var execution = await _runner.ExecuteAsync(goal, cancellationToken);
        goal.ResultSummary = execution.Summary;
        goal.Evidence = execution.Evidence.ToList();

        // 4. 自己検証（基準と証拠だけで判定）
        Phase = CyclePhase.Verifying;
        goal.Status = ShortTermGoalStatus.Verifying;
        var verification = await _runner.VerifyAsync(goal, execution, cancellationToken);
        goal.VerificationNotes = verification.Notes;
        goal.Status = verification.Passed ? ShortTermGoalStatus.Completed : ShortTermGoalStatus.Failed;
        goal.CompletedAt = DateTimeOffset.Now;

        // 5. 振り返りと状態更新
        Phase = CyclePhase.Updating;
        _state.CycleCount = cycleNumber;
        _state.LastUpdatedAt = DateTimeOffset.Now;

        // トークン消費: サイクル合計を報告へ、累計を状態へ積む
        var cycleUsage = (proposalsResult?.Usage ?? TokenUsage.Zero)
            .Add(execution.Usage).Add(verification.Usage).Normalized();
        _state.TotalInputTokens += cycleUsage.InputTokens;
        _state.TotalOutputTokens += cycleUsage.OutputTokens;
        _state.TotalTokens += cycleUsage.TotalTokens;
        _state.TotalCachedReadTokens += cycleUsage.CachedReadTokens;
        _state.TotalCacheWriteTokens += cycleUsage.CacheWriteTokens;
        Log?.Invoke($"[cycle {cycleNumber}] トークン消費: 入力 {cycleUsage.InputTokens}" +
                    $"（読 {cycleUsage.CachedReadTokens}／書 {cycleUsage.CacheWriteTokens}） / " +
                    $"出力 {cycleUsage.OutputTokens} / 合計 {cycleUsage.TotalTokens}" +
                    $"（累計 {_state.TotalTokens}）");

        // 確認型事項の判定: 検証不合格、または長期ゴールの変更提案がある場合は上司役の確認が要る
        var escalationReasons = new List<string>();
        if (!verification.Passed)
        {
            escalationReasons.Add("自己検証が不合格でした。方針の確認をお願いします。");
            goal.Status = ShortTermGoalStatus.Escalated;
        }
        var goalChangeProposal = proposalsResult?.LongTermGoalChangeProposal;
        if (goalChangeProposal is not null)
        {
            escalationReasons.Add("長期ゴールの変更提案があります。承認の可否を確認してください。");
        }
        string? escalation = escalationReasons.Count > 0 ? string.Join(" ", escalationReasons) : null;
        string? noEscalationReason = escalation is null
            ? "検証基準を満たし、不可逆操作も無かったため自己完結で進行。"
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
            ProgressNote = $"長期ゴール『{_state.CurrentGoal?.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。",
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
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: ゴール更新。長期ゴールを v{fromVersion} → v{goal.Version} にしました。");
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

    /// <summary>一時停止・キャンセルまでサイクルを回し続ける。確認待ちの間は応答があるまで待機する。</summary>
    public async Task RunContinuouslyAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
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
