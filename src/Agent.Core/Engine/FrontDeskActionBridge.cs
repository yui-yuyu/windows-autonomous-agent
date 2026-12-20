using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine;

/// <summary>
/// IFrontDeskActions の実装。窓口のツール呼び出しを受け、エンジン／状態ストア
/// 経由で作用させる。作用系のツール呼び出しはすべて対象の枠組みへ介入履歴
/// （GoalFramework.Interventions）として残し、報告／ゴールツリーで
/// 「上司の介入」として見えるようにする。既存の作用系はアクティブな枠組みに作用する。
/// プランナーへの指示投入は、サイクル結果報告と同じ流儀でランナー経由に行う。
/// </summary>
public sealed class FrontDeskActionBridge : IFrontDeskActions
{
    private readonly GoalCycleEngine _engine;
    private readonly IAgentRunner _runner;
    private readonly string? _workFoldersSummary;

    public FrontDeskActionBridge(
        GoalCycleEngine engine, IAgentRunner runner,
        string? workFoldersSummary = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _workFoldersSummary = workFoldersSummary;
    }

    private AgentState State => _engine.State;

    /// <summary>
    /// 現在の会話ターンの出所（入口・相手。Issue #33）。
    /// 会話層（FrontDeskService）がターン開始時に設定し、終了時に戻す。
    /// add_goal／add_schedule で作る枠組みへ出所として記録される。
    /// ターンは直列化されているため、同時実行で混ざることはない。
    /// </summary>
    public ConversationOrigin? CurrentOrigin { get; set; }

