using Agent.Core.Engine.Cycle;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>
/// 窓口へ渡す状態スナップショットを組み立てる共通部品。
/// 全文は get_status／list_goals ツールから引く形とし、毎ターンのプロンプトには
/// 差し込まない（状態ブロックが毎ターン渡ると、窓口が依頼への応答ではなく
/// 状況説明を返してしまうため。Issue #43）。毎ターン渡すのは
/// <see cref="BuildOneLineNote"/> の1行だけ。
/// 窓口が現況の質問（進捗・次にやること・止まっている理由・トークン消費）に
/// 根拠を持って答えられる材料をここへ集約する。正本は状態ストアであり、これはその写し。
/// 枠組みの一般化により、登録簿全体の一覧と、アクティブな枠組みの詳細を載せる。
/// </summary>
public static class FrontStatusSnapshot
{
    public static string Build(
        AgentState state, CyclePhase phase,
        EngineRunState? runState = null, string? loopError = null,
        DateTimeOffset? now = null, string? frameworksRoot = null,
        string? workFoldersSummary = null)
    {
        var effectiveNow = now ?? DateTimeOffset.Now;
        // 稼働状態（Issue #31）: ループは常駐しているため、「動いていない理由」は
        // この行で答えられるようにする。呼び出し側がエンジンの現在値を渡すのが正で、
        // 渡されない場合は状態ストアから推定する（一時停止・確認待ち・待機のみ）。
        var effectiveRunState = runState ?? DeriveRunState(state);
        var runStateLine = $"- 稼働状態: {RunStateLabel(effectiveRunState)}";
        if (effectiveRunState == EngineRunState.Error && !string.IsNullOrWhiteSpace(loopError))
        {
            runStateLine += $"（{loopError}。resume_framework で再開を指示するとループを再起動します）";
        }
        else if (effectiveRunState == EngineRunState.Paused)
        {
            runStateLine += "（resume_framework で再開できます。再起動後も停止したままです）";
        }
        var lines = new List<string>
        {
            runStateLine,
            $"- 現在のフェーズ: {PhaseDisplayName(phase)}",
        };
        if (!string.IsNullOrWhiteSpace(workFoldersSummary))
        {
            lines.Add($"- {workFoldersSummary}");
        }
        lines.AddRange(BuildFrameworkListLines(state, frameworksRoot));
        lines.AddRange(BuildScheduleLines(state, effectiveNow));

        var framework = state.ActiveFramework;
        if (framework is null)
        {
            lines.Add("- アクティブな枠組み: （なし。add_goal で新しい長期ゴールを登録するか、" +
                      "switch_goal で下書き・休止中の枠組みを選ぶと作業が始まります）");
        }
        else
        {
            var goal = framework.Goal;
            lines.Add($"- アクティブな枠組み: 『{goal.Title}』（v{goal.Version}／状態: {FrameworkStatusLabel(framework.Status)}）");
            if (!string.IsNullOrWhiteSpace(framework.WorkFolderName))
            {
                lines.Add($"  - 専用の作業フォルダ: {FolderDisplay(frameworksRoot, framework.WorkFolderName)}" +
                          (string.IsNullOrWhiteSpace(framework.ParentWorkFolderName)
                              ? string.Empty
                              : $"（派生元フォルダ {FolderDisplay(frameworksRoot, framework.ParentWorkFolderName)} は読み取り専用で参照可）"));
            }
            if (framework.ParentFrameworkId is { } parentFrameworkId)
            {
                lines.Add($"  - 派生元: 『{state.FindFramework(parentFrameworkId)?.Goal.Title ?? parentFrameworkId}』");
            }
            if (framework.ScheduleId is { } activeScheduleId
                && state.FindSchedule(activeScheduleId) is { } activeSchedule)
            {
                lines.Add(framework.CurrentScheduleRunNumber is { } runNumber
                    ? $"  - 定時実行: {ScheduleCalculator.Describe(activeSchedule)}／第{runNumber}回を実行中" +
                      $"（発火 {framework.CurrentScheduleRunScheduledFor:yyyy/MM/dd HH:mm}）"
                    : $"  - 定時実行: {ScheduleCalculator.Describe(activeSchedule)}／次回待ち" +
                      (ScheduleCalculator.NextFireAt(activeSchedule, effectiveNow) is { } nextAt
                          ? $"（次回発火 {nextAt:yyyy/MM/dd HH:mm}）"
                          : string.Empty));
            }
            if (!string.IsNullOrWhiteSpace(goal.Description))
            {
                lines.Add($"  - 説明: {goal.Description}");
            }
            var purposeLines = framework.Purpose.ToPromptLines().ToList();
            if (framework.Purpose.IsEmpty)
            {
                lines.Add("  - 目的: （未記録）");
            }
            else
            {
                lines.Add("  - 目的:");
                lines.AddRange(purposeLines.Select(l => $"  {l}"));
            }
            if (goal.CompletionCriteria.Count > 0)
            {
                lines.Add($"  - 完了条件: {string.Join(" / ", goal.CompletionCriteria)}");
            }
            if (framework.Roadmap is { } roadmap)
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
            lines.Add($"- 完了サイクル数: {framework.CycleCount}");
            var lastReport = framework.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
            if (lastReport is not null)
            {
                lines.Add($"- 直近の報告: サイクル #{lastReport.CycleNumber}『{lastReport.ShortTermGoalTitle}』" +
                          $"結果: {lastReport.Outcome}／方向確認: {DirectionText.Label(lastReport.DirectionCheck)}");
                // 申し送り（Issue #36）を優先する。毎ターンの分量を抑えるため
                // スナップショットでは短くし、全文はツール／配達文で渡す
                if (!string.IsNullOrWhiteSpace(lastReport.FrontDeskHandover))
                {
                    lines.Add($"  - 窓口への申し送り（プランナー報告）: {Truncate(lastReport.FrontDeskHandover)}");
                }
                else
                {
                    lines.Add($"  - 完了内容: {Truncate(lastReport.CompletedSummary)}");
                }
                var evidence = lastReport.VerificationEvidence
                    .Where(e => !string.IsNullOrWhiteSpace(e)).Take(3).ToList();
                if (evidence.Count > 0)
                {
                    lines.Add($"  - 成果物の所在・証拠: {string.Join("／", evidence.Select(e => Truncate(e)))}");
                }
                lines.Add("  - 実施内容の詳細は get_framework_report で読めます。");
                lines.Add($"  - 次の短期ゴール案: {lastReport.NextProposal}");
                if (lastReport.InterventionNote is not null)
                {
                    lines.Add($"  - 上司の介入: {lastReport.InterventionNote}");
                }
            }
            if (framework.PendingAttentionReport is { } pending)
            {
                lines.Add($"- 確認待ち: あり（サイクル #{pending.CycleNumber}『{pending.ShortTermGoalTitle}』）");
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
            lines.Add($"- この枠組みの累計トークン: 入力 {framework.TotalInputTokens:N0}" +
                      $"（読 {framework.TotalCachedReadTokens:N0}／書 {framework.TotalCacheWriteTokens:N0}）" +
                      $" / 出力 {framework.TotalOutputTokens:N0} / 合計 {framework.TotalTokens:N0}");
            if (framework.SupervisorInstructions.Count > 0)
            {
                lines.Add("- 上司役の指示（直近）:");
                lines.AddRange(framework.SupervisorInstructions.TakeLast(5).Select(i =>
                    $"  - {i.Text}（{i.RecordedAt:yyyy/MM/dd HH:mm}）"));
            }
            if (framework.Interventions.Count > 0)
            {
                lines.Add("- 上司の介入履歴（直近）:");
                lines.AddRange(framework.Interventions.TakeLast(5).Select(i =>
                    $"  - [{i.Kind}] {i.Detail}（{i.OccurredAt:yyyy/MM/dd HH:mm}）"));
            }
            if (framework.Lessons.Count > 0)
            {
                lines.Add("- 教訓（直近）:");
                lines.AddRange(framework.Lessons.TakeLast(3).Select(l => $"  - {l}"));
            }
        }
        var totals = state.GetUsageSnapshot();
        lines.Add($"- 全体の累計トークン: 入力 {totals.InputTokens:N0}" +
                  $"（読 {totals.CachedReadTokens:N0}／書 {totals.CacheWriteTokens:N0}）" +
                  $" / 出力 {totals.OutputTokens:N0} / 合計 {totals.TotalTokens:N0}");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 毎ターンのプロンプトに添える1行メモ（Issue #43）。
    /// アクティブ枠組みの有無と確認待ちの有無だけを伝え、詳細は
    /// get_status で引く形にする。状況説明の材料を毎ターン渡さないための最小限。
    /// </summary>
    public static string BuildOneLineNote(
        AgentState state, EngineRunState? runState = null, string? loopError = null)
    {
        var effectiveRunState = runState ?? DeriveRunState(state);
        var framework = state.ActiveFramework;
        var parts = new List<string>();
        if (framework is null)
        {
            parts.Add("アクティブな枠組みなし");
        }
        else
        {
            parts.Add($"アクティブな枠組み『{framework.Goal.Title}』" +
                      $"（{FrameworkStatusLabel(framework.Status)}）");
            if (framework.PendingAttentionReport is not null)
            {
                parts.Add("確認待ちあり");
            }
        }
        if (effectiveRunState is EngineRunState.Paused)
        {
            parts.Add("一時停止中");
        }
        else if (effectiveRunState is EngineRunState.Error)
        {
            parts.Add(string.IsNullOrWhiteSpace(loopError)
                ? "エラー停止中"
                : $"エラー停止中（{loopError}）");
        }
        return $"（参考: {string.Join("／", parts)}。" +
               "状態の詳細が要るときは get_status で取得してください）";
    }

    /// <summary>常駐ループの稼働状態の日本語表示（画面の状態表示とも共用する）。</summary>
    public static string RunStateLabel(EngineRunState runState) => runState switch
    {
        EngineRunState.Waiting => "待機中（未完了ゴールなし）",
        EngineRunState.Running => "稼働中",
        EngineRunState.Paused => "一時停止中",
        EngineRunState.WaitingForSupervisor => "確認待ち",
        EngineRunState.Error => "エラー停止",
        _ => runState.ToString(),
    };

    /// <summary>
    /// エンジンの現在値が渡されない場合に、状態ストアだけから稼働状態を推定する。
    /// エラー停止と稼働中／待機中の区別は状態だけでは付かないため、近似でよい。
    /// </summary>
    private static EngineRunState DeriveRunState(AgentState state)
    {
        if (state.IsPaused)
        {
            return EngineRunState.Paused;
        }
        var framework = state.ActiveFramework;
        if (framework?.PendingAttentionCycleNumber is not null)
        {
            return EngineRunState.WaitingForSupervisor;
        }
        return framework is not null
               && framework.Status != GoalFrameworkStatus.Archived
               && framework.Status != GoalFrameworkStatus.Achieved
               && framework.Goal.Status != LongTermGoalStatus.Achieved
            ? EngineRunState.Running
            : EngineRunState.Waiting;
    }

    /// <summary>登録簿の枠組み一覧（list_goals ツール用）。</summary>
    public static string BuildFrameworkList(
        AgentState state, string? frameworksRoot = null) =>
        string.Join("\n", BuildFrameworkListLines(state, frameworksRoot));

    /// <summary>定時実行スケジュール一覧と実行キュー（list_schedules ツール用）。</summary>
    public static string BuildScheduleList(AgentState state, DateTimeOffset? now = null) =>
        string.Join("\n", BuildScheduleLines(state, now ?? DateTimeOffset.Now));

    /// <summary>
    /// 定時実行スケジュールと実行キューの状態行（Issue #32）。次回発火時刻と
    /// 実行待ちの有無が窓口の回答根拠になる。
    /// </summary>
    private static List<string> BuildScheduleLines(AgentState state, DateTimeOffset now)
    {
        var lines = new List<string>();
        if (state.Schedules.Count == 0)
        {
            lines.Add("- 定時実行スケジュール: （まだ登録なし）");
        }
        else
        {
            lines.Add($"- 定時実行スケジュール（{state.Schedules.Count} 件）:");
            foreach (var schedule in state.Schedules)
            {
                var framework = state.FindFramework(schedule.FrameworkId);
                var title = framework?.Goal.Title ?? schedule.FrameworkId;
                var status = !schedule.Enabled
                    ? schedule.CancelledAt is not null ? "取消済み" : "無効（一回限り実行済み等）"
                    : framework?.CurrentScheduleRunNumber is { } runNumber
                        ? $"第{runNumber}回を実行中"
                        : state.ScheduleQueue.Any(q => q.ScheduleId == schedule.Id)
                            ? "発火済み・実行待ち"
                            : "次回待ち";
                var next = ScheduleCalculator.NextFireAt(schedule, now);
                var nextNote = next is { } nextAt
                    ? $"／次回発火 {nextAt:yyyy/MM/dd}({ScheduleCalculator.DayLabel(nextAt.DayOfWeek)}) {nextAt:HH:mm}"
                    : string.Empty;
                var runNote = framework is { ScheduleRunCount: > 0 }
                    ? $"／通算 {framework.ScheduleRunCount} 回実行"
                    : string.Empty;
                lines.Add($"  - 『{title}』（{ScheduleCalculator.Describe(schedule)}／{status}" +
                          $"{nextNote}{runNote}／schedule id: {schedule.Id}）");
            }
        }
        if (state.ScheduleQueue.Count == 0)
        {
            lines.Add("- 定時実行の実行キュー: （空）");
        }
        else
        {
            lines.Add($"- 定時実行の実行キュー（{state.ScheduleQueue.Count} 件、順番待ち）:");
            foreach (var (item, index) in state.ScheduleQueue.Select((q, i) => (q, i)))
            {
                var title = state.FindFramework(item.FrameworkId)?.Goal.Title ?? item.FrameworkId;
                lines.Add($"  - {index + 1}. 『{title}』（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm} に発火）");
            }
        }
        return lines;
    }

    private static List<string> BuildFrameworkListLines(
        AgentState state, string? frameworksRoot = null)
    {
        var lines = new List<string>();
        if (state.Frameworks.Count == 0)
        {
            lines.Add("- 枠組みの登録簿: （まだ登録なし）");
            return lines;
        }
        lines.Add($"- 枠組みの登録簿（{state.Frameworks.Count} 件）:");
        foreach (var framework in state.Frameworks)
        {
            var activeMark = state.ActiveFrameworkId == framework.Id ? "【アクティブ】" : string.Empty;
            var roadmapNote = framework.Roadmap is { } roadmap
                ? $"ロードマップ {roadmap.CompletedCount}/{roadmap.Steps.Count}"
                : "ロードマップ未生成";
            var pendingNote = framework.PendingAttentionReport is { } pending
                ? $"／確認待ちあり（サイクル #{pending.CycleNumber}）"
                : string.Empty;
            var scheduleNote = framework.ScheduleId is { } scheduleId
                               && state.FindSchedule(scheduleId) is { } schedule
                ? $"／定時実行（{ScheduleCalculator.Describe(schedule)}" +
                  (framework.CurrentScheduleRunNumber is { } runNumber
                      ? $"／第{runNumber}回を実行中"
                      : schedule.Enabled ? "／次回待ち" : "／無効") + "）"
                : string.Empty;
            var parentNote = framework.ParentFrameworkId is { } parentId
                ? $"／派生元: 『{state.FindFramework(parentId)?.Goal.Title ?? parentId}』"
                : string.Empty;
            var folderNote = string.IsNullOrWhiteSpace(framework.WorkFolderName)
                ? string.Empty
                : $"／作業フォルダ: {FolderDisplay(frameworksRoot, framework.WorkFolderName)}";
            lines.Add($"  - {activeMark}『{framework.Goal.Title}』（v{framework.Goal.Version}／" +
                      $"{FrameworkStatusLabel(framework.Status)}／完了サイクル {framework.CycleCount}／" +
                      $"{roadmapNote}{pendingNote}{scheduleNote}{parentNote}{folderNote}／id: {framework.Id}）");
        }
        return lines;
    }

    /// <summary>
    /// 作業フォルダの表示パス。親フォルダが分かれば実体の絶対パス、
    /// 分からなければ保存された名前をそのまま出す（Issue #39）。
    /// </summary>
    private static string FolderDisplay(string? frameworksRoot, string? folderName) =>
        frameworksRoot is null
            ? folderName ?? string.Empty
            : FrameworkWorkspace.FolderPathForName(frameworksRoot, folderName)
              ?? folderName ?? string.Empty;

    /// <summary>枠組みの状態の日本語表示。</summary>
    public static string FrameworkStatusLabel(GoalFrameworkStatus status) => status switch
    {
        GoalFrameworkStatus.Draft => "下書き",
        GoalFrameworkStatus.Active => "作業中",
        GoalFrameworkStatus.Achieved => "達成",
        GoalFrameworkStatus.Suspended => "休止中",
        GoalFrameworkStatus.Archived => "アーカイブ済み",
        _ => status.ToString(),
    };

    /// <summary>スナップショット向けに長い文を丸める（全文は状態側に残っている）。</summary>
    private static string Truncate(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";

    /// <summary>フェーズの日本語表示。</summary>
    public static string PhaseDisplayName(CyclePhase phase) => phase switch
    {
        CyclePhase.Assessing => "現状把握",
        CyclePhase.Proposing => "短期ゴール提案",
        CyclePhase.Executing => "実行",
        CyclePhase.DirectionChecking => "方向確認",
        CyclePhase.Updating => "振り返り",
        CyclePhase.Completed => "完了（待機中）",
        CyclePhase.Escalated => "エスカレーション",
        CyclePhase.WaitingForSupervisor => "確認待ち",
        _ => phase.ToString(),
    };
}
