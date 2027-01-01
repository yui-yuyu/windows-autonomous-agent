using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Models;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Transport;

namespace Agent.Runners.Maf.Worker;

internal static class WorkerResponseParser
{
    internal static ExecutionResult ProjectResult(
        WorkerSession.PreparedSession prepared, ObservedAgentRun run)
    {
        var steps = prepared.Recorder.Steps.ToList();
        if (run.CompactionDetected)
        {
            // 圧縮は呼び出しの冒頭で起きるため、ステップ列の先頭にマーカーを置く
            steps.Insert(0, CompactionMarker.CreateStep(
                run.CompactionSummaryInputTokens, run.PostCompactionInputTokens));
        }
        var text = AgentResponseText.ExtractFinalText(run.Response);
        var parsed = TryParseExecutionResponse(text);
        // パース不能な実行結果は「失敗」として返し、確認待ちへ倒す。
        // usage と steps の合流（ExecutionResult の組み立て）はここで行う
        return parsed is null
            ? new ExecutionResult(
                Succeeded: false,
                Summary: $"実行結果の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}",
                Evidence: Array.Empty<string>(),
                Usage: run.Usage,
                Steps: steps)
            : new ExecutionResult(
                parsed.Succeeded, parsed.Summary, parsed.Evidence,
                run.Usage, steps, parsed.Declarations);
    }

    /// <summary>
    /// 実行応答（JSON）の解釈結果。usage や steps は含まない
    /// （ExecutionResult への組み立ては呼び出し側が行う）。
    /// </summary>
    private sealed record ParsedExecutionResponse(
        bool Succeeded,
        string Summary,
        IReadOnlyList<string> Evidence,
        IReadOnlyList<GoalInfeasibilityDeclaration>? Declarations);

    /// <summary>実行応答（JSON）をパースする。解釈できなければ null。</summary>
    private static ParsedExecutionResponse? TryParseExecutionResponse(string text)
    {
        var dto = MafJson.Parse<ExecutionDto>(text);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Summary)
            || dto.Evidence.Any(item => item is null)
            || dto.InfeasibleGoal?.Any(InvalidDeclaration) == true)
        {
            return null;
        }
        var declarations = dto.InfeasibleGoal?
            .Select(d => new GoalInfeasibilityDeclaration
            {
                Target = d.Target!.Trim(),
                Reason = d.Reason?.Trim() ?? string.Empty,
            })
            .ToList();
        return new ParsedExecutionResponse(
            dto.Succeeded, dto.Summary, dto.Evidence,
            declarations is { Count: > 0 } ? declarations : null);
    }

    private static bool InvalidDeclaration(InfeasibleGoalDto? declaration) =>
        declaration is null || string.IsNullOrWhiteSpace(declaration.Target)
        || string.IsNullOrWhiteSpace(declaration.Reason);

    private sealed class ExecutionDto
    {
        public required bool Succeeded { get; set; }
        public required string Summary { get; set; }
        public required List<string> Evidence { get; set; }
        /// <summary>ゴールの実現可能性の申告（Issue #27、#30 で再定義）。申告が無い通常の実行では null／空。</summary>
        public List<InfeasibleGoalDto>? InfeasibleGoal { get; set; }
    }

    private sealed class InfeasibleGoalDto
    {
        public string? Target { get; set; }
        public string? Reason { get; set; }
    }
}
