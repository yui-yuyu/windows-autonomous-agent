using Agent.Core.Engine.Transport;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>プランナー・ワーカー・検証者が共有するプロンプトの節。</summary>
internal static class MafPromptSections
{
    /// <summary>
    /// 枠組みの目的（何のためにやるか）をプロンプト用の節にする。
    /// プランナー・ワーカー・検証者が共有する文脈で、短期ゴールの「狙い」の出所と
    /// ゴール設定の根拠になる。未記録の場合はその旨を明記する。
    /// </summary>
    internal static string PurposeSection(AgentSettings settings, GoalFramework framework)
    {
        var lines = framework.Purpose.ToPromptLines().ToList();
        var purpose = framework.Purpose.IsEmpty
            ? "- 目的: （未記録。長期ゴールの文面から判断すること）\n"
              + "  - 成果物ファイル: 不要（既定。ファイルは作らず、結果は報告に含める）"
            : "- 目的（何のためにやるか。判断はこれに沿わせること）:\n"
              + string.Join("\n", lines.Select(l => $"  {l}"));
        // 定時実行では、今回分（第N回）の仕事であることを全役割で共有する
        if (framework.CurrentScheduleRunNumber is { } runNumber)
        {
            purpose += $"\n- 定時実行: この枠組みは定時実行で、現在は第{runNumber}回" +
                       $"（発火 {framework.CurrentScheduleRunScheduledFor:yyyy/MM/dd HH:mm}）の実行中です。" +
                       "長期ゴールは繰り返しの仕事そのもので、今回分の完了が達成の定義です。" +
                       "前回までの成果物や記録があれば、差分を意識して今回分を仕上げてください。";
        }
        // 派生枠組みでは親の要約と作業フォルダを全役割で共有する（Issue #35）
        if (!string.IsNullOrWhiteSpace(framework.ParentContextSummary))
        {
            purpose += "\n- 派生元の情報（素材を活用し、同じ抽出・調査を繰り返さないこと）:\n"
                       + string.Join("\n", framework.ParentContextSummary
                           .Split('\n').Select(l => $"  {l}"));
        }
        purpose += "\n" + FrameworkWorkspace.PromptLines(
            settings.ResolvedFrameworksRoot, framework, settings.ResolvedWorkFolders);
        TimingScope.AddPart("目的", purpose.Length);
        return purpose;
    }

    /// <summary>
    /// 枠組みメモの直近分をプランナー文脈用の節にする（Issue #44）。
    /// ワーカー／プランナーが残した記録を、次の判断材料として渡す。
    /// メモが無ければ「（なし）」。
    /// </summary>
    internal static string FrameworkNotesSection(GoalFramework framework)
    {
        var lines = FrameworkNotes.RecentLines(framework, 10);
        return lines.Count == 0
            ? "- 枠組みメモ（直近）: （なし）"
            : "- 枠組みメモ（直近。作業中の記録。判断材料にすること）:\n"
              + string.Join("\n", lines.Select(l => $"  - {l}"));
    }
}
