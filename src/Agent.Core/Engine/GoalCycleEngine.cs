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
}

/// <summary>
/// ゴールサイクル: 現状把握 → 短期ゴール生成 → 実行 → 自己検証 → 振り返り・状態更新 → 継続判定。
/// 内側の実行だけを IAgentRunner（将来はMAF）に委ねる。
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

    /// <summary>フェーズ遷移や判断理由のログ（「相談しなかった理由」の記録先も兼ねる）。</summary>
    public event Action<string>? Log;
    /// <summary>サイクル完了ごとに報告を発行する。</summary>
    public event Action<CycleReport>? ReportProduced;

    public void Pause() => IsPaused = true;
    public void Resume() => IsPaused = false;

    /// <summary>1サイクルを実行し、サイクル報告を返す。</summary>
    public async Task<CycleReport> RunOneCycleAsync(CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.Now;
        var cycleNumber = _state.CycleCount + 1;

        // 1. 現状把握
        Phase = CyclePhase.Assessing;
        Log?.Invoke($"[cycle {cycleNumber}] 現状把握: 長期ゴール v{_state.CurrentGoal?.Version} " +
                    $"『{_state.CurrentGoal?.Title}』 / バックログ {_state.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");

        // 2. 短期ゴール生成（候補→優先順位付け、落選はバックログへ）
        Phase = CyclePhase.Proposing;
        var proposalsResult = await _runner.ProposeShortTermGoalsAsync(_state, cancellationToken);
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
        var goal = new ShortTermGoal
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
        var cycleUsage = proposalsResult.Usage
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

        string? escalation = null;
        string? noEscalationReason = null;
        if (!verification.Passed)
        {
            escalation = "自己検証が不合格でした。方針の確認をお願いします。";
            goal.Status = ShortTermGoalStatus.Escalated;
        }
        else
        {
            noEscalationReason = "検証基準を満たし、不可逆操作も無かったため自己完結で進行。";
        }

        var report = new CycleReport
        {
            CycleNumber = cycleNumber,
            StartedAt = startedAt,
            FinishedAt = DateTimeOffset.Now,
            ShortTermGoalTitle = goal.Title,
            Outcome = goal.Status,
            CompletedSummary = execution.Summary,
            VerificationEvidence = goal.Evidence.ToList(),
            VerificationPassed = verification.Passed,
            ProgressNote = $"長期ゴール『{_state.CurrentGoal?.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。",
            NextProposal = _state.Backlog
                .Where(i => i.Status == BacklogItemStatus.Pending)
                .OrderBy(i => i.Priority)
                .Select(i => i.Title)
                .FirstOrDefault() ?? "（バックログ空。次サイクルで新規生成）",
            EscalationReason = escalation,
            NoEscalationReason = noEscalationReason,
            InputTokens = cycleUsage.InputTokens,
            OutputTokens = cycleUsage.OutputTokens,
            TotalTokens = cycleUsage.TotalTokens,
            CachedReadTokens = cycleUsage.CachedReadTokens,
            CacheWriteTokens = cycleUsage.CacheWriteTokens,
        };
        _state.Reports.Add(report);
        Phase = escalation is null ? CyclePhase.Completed : CyclePhase.Escalated;
        ReportProduced?.Invoke(report);
        return report;
    }

    /// <summary>一時停止・キャンセルまでサイクルを回し続ける。</summary>
    public async Task RunContinuouslyAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (IsPaused)
            {
                await Task.Delay(500, cancellationToken);
                continue;
            }

            await RunOneCycleAsync(cancellationToken);

            // 骨格段階では暴走防止に短い待機を挟む（待機中はLLMを回さない設計）
            await Task.Delay(1000, cancellationToken);
        }
    }
}
