using Agent.Core.Engine.FrontDesk;
using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

/// <summary>
/// 枠組みの実施内容を窓口が知るための報告要約（Issue #33）。
/// Windows 画面はデバッグ・観測用で、本番の報告先は入口ごとに変わるため、
/// 窓口は画面を見なくても「何が完了し、成果物はどこにあり、次に何をするか」を
/// 状態ストアの報告から読める必要がある。スナップショット、窓口ツール
/// （get_framework_report）、完了イベントの配達文で同じ組み立てを使う。
/// プランナーの申し送り（Issue #36）がある報告では、それを全文・優先して見せ、
/// 無い報告（旧形式等）ではワーカーの作業概要で代用する。どちらも切り詰めない
/// （スナップショット側の短縮は FrontStatusSnapshot が担う）。
/// </summary>
public static class FrameworkReportSummary
{
    /// <summary>枠組みの直近報告の要約（報告が無ければその旨）。</summary>
    public static string BuildLatest(GoalFramework framework)
    {
        var report = framework.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        if (report is null)
        {
            var noReport = $"枠組み『{framework.Goal.Title}』にはまだサイクル報告がありません" +
                   $"（状態: {FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}、" +
                   $"完了サイクル {framework.CycleCount} 件）。";
            var earlyNotes = FrameworkNotes.RecentLines(framework, 5);
            return earlyNotes.Count == 0
                ? noReport
                : noReport + "\n- 枠組みメモ（直近）:\n"
                  + string.Join("\n", earlyNotes.Select(l => $"  - {l}"));
        }
        return Build(framework, report);
    }

    /// <summary>指定報告の要約（結論・完了内容・成果物の所在・次にやること）。</summary>
    public static string Build(GoalFramework framework, CycleReport report)
    {
        var lines = new List<string>
        {
            $"枠組み『{framework.Goal.Title}』" +
            $"（状態: {FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}／" +
            $"完了サイクル {framework.CycleCount} 件）の直近報告:",
            $"- サイクル #{report.CycleNumber}『{report.ShortTermGoalTitle}』" +
            $"（{report.FinishedAt:yyyy/MM/dd HH:mm} 完了／結果: {report.Outcome}／" +
            $"方向確認: {DirectionText.Label(report.DirectionCheck)}）",
        };
        if (report.ScheduleRunNumber is { } runNumber)
        {
            lines.Add($"- 定時実行: 第{runNumber}回" +
                      $"（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）");
        }
        if (report.LongTermGoalAchieved)
        {
            lines.Add(framework.ScheduleId is not null
                ? "- 結論: 今回分が達成し、次回待ちに戻りました。"
                : "- 結論: 長期ゴールを達成しました。");
        }
        if (!string.IsNullOrWhiteSpace(report.FrontDeskHandover))
        {
            // 申し送りは依頼者向け報告の本文。全文を渡し、作業概要は重ねて出さない
            lines.Add("- 窓口への申し送り（プランナー報告）:");
            lines.Add(report.FrontDeskHandover.Trim());
        }
        else
        {
            lines.Add($"- 完了内容: {report.CompletedSummary}");
        }
        var evidence = report.VerificationEvidence
            .Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        if (evidence.Count > 0)
        {
            lines.Add("- 成果物の所在・証拠:");
            lines.AddRange(evidence.Take(5).Select(e => $"  - {e}"));
        }
        if (!string.IsNullOrWhiteSpace(report.ProgressNote))
        {
            lines.Add($"- 長期ゴールへの進捗: {Truncate(report.ProgressNote, 300)}");
        }
        if (framework.Roadmap is { } roadmap)
        {
            lines.Add($"- ロードマップ: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (roadmap.CurrentStep is { } current
                          ? $"（現在のステップ: ステップ{current.Order}『{current.Title}』）"
                          : "（全ステップ完了）"));
        }
        if (report.NeedsSupervisorAttention)
        {
            lines.Add($"- 確認待ち: {report.EscalationReason}");
            if (report.LongTermGoalChangeProposal is not null)
            {
                lines.Add($"  - 長期ゴールの変更提案: {Truncate(report.LongTermGoalChangeProposal, 300)}");
            }
            lines.Add("- 次にやること: 上司役の応答（承認／方向修正／やり直し／ゴール更新）を待っています。");
        }
        else if (!string.IsNullOrWhiteSpace(report.NextProposal))
        {
            lines.Add($"- 次の短期ゴール案: {Truncate(report.NextProposal, 300)}");
        }
        if (report.InterventionNote is not null)
        {
            lines.Add($"- 上司の介入: {report.InterventionNote}");
        }
        // 枠組みメモの直近分（Issue #44）。作業中の記録を窓口が拾えるようにする
        var noteLines = FrameworkNotes.RecentLines(framework, 5);
        if (noteLines.Count > 0)
        {
            lines.Add("- 枠組みメモ（直近）:");
            lines.AddRange(noteLines.Select(l => $"  - {l}"));
        }
        return string.Join("\n", lines);
    }

    private static string Truncate(string text, int maxLength)
    {
        var trimmed = (text ?? string.Empty).Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength] + "…";
    }
}
