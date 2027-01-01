using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

namespace Agent.Runners.Maf.Planner;

internal sealed class PlannerReports(
    TurnDelegate<PlannerTurnContext, PlannerResponse> reporting, IAgentCallObserver observer)
{
    internal async Task<TokenUsage> ReportCycleResultAsync(
        CycleReport report, CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerCycleReport);
        // サイクル結果をプランナーへ「報告」として投入し、文脈に蓄積させる。
        // 次の提案・評価はこの報告と、必要に応じて file_read で確認した成果物を踏まえて行われる。
        // 投入に失敗してもサイクルは止めない（状態プロンプト側で事実は次回も渡る）。
        var driftNote = report.DirectionCheck is { OnTrack: false } drift
            ? $"\n            - 方向確認の逸脱: {DirectionText.SeverityLabel(drift.Severity)} - {drift.DriftReason}" +
              "（次の短期ゴールや指示で軌道修正してください。検証者の指摘をそのまま作業指示にしないこと）"
            : string.Empty;
        var prompt = $"""
            【報告: サイクル #{report.CycleNumber} の結果】
            - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
            - 結果: {report.Outcome}／方向確認: {DirectionText.Label(report.DirectionCheck)}
            - 完了内容: {report.CompletedSummary}
            - 証拠（成果物の所在）:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"  - {e}")))}
            - 方向確認メモ: {report.DirectionCheck?.Notes ?? "（なし）"}{driftNote}
            - ステップ評価の要約: {report.RoadmapNote ?? "（評価なし）"}
            {(report.EscalationReason is not null ? $"- 確認事項: {report.EscalationReason}" : string.Empty)}
            この報告は記録のみです。成果物の実物確認が必要なら file_read を使ってください。
            返答は短い受領のみで構いません。
            """;
        try
        {
            var response = await reporting(
                new PlannerTurnContext(AgentCallKind.PlannerCycleReport, prompt), cancellationToken);
            return response.Usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            observer.OnDiagnosticLog(
                $"サイクル結果のプランナーへの報告に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    internal async Task<TokenUsage> ReportSupervisorInstructionAsync(
        SupervisorInstruction instruction, CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerSupervisorInstruction);
        // 上司役の指示をプランナーへ投入し、以後の提案・評価の文脈に蓄積させる
        // （サイクル結果報告と同じ流儀）。指示の正本は状態ストア側にあり、
        // 投入に失敗してもサイクルやチャットは止めない。
        var prompt = $"""
            【上司指示】
            上司役から次の指示がありました。今後の提案・評価ではこの指示を優先してください。
            - 指示: {instruction.Text}
            - 受け取り経路: {instruction.Source}（{instruction.RecordedAt:yyyy/MM/dd HH:mm}）
            この伝達は記録のみです。返答は短い受領のみで構いません。
            """;
        try
        {
            var response = await reporting(
                new PlannerTurnContext(AgentCallKind.PlannerSupervisorInstruction, prompt), cancellationToken);
            return response.Usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            observer.OnDiagnosticLog(
                $"上司指示のプランナーへの投入に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }
}