    public Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(FrontStatusSnapshot.Build(
            State, _engine.Phase, _engine.RunState, _engine.LoopError, _engine.Now,
            _engine.FrameworksRoot, _workFoldersSummary));
    }

    public Task<string> ListGoalsAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(FrontStatusSnapshot.BuildFrameworkList(
            State, _engine.FrameworksRoot));
    }

    public Task<string> GetFrameworkReportAsync(
        string? frameworkIdOrTitle, CancellationToken cancellationToken)
    {
        var framework = string.IsNullOrWhiteSpace(frameworkIdOrTitle)
            ? State.ActiveFramework
            : _engine.FindFramework(frameworkIdOrTitle);
        if (framework is null)
        {
            return Task.FromResult(string.IsNullOrWhiteSpace(frameworkIdOrTitle)
                ? "アクティブな枠組み（長期ゴール）が無いため、報告を取得できませんでした。" +
                  "list_goals で枠組みを確認し、タイトルか Id で指定してください。"
                : $"枠組みが見つかりません: {frameworkIdOrTitle}。" +
                  "list_goals で登録簿を確認してください。");
        }
        return Task.FromResult(FrameworkReportSummary.BuildLatest(framework));
    }

    public Task<string> AddGoalAsync(
        string title, string? description, GoalPurpose purpose,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult("長期ゴールのタイトルが空だったため、登録しませんでした。");
        }
        var framework = _engine.AddFramework(title, description, purpose, CurrentOrigin);
        var isActive = State.ActiveFrameworkId == framework.Id;
        var purposeNote = framework.Purpose.IsEmpty
            ? "目的は未記録です。深掘りで聞き取れたら update_goal_purpose で記録してください。"
            : "目的も枠組みに記録しました（プランナー・ワーカー・検証者が共有します）。";
        var startNote = _engine.IsPaused
            ? "現在は一時停止中のため、再開の指示があるまで作業は始まりません。"
            : "ループは常駐しているため、自動で作業が始まります。";
        return Task.FromResult(isActive
            ? $"新しい長期ゴール『{framework.Goal.Title}』を登録し、アクティブにしました。{startNote}{purposeNote}"
            : $"新しい長期ゴール『{framework.Goal.Title}』を下書きとして登録しました。作業を始めるには switch_goal で切り替えてください。{purposeNote}");
    }

    public async Task<string> ReopenGoalAsync(
        string frameworkIdOrTitle, string? newTitle, string? newDescription,
        string? reason, GoalPurpose purpose, CancellationToken cancellationToken)
    {
        try
        {
            var framework = await _engine.ReopenFrameworkAsync(
                frameworkIdOrTitle, newTitle, newDescription, reason, purpose,
                CurrentOrigin, cancellationToken);
            var startNote = _engine.IsPaused
                ? "現在は一時停止中のため、再開の指示があるまで作業は始まりません。"
                : "ループは常駐しているため、自動で作業が始まります。";
            return $"枠組み『{framework.Goal.Title}』を再開し、長期ゴールを " +
                   $"v{framework.Goal.Version} にしました。目的・これまでの文脈・成果物・" +
                   $"作業フォルダ（{FrameworkWorkspace.FolderPath(_engine.FrameworksRoot, framework)}）を引き継ぎ、" +
                   $"ロードマップは作り直します。{startNote}";
        }
        catch (InvalidOperationException ex)
        {
            return $"再開できませんでした: {ex.Message}";
        }
    }

    public Task<string> DeriveGoalAsync(
        string parentFrameworkIdOrTitle, string title, string? description,
        GoalPurpose purpose, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult("長期ゴールのタイトルが空だったため、登録しませんでした。");
        }
        try
        {
            var framework = _engine.DeriveFramework(
                parentFrameworkIdOrTitle, title, description, purpose, CurrentOrigin);
            var isActive = State.ActiveFrameworkId == framework.Id;
            var startNote = _engine.IsPaused
                ? "現在は一時停止中のため、再開の指示があるまで作業は始まりません。"
                : "ループは常駐しているため、自動で作業が始まります。";
            return Task.FromResult(isActive
                ? $"派生元の報告要約と作業フォルダ（読み取り専用）を引き継いで、" +
                  $"新しい長期ゴール『{framework.Goal.Title}』を登録し、アクティブにしました。" +
                  $"専用の作業フォルダは {FrameworkWorkspace.FolderPath(_engine.FrameworksRoot, framework)} です。{startNote}"
                : $"派生元の報告要約と作業フォルダ（読み取り専用）を引き継いで、" +
                  $"新しい長期ゴール『{framework.Goal.Title}』を下書きとして登録しました。" +
                  $"作業を始めるには switch_goal で切り替えてください。" +
                  $"専用の作業フォルダは {FrameworkWorkspace.FolderPath(_engine.FrameworksRoot, framework)} です。");
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"派生登録できませんでした: {ex.Message}");
        }
    }

    public async Task<string> SwitchGoalAsync(
        string frameworkIdOrTitle, CancellationToken cancellationToken)
    {
        try
        {
            var wasRunning = _engine.IsCycleRunning;
            var framework = await _engine.SwitchFrameworkAsync(
                frameworkIdOrTitle, cancellationToken);
            var pendingNote = framework.PendingAttentionReport is { } pending
                ? $"この枠組みにはサイクル #{pending.CycleNumber} の確認待ちが残っています。"
                : string.Empty;
            return (wasRunning
                       ? "実行中の活動を中止してから、"
                       : string.Empty)
                   + $"アクティブな枠組みを『{framework.Goal.Title}』へ切り替えました。{pendingNote}";
        }
        catch (InvalidOperationException ex)
        {
            return $"切り替えられませんでした: {ex.Message}";
        }
    }

    public async Task<string> ArchiveGoalAsync(
        string frameworkIdOrTitle, CancellationToken cancellationToken)
    {
        try
        {
            var framework = await _engine.ArchiveFrameworkAsync(
                frameworkIdOrTitle, cancellationToken);
            var activeNote = State.ActiveFramework is null
                ? "アクティブな枠組みは無くなりました。次に作業する枠組みを switch_goal で選んでください。"
                : $"現在のアクティブな枠組みは『{State.ActiveFramework.Goal.Title}』です。";
            return $"枠組み『{framework.Goal.Title}』をアーカイブしました。記録は残ります。{activeNote}";
        }
        catch (InvalidOperationException ex)
        {
            return $"アーカイブできませんでした: {ex.Message}";
        }
    }

    public Task<string> UpdateGoalPurposeAsync(
        string? frameworkIdOrTitle, GoalPurpose purpose,
        CancellationToken cancellationToken)
    {
        try
        {
            var (framework, changed) = _engine.UpdateFrameworkPurpose(
                frameworkIdOrTitle, purpose);
            if (changed.Count == 0)
            {
                return Task.FromResult(
                    $"枠組み『{framework.Goal.Title}』の目的に変更はありませんでした" +
                    "（新しい内容が無いか、既に同じ内容が記録されています）。");
            }
            var missing = framework.Purpose.MissingFieldLabels();
            var missingNote = missing.Count == 0
                ? "目的の主要項目はそろいました。"
                : $"まだ未記録の項目: {string.Join("／", missing)}" +
                  "（聞き取れたら update_goal_purpose で足してください）。";
            return Task.FromResult(
                $"枠組み『{framework.Goal.Title}』の目的を更新しました" +
                $"（{string.Join("／", changed)}）。" +
                "次回以降の提案・実行・検証の文脈へ反映されます。" + missingNote);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"目的を更新できませんでした: {ex.Message}");
        }
    }

    public async Task<string> InjectDirectiveAsync(
        string directive, CancellationToken cancellationToken)
    {
        var text = (directive ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "指示の内容が空だったため、記録しませんでした。";
        }

        var framework = State.ActiveFramework;
        if (framework is null)
        {
            return "アクティブな枠組み（長期ゴール）が無いため、指示を記録できませんでした。" +
                   "先に add_goal でゴールを登録してください。";
        }
        var instruction = _engine.RecordSupervisorInstruction(text, "窓口チャット（ツール）");
        _engine.RecordIntervention(SupervisorInterventionKind.Directive, text);

        // その枠組みのプランナーの継続セッションへも投入し、次回以降の提案で参照させる
        // （サイクル結果報告と同じ流儀）。失敗しても記録自体は状態に残るため止めない。
        try
        {
            await _runner.ReportSupervisorInstructionAsync(framework, instruction, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.LogForDiagnostics($"上司指示のプランナー投入に失敗しました（記録は状態に残っています）: {ex.Message}");
        }

        return $"指示を記録しました: {text}（枠組み『{framework.Goal.Title}』に残し、そのプランナーが今後の提案で参照します）";
    }

    public Task<string> CancelCurrentActivityAsync(
        string reason, CancellationToken cancellationToken)
    {
        var detail = string.IsNullOrWhiteSpace(reason) ? "上司指示による中止" : reason.Trim();
        var cancelled = _engine.CancelCurrentActivity(detail);
        _engine.RecordIntervention(
            SupervisorInterventionKind.Cancel,
            cancelled ? $"実行中のサイクルを中止: {detail}" : $"中止が指示されたが実行中のサイクルなし: {detail}");
        return Task.FromResult(cancelled
            ? "実行中のサイクル／短期ゴールの中止を開始しました。中止されたことは理由とともに報告へ記録されます。"
            : "現在実行中のサイクルはありません。中止する対象がないため、何もしていません。");
    }

    public Task<string> PauseFrameworkAsync(CancellationToken cancellationToken)
    {
        _engine.Pause();
        _engine.RecordIntervention(SupervisorInterventionKind.Pause, "フレームワークを一時停止");
        return Task.FromResult(
            "フレームワークを一時停止しました。現在のサイクルが終わったところで止まります。" +
            "再開の指示があるまで新しいサイクルは始まらず、アプリを再起動しても停止したままです。");
    }

    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken)
    {
        // エラー停止からの再開は、ループ自体の再起動を伴う（Issue #31）
        var wasError = _engine.RunState == EngineRunState.Error;
        var loopError = _engine.LoopError;
        _engine.Resume();
        _engine.RecordIntervention(SupervisorInterventionKind.Resume, "フレームワークを再開");
        return Task.FromResult(wasError
            ? $"エラー停止（{loopError}）からループを再起動して再開しました。"
            : "フレームワークを再開しました。未完了ゴールがあれば自動でサイクルが回ります。");
    }

    public Task<string> AddScheduleAsync(
        string title, string? description, GoalPurpose purpose,
        string? daysOfWeek, string? timeOfDay, string? recurrence, string? onceAt,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return Task.FromResult("長期ゴールのタイトルが空だったため、登録しませんでした。");
        }
        var parsedRecurrence = ScheduleCalculator.ParseRecurrence(recurrence);
        if (parsedRecurrence is null)
        {
            return Task.FromResult(
                $"繰り返し方を解釈できませんでした: {recurrence}。" +
                "weekly（毎週）または once（一回限り）で指定してください。登録していません。");
        }
        DateTimeOffset? parsedOnceAt = null;
        if (!string.IsNullOrWhiteSpace(onceAt))
        {
            // 日時はローカル時刻の壁時計として解釈し、エンジンの現在時刻の
            // オフセットを付ける（実行環境のタイムゾーン設定に引きずられない）
            if (!DateTime.TryParse(onceAt.Trim(), out var wallClock))
            {
                return Task.FromResult(
                    $"一回限りの発火日時を解釈できませんでした: {onceAt}。" +
                    "\"2026-12-14 09:00\" のような形式で指定してください。登録していません。");
            }
            var at = new DateTimeOffset(
                DateTime.SpecifyKind(wallClock, DateTimeKind.Unspecified),
                _engine.Now.Offset);
            parsedOnceAt = at;
            parsedRecurrence = ScheduleRecurrence.Once;
            if (at <= _engine.Now)
            {
                return Task.FromResult(
                    $"一回限りの発火日時 {at:yyyy/MM/dd HH:mm} は既に過ぎているため、登録しませんでした。" +
                    "未来の日時を指定してください。");
            }
        }
        var days = new List<DayOfWeek>();
        if (parsedOnceAt is null)
        {
            var parsedDays = ScheduleCalculator.ParseDaysOfWeek(daysOfWeek);
            if (parsedDays is null)
            {
                return Task.FromResult(
                    $"発火する曜日を解釈できませんでした: {daysOfWeek}。" +
                    "「月」「月・水・金」「平日」のような形式で指定してください。登録していません。");
            }
            days = parsedDays;
            if (ScheduleCalculator.ParseTimeOfDay(timeOfDay) is null)
            {
                return Task.FromResult(
                    $"発火時刻を解釈できませんでした: {timeOfDay}。" +
                    "\"09:00\" のような形式で指定してください。登録していません。");
            }
        }
        try
        {
            var (schedule, framework) = _engine.AddSchedule(
                title, description, purpose, parsedRecurrence.Value, days,
                timeOfDay ?? string.Empty, parsedOnceAt, CurrentOrigin);
            var next = ScheduleCalculator.NextFireAt(schedule, _engine.Now);
            var nextNote = next is { } nextAt
                ? $"次回は {nextAt:yyyy/MM/dd}({ScheduleCalculator.DayLabel(nextAt.DayOfWeek)}) {nextAt:HH:mm} に発火します。"
                : "次回発火は未定です。";
            var purposeNote = framework.Purpose.IsEmpty
                ? "目的は未記録です。深掘りで聞き取れたら update_goal_purpose で記録してください。"
                : "目的も枠組みに記録しました（毎回の実行で共通に使われます）。";
            return Task.FromResult(
                $"定時実行『{framework.Goal.Title}』を登録しました" +
                $"（{ScheduleCalculator.Describe(schedule)}）。{nextNote}" +
                "発火したら実行キューへ入り、作業中なら順番待ちして実行されます。" +
                purposeNote);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult($"定時実行を登録できませんでした: {ex.Message}");
        }
    }

    public Task<string> ListSchedulesAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(FrontStatusSnapshot.BuildScheduleList(State, _engine.Now));
    }

    public Task<string> CancelScheduleAsync(
        string scheduleIdOrFrameworkIdOrTitle, CancellationToken cancellationToken)
    {
        try
        {
            var (schedule, framework) = _engine.CancelSchedule(
                scheduleIdOrFrameworkIdOrTitle);
            var runningNote = framework?.CurrentScheduleRunNumber is { } runNumber
                ? $"実行中の第{runNumber}回はそのまま続きます。"
                : string.Empty;
            return Task.FromResult(
                $"定時実行『{framework?.Goal.Title ?? schedule.FrameworkId}』" +
                $"（{ScheduleCalculator.Describe(schedule)}）を取り消しました。" +
                "以後の発火は止まり、実行待ち分も取り除きました。" + runningNote);
        }
        catch (InvalidOperationException ex)
        {
            return Task.FromResult($"定時実行を取り消せませんでした: {ex.Message}");
        }
    }

    public async Task<string> RespondAttentionAsync(
        string action, string? note, CancellationToken cancellationToken)
    {
        var kind = ParseAction(action);
        if (kind is null)
        {
            // 解釈できない応答は適用しない（状態は変更していないことを結果文で明示する）
            return "応答の種類を解釈できませんでした。approve（承認）／redirect（方向修正）／" +
                   "retry（やり直し）／update_goal（ゴール更新）のいずれかで指定してください。状態は変更していません。";
        }

        var pending = _engine.PendingAttentionReport;
        if (pending is null)
        {
            _engine.RecordIntervention(
                SupervisorInterventionKind.AttentionResponse,
                $"確認応答『{KindLabel(kind.Value)}』が指示されたが、確認待ちは無かったため未適用");
            return "現在、確認待ちの報告はありません。そのため応答は適用されませんでした。";
        }

        if (kind == SupervisorResponseKind.UpdateGoal
            && pending.LongTermGoalChangeProposal is null)
        {
            _engine.RecordIntervention(
                SupervisorInterventionKind.AttentionResponse,
                $"ゴール更新が指示されたが、サイクル #{pending.CycleNumber} に変更提案が無いため未適用");
            return $"サイクル #{pending.CycleNumber} の確認事項には長期ゴールの変更提案が含まれていないため、ゴール更新は適用できませんでした。";
        }

        await _engine.RespondToSupervisorAsync(kind.Value, note);
        _engine.RecordIntervention(
            SupervisorInterventionKind.AttentionResponse,
            $"サイクル #{pending.CycleNumber}『{pending.ShortTermGoalTitle}』へ『{KindLabel(kind.Value)}』で応答" +
            (string.IsNullOrWhiteSpace(note) ? string.Empty : $": {note.Trim()}"));
        return $"確認待ちのサイクル #{pending.CycleNumber}『{pending.ShortTermGoalTitle}』へ『{KindLabel(kind.Value)}』で応答しました。";
    }

    /// <summary>ツール引数の action 文字列を応答の種類へ解釈する（英語キーと日本語表記の両対応）。</summary>
    private static SupervisorResponseKind? ParseAction(string? action) =>
        (action ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "approve" or "承認" => SupervisorResponseKind.Approve,
            "redirect" or "方向修正" => SupervisorResponseKind.Redirect,
            "retry" or "やり直し" => SupervisorResponseKind.Retry,
            "update_goal" or "updategoal" or "ゴール更新" => SupervisorResponseKind.UpdateGoal,
            _ => null,
        };

    private static string KindLabel(SupervisorResponseKind kind) => kind switch
    {
        SupervisorResponseKind.Approve => "承認",
        SupervisorResponseKind.Redirect => "方向修正",
        SupervisorResponseKind.Retry => "やり直し",
        SupervisorResponseKind.UpdateGoal => "ゴール更新",
        _ => kind.ToString(),
    };
}
