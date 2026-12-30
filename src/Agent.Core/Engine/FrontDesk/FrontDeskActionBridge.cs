using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Runners;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>
/// IFrontDeskActions の実装。窓口のツール呼び出しを受け、エンジン／状態ストア
/// 経由で作用させる。作用系のツール呼び出しはすべて対象の枠組みへ介入履歴
/// （GoalFramework.Interventions）として残し、報告／ゴールツリーで
/// 「上司の介入」として見えるようにする。既存の作用系はアクティブな枠組みに作用する。
/// プランナーへの指示投入は、サイクル結果報告と同じ流儀で、その枠組みの
/// プランナーランナー経由に行う。
/// </summary>
public sealed class FrontDeskActionBridge : IFrontDeskActions
{
    private readonly GoalCycleEngine _engine;
    private readonly IFrameworkRunnerRegistry _frameworkRunners;
    private readonly string? _workFoldersSummary;

    public FrontDeskActionBridge(
        GoalCycleEngine engine, IFrameworkRunnerRegistry frameworkRunners,
        string? workFoldersSummary = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _frameworkRunners = frameworkRunners
            ?? throw new ArgumentNullException(nameof(frameworkRunners));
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
            ? "（内部メモ: 目的は未記録。聞き取れたら update_goal_purpose で記録する）"
            : string.Empty;
        if (!isActive)
        {
            return Task.FromResult(
                $"『{framework.Goal.Title}』を受け付けました。いま進めている作業があるため、こちらは開始待ちです。{purposeNote}");
        }
        return Task.FromResult(_engine.IsPaused
            ? $"『{framework.Goal.Title}』を受け付けました。現在は一時停止中なので、再開の指示があるまで始めません。{purposeNote}"
            : $"『{framework.Goal.Title}』を受け付けました。作業を始めます。{purposeNote}");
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
            return _engine.IsPaused
                ? $"『{framework.Goal.Title}』を受け付けました。前回の内容を引き継ぎますが、現在は一時停止中なので、再開の指示があるまで始めません。"
                : $"『{framework.Goal.Title}』を受け付けました。前回の内容を引き継いで作業を始めます。";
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
            if (!isActive)
            {
                return Task.FromResult(
                    $"『{framework.Goal.Title}』を受け付けました。関連する前回の内容を引き継ぎますが、いま進めている作業があるため、こちらは開始待ちです。");
            }
            return Task.FromResult(_engine.IsPaused
                ? $"『{framework.Goal.Title}』を受け付けました。関連する前回の内容を引き継ぎますが、現在は一時停止中なので、再開の指示があるまで始めません。"
                : $"『{framework.Goal.Title}』を受け付けました。関連する前回の内容を引き継いで作業を始めます。");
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
            var pendingNote = framework.PendingAttentionReport is not null
                ? "確認をお願いしたい事項が残っています。"
                : string.Empty;
            return (wasRunning
                       ? "いまの作業を止めて、"
                       : string.Empty)
                   + $"『{framework.Goal.Title}』を進めます。{pendingNote}";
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
                ? "次に進める作業は決まっていません。"
                : $"いま進めているのは『{State.ActiveFramework.Goal.Title}』です。";
            return $"『{framework.Goal.Title}』を閉じました。記録は残ります。{activeNote}";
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
                    $"『{framework.Goal.Title}』の目的は、すでにその内容になっていました。");
            }
            var missing = framework.Purpose.MissingFieldLabels();
            var missingNote = missing.Count == 0
                ? string.Empty
                : $"（内部メモ: 目的の未記録項目は {string.Join("／", missing)}。聞き取れたら update_goal_purpose で足す）";
            return Task.FromResult(
                $"『{framework.Goal.Title}』の目的を更新しました。今後の作業に反映します。{missingNote}");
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
            await _frameworkRunners.PlannerFor(framework)
                .ReportSupervisorInstructionAsync(framework, instruction, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.LogForDiagnostics($"上司指示のプランナー投入に失敗しました（記録は状態に残っています）: {ex.Message}");
        }

        return "承知しました。今後の作業に反映します。";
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
            ? "止める指示を出しました。いまの作業は区切りのところで止まります。"
            : "いま実行中の作業はありませんでした。");
    }

    public Task<string> PauseFrameworkAsync(CancellationToken cancellationToken)
    {
        _engine.Pause();
        _engine.RecordIntervention(SupervisorInterventionKind.Pause, "フレームワークを一時停止");
        return Task.FromResult(
            "一時停止しました。いまの作業が終わったところで止まり、再開の指示があるまで次は始めません。");
    }

    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken)
    {
        // エラー停止からの再開は、ループ自体の再起動を伴う（Issue #31）
        var wasError = _engine.RunState == EngineRunState.Error;
        var loopError = _engine.LoopError;
        _engine.Resume();
        _engine.RecordIntervention(SupervisorInterventionKind.Resume, "フレームワークを再開");
        return Task.FromResult(wasError
            ? $"エラーで止まっていたため、再起動して再開しました（{loopError}）。"
            : "再開しました。残っている作業があれば進めます。");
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
                ? $"次回は {nextAt:yyyy/MM/dd}({ScheduleCalculator.DayLabel(nextAt.DayOfWeek)}) {nextAt:HH:mm} に実行します。"
                : "次回の実行時刻は未定です。";
            var purposeNote = framework.Purpose.IsEmpty
                ? "（内部メモ: 目的は未記録。聞き取れたら update_goal_purpose で記録する）"
                : string.Empty;
            return Task.FromResult(
                $"『{framework.Goal.Title}』を予定しました（{ScheduleCalculator.Describe(schedule)}）。{nextNote}{purposeNote}");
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
            var runningNote = framework?.CurrentScheduleRunNumber is not null
                ? "いま実行中の分はそのまま続きます。"
                : string.Empty;
            return Task.FromResult(
                $"『{framework?.Goal.Title ?? schedule.FrameworkId}』の予定" +
                $"（{ScheduleCalculator.Describe(schedule)}）を取り消しました。" +
                "今後は実行しません。" + runningNote);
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
            return "いま確認をお願いしている事項はありませんでした。";
        }

        if (kind == SupervisorResponseKind.UpdateGoal
            && pending.LongTermGoalChangeProposal is null)
        {
            _engine.RecordIntervention(
                SupervisorInterventionKind.AttentionResponse,
                $"ゴール更新が指示されたが、サイクル #{pending.CycleNumber} に変更提案が無いため未適用");
            return "いまの確認事項には、目標を変更する提案が含まれていないため、その応答はできませんでした。";
        }

        await _engine.RespondToSupervisorAsync(kind.Value, note);
        _engine.RecordIntervention(
            SupervisorInterventionKind.AttentionResponse,
            $"サイクル #{pending.CycleNumber}『{pending.ShortTermGoalTitle}』へ『{KindLabel(kind.Value)}』で応答" +
            (string.IsNullOrWhiteSpace(note) ? string.Empty : $": {note.Trim()}"));
        return "承知しました。その内容で進めます。";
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
