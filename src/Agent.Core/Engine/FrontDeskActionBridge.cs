using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// IFrontDeskActions の実装。窓口のツール呼び出しを受け、エンジン／状態ストア
/// 経由で作用させる。作用系のツール呼び出しはすべて状態へ介入履歴
/// （AgentState.Interventions）として残し、報告／ゴールツリーで
/// 「上司の介入」として見えるようにする。
/// プランナーへの指示投入は、サイクル結果報告と同じ流儀でランナー経由に行う。
/// </summary>
public sealed class FrontDeskActionBridge : IFrontDeskActions
{
    private readonly GoalCycleEngine _engine;
    private readonly IAgentRunner _runner;

    public FrontDeskActionBridge(GoalCycleEngine engine, IAgentRunner runner)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    private AgentState State => _engine.State;

    public Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        return Task.FromResult(FrontStatusSnapshot.Build(State, _engine.Phase));
    }

    public async Task<string> InjectDirectiveAsync(
        string directive, CancellationToken cancellationToken)
    {
        var text = (directive ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return "指示の内容が空だったため、記録しませんでした。";
        }

        var instruction = _engine.RecordSupervisorInstruction(text, "窓口チャット（ツール）");
        _engine.RecordIntervention(SupervisorInterventionKind.Directive, text);

        // プランナーの継続セッションへも投入し、次回以降の提案で参照させる
        // （サイクル結果報告と同じ流儀）。失敗しても記録自体は状態に残るため止めない。
        try
        {
            await _runner.ReportSupervisorInstructionAsync(State, instruction, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.LogForDiagnostics($"上司指示のプランナー投入に失敗しました（記録は状態に残っています）: {ex.Message}");
        }

        return $"指示を記録しました: {text}（状態ストアに残し、プランナーが今後の提案で参照します）";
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
        return Task.FromResult("フレームワークを一時停止しました。現在のサイクルが終わったところで止まります。再開の指示があるまで新しいサイクルは始まりません。");
    }

    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken)
    {
        _engine.Resume();
        _engine.RecordIntervention(SupervisorInterventionKind.Resume, "フレームワークを再開");
        return Task.FromResult("フレームワークを再開しました。");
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
