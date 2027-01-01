using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Verifier;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Verifier;

/// <summary>検証者（方向確認専任）の MAF 実装。</summary>
internal sealed class VerifierRunner : IVerifierRunner
{
    private readonly AgentSettings _settings;
    private readonly KnowledgeDistributor _distributor;
    private readonly MafOneShotRunner _oneShot;

    internal VerifierRunner(AgentSettings settings, KnowledgeDistributor distributor, MafOneShotRunner oneShot)
    {
        _settings = settings;
        _distributor = distributor;
        _oneShot = oneShot;
    }

    /// <summary>
    /// 検証者による方向確認（Issue #30）。実行とは独立のセッションで、目的・
    /// 長期ゴール・現在のステップ・短期ゴール・作業概要・成果物の所在と
    /// ステップトレースの要約だけから、作業が目的・範囲から外れていないかを
    /// 粗い2値で判定する。成果物の品質・細部の合否は判定しない。
    /// ワーカーの自己評価・推論過程は渡さない（作業概要は「実行担当の申告」と
    /// 明示し、根拠は成果物の所在とトレースに求めさせる）。
    /// 判定応答を解釈できない場合は、安全側として軌道上として記録に残す
    /// （方向確認の失敗で作業を止めないため。記録にはその旨を明記する）。
    /// </summary>
    public async Task<DirectionCheckResult> CheckDirectionAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.VerifierDirectionCheck);
        var step = goal.RoadmapStepId is not null
            ? framework.Roadmap?.Steps.FirstOrDefault(st => st.Id == goal.RoadmapStepId)
            : null;
        var traceSummary = result.Steps is { Count: > 0 } steps
            ? string.Join(" → ", steps
                .Where(st => !st.ToolName.StartsWith("（", StringComparison.Ordinal))
                .Select(st => st.ToolName))
            : "（ステップトレースなし）";
        var prompt = $"""
            次の作業が、目的・長期ゴール・現在のステップ・短期ゴールの範囲から
            外れていないか、方向だけを確認してください。成果物の品質や細部の
            合否は判定しないでください。
            - 長期ゴール: 『{framework.Goal.Title}』（v{framework.Goal.Version}）
            - 長期ゴールの説明: {framework.Goal.Description}
            {MafPromptSections.PurposeSection(_settings, framework)}
            - 現在のロードマップステップ: {(step is null ? "（なし）" : $"ステップ{step.Order}『{step.Title}』（完了条件: {string.Join(" / ", step.CompletionCriteria)}）")}
            - 短期ゴール: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 作業概要（実行担当の申告。自己評価として鵜呑みにしないこと）: {result.Summary}
            - 成果物の所在・証拠:
            {(result.Evidence.Count == 0 ? "（提示なし）" : string.Join("\n", result.Evidence.Select(e => $"- {e}")))}
            - ステップトレースの要約（使ったツールの並び）: {traceSummary}
            """;
        // 検証者へ渡る共有ナレッジは環境系のみ（タグで絞られる）。
        // 作業者の自己評価・推論過程はナレッジ経由でも渡らない。
        var (text, usage) = await _oneShot.RunOnceAsync(
            AgentCallKind.VerifierDirectionCheck, VerifierPrompts.DirectionCheckInstructions,
            KnowledgeDistributor.WithKnowledge(prompt, _distributor.KnowledgeSectionFor(KnowledgeRole.Verifier)),
            cancellationToken, _settings.ResolvedReasoningEffortVerify);
        var dto = MafJson.Parse<DirectionCheckDto>(text);
        if (dto is null)
        {
            // 判定不能は作業を止めず、安全側として軌道上として記録に残す
            var evidence = $"方向確認の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}";
            return new DirectionCheckResult(
                OnTrack: true,
                Severity: DriftSeverity.None,
                DriftReason: string.Empty,
                Evidence: evidence,
                Notes: "方向確認: 判定を解釈できなかったため、安全側として軌道上として記録しました。" +
                       $"（{evidence}）",
                Usage: usage);
        }
        var severity = ParseDriftSeverity(dto.Severity);
        // onTrack の明示が無ければ重大度から決める。重大度が付いていれば逸脱として扱い、
        // 逸脱と判定しながら重大度が無い場合は軽微に倒す（確認待ちにはしない）
        var onTrack = (dto.OnTrack ?? severity == DriftSeverity.None)
                      && severity == DriftSeverity.None;
        if (!onTrack && severity == DriftSeverity.None)
        {
            severity = DriftSeverity.Minor;
        }
        var driftReason = onTrack ? string.Empty : dto.DriftReason?.Trim() ?? string.Empty;
        var evidenceText = dto.Evidence?.Trim() ?? string.Empty;
        return new DirectionCheckResult(
            onTrack, severity, driftReason, evidenceText,
            DirectionText.ComposeNotes(onTrack, severity, driftReason, evidenceText),
            usage);
    }

    /// <summary>逸脱の重大度トークンを解釈する。想定外の表記は None（軌道上）に倒す。</summary>
    private static DriftSeverity ParseDriftSeverity(string? severity) =>
        (severity ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "minor" or "軽微" or "軽微な逸脱" => DriftSeverity.Minor,
            "major" or "重大" or "重大な逸脱" => DriftSeverity.Major,
            _ => DriftSeverity.None,
        };

    /// <summary>方向確認の応答（Issue #30）。</summary>
    private sealed class DirectionCheckDto
    {
        public bool? OnTrack { get; set; }
        public string? Severity { get; set; }
        public string? DriftReason { get; set; }
        public string? Evidence { get; set; }
    }
}
