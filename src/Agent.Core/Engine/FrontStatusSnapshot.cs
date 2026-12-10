using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 窓口へ渡す状態スナップショットを組み立てる共通部品。
/// 窓口のプロンプト（毎ターンの文脈）と get_status ツールの両方から使う。
/// 窓口が現況の質問（進捗・次にやること・止まっている理由・トークン消費）に
/// 根拠を持って答えられる材料をここへ集約する。正本は状態ストアであり、これはその写し。
/// </summary>
public static class FrontStatusSnapshot
{
    public static string Build(AgentState state, CyclePhase phase)
    {
        var lines = new List<string>
        {
            $"- 現在のフェーズ: {PhaseDisplayName(phase)}",
        };
        var goal = state.CurrentGoal;
        if (goal is null)
        {
            lines.Add("- 長期ゴール: （未設定）");
        }
        else
        {
            lines.Add($"- 長期ゴール: 『{goal.Title}』（v{goal.Version}／状態: {goal.Status}）");
            if (!string.IsNullOrWhiteSpace(goal.Description))
            {
                lines.Add($"  - 説明: {goal.Description}");
            }
            if (goal.CompletionCriteria.Count > 0)
            {
                lines.Add($"  - 完了条件: {string.Join(" / ", goal.CompletionCriteria)}");
            }
        }
        if (state.Roadmap is { } roadmap)
        {
            lines.Add($"- ロードマップ: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (roadmap.CurrentStep is { } current
                          ? $"（現在のステップ: ステップ{current.Order}『{current.Title}』）"
                          : "（全ステップ完了）"));
            lines.AddRange(roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"  - ステップ{s.Order} [{s.Status}]『{s.Title}』"));
        }
        else
        {
            lines.Add("- ロードマップ: （未生成）");
        }
        lines.Add($"- 完了サイクル数: {state.CycleCount}");
        var lastReport = state.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        if (lastReport is not null)
        {
            lines.Add($"- 直近の報告: サイクル #{lastReport.CycleNumber}『{lastReport.ShortTermGoalTitle}』" +
                      $"結果: {lastReport.Outcome}／自己検証: {(lastReport.VerificationPassed ? "合格" : "不合格")}");
            lines.Add($"  - 完了内容: {Truncate(lastReport.CompletedSummary)}");
            lines.Add($"  - 次の短期ゴール案: {lastReport.NextProposal}");
            if (lastReport.InterventionNote is not null)
            {
                lines.Add($"  - 上司の介入: {lastReport.InterventionNote}");
            }
        }
        if (state.PendingAttentionCycleNumber is { } pendingCycle
            && state.Reports.FirstOrDefault(r => r.CycleNumber == pendingCycle) is { } pending)
        {
            lines.Add($"- 確認待ち: あり（サイクル #{pendingCycle}『{pending.ShortTermGoalTitle}』）");
            lines.Add($"  - 確認事項: {pending.EscalationReason}");
            if (pending.LongTermGoalChangeProposal is not null)
            {
                lines.Add($"  - 長期ゴールの変更提案: {pending.LongTermGoalChangeProposal}");
                if (!string.IsNullOrWhiteSpace(pending.ProposedGoalTitle))
                {
                    lines.Add($"  - 新しいタイトル案: {pending.ProposedGoalTitle}");
                }
            }
        }
        else
        {
            lines.Add("- 確認待ち: なし");
        }
        lines.Add($"- 累計トークン: 入力 {state.TotalInputTokens:N0}" +
                  $"（読 {state.TotalCachedReadTokens:N0}／書 {state.TotalCacheWriteTokens:N0}）" +
                  $" / 出力 {state.TotalOutputTokens:N0} / 合計 {state.TotalTokens:N0}");
        if (state.SupervisorInstructions.Count > 0)
        {
            lines.Add("- 上司役の指示（直近）:");
            lines.AddRange(state.SupervisorInstructions.TakeLast(5).Select(i =>
                $"  - {i.Text}（{i.RecordedAt:yyyy/MM/dd HH:mm}）"));
        }
        if (state.Interventions.Count > 0)
        {
            lines.Add("- 上司の介入履歴（直近）:");
            lines.AddRange(state.Interventions.TakeLast(5).Select(i =>
                $"  - [{i.Kind}] {i.Detail}（{i.OccurredAt:yyyy/MM/dd HH:mm}）"));
        }
        if (state.Lessons.Count > 0)
        {
            lines.Add("- 教訓（直近）:");
            lines.AddRange(state.Lessons.TakeLast(3).Select(l => $"  - {l}"));
        }
        return string.Join("\n", lines);
    }

    /// <summary>スナップショット向けに長い文を丸める（全文は状態側に残っている）。</summary>
    private static string Truncate(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";

    /// <summary>フェーズの日本語表示。</summary>
    public static string PhaseDisplayName(CyclePhase phase) => phase switch
    {
        CyclePhase.Assessing => "現状把握",
        CyclePhase.Proposing => "短期ゴール提案",
        CyclePhase.Executing => "実行",
        CyclePhase.Verifying => "自己検証",
        CyclePhase.Updating => "振り返り",
        CyclePhase.Completed => "完了（待機中）",
        CyclePhase.Escalated => "エスカレーション",
        CyclePhase.WaitingForSupervisor => "確認待ち",
        _ => phase.ToString(),
    };
}
