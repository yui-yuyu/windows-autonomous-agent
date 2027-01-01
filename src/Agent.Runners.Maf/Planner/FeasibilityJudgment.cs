using Agent.Core.Engine.Diagnostics;
using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Agent.Runners.Maf.Prompts;
using Agent.Runners.Maf.Shared;

namespace Agent.Runners.Maf.Planner;

internal sealed class FeasibilityJudgment(
    AgentSettings _settings, GoalFramework _framework, ToolSetup? _toolSetup,
    PlannerOneShotFallback fallback)
{
    /// <summary>
    /// ワーカーの実現可能性の申告について、プランナーが判断する
    /// （Issue #27、#30 で再定義）。提案と同じプランナー継続セッションで判断する
    /// （ゴールを立てた文脈と道具の一覧を踏まえられる）。エラーが出たら
    /// 単発で無理に続けず、履歴を保存せずに例外を上へ返す（Issue #53 続き）。
    /// 応答を解釈できない場合だけ単発で再試行し、それでも解釈できなければ
    /// 安全側（申告を退ける）に倒す。
    /// </summary>
    internal async Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        ShortTermGoal goal,
        IReadOnlyList<GoalInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin(AgentCallKind.PlannerFeasibility);
        var skills = SkillLoader.Scan(_settings.ResolvedSkillsRoot);
        var body = $"""
            短期ゴールの実行冒頭に、実行担当から「与えられたツールではゴール自体を
            実現できない」という申告がありました。作業はまだ始まっていません。
            申告を鵜呑みにせず、次のいずれかを判断してください。
            - revise_goal: ゴールが本当に道具で実現できない場合。目的とステップの
              完了条件は緩めず、道具で実現できる期待成果物（と必要なら狙い）へ修正する
            - change_skill: 別のスキル（使えるCLIツール）に替えれば実現できる場合
            - reject: 作業の工夫で実現できる、または申告の根拠が弱い場合。そのまま実行させる
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_settings, _framework)}
            - 短期ゴール: {goal.Title}（狙い: {goal.Rationale}／期待する成果物: {goal.ExpectedArtifact}）
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}
            - 実行担当の申告:
            {string.Join("\n", declarations.Select(d => $"- 「{d.Target}」: {d.Reason}"))}
            - ワーカーに渡る道具（スキルとツール）:
            {ToolCatalogBuilder.BuildWorkerCatalog(skills, _toolSetup)}
            共有ナレッジ（手続きの知恵・共通教訓）に書かれたツールの制約も判断材料にしてください。
            """;
        var operation = new PlannerOperation<ParsedFeasibilityJudgment>(
            AgentCallKind.PlannerFeasibility, AgentCallKind.PlannerFeasibilityOneShot,
            "【依頼種別: ゴールの実現可能性判断】\n" + body,
            PlannerPrompts.FeasibilityInstructions, body,
            text => TryParseFeasibilityJudgment(text, skills, _toolSetup),
            "プランナーの実現可能性判断の応答を解釈できなかったため、この回は単発セッションで再試行します。",
            ex => $"プランナーの実行でエラーのため、実現可能性の判断を止めます: {ex.Message}",
            _ => new ParsedFeasibilityJudgment(
                GoalFeasibilityDecision.Rejected,
                "実現可能性の判断応答を解釈できなかったため、安全側として申告を退けてそのまま実行させます。",
                null, null, null, []));
        var (parsedJudgment, usage) = await fallback.RunAsync(operation, cancellationToken);
        return new GoalFeasibilityJudgment(
            parsedJudgment.Decision, parsedJudgment.Reason, usage,
            parsedJudgment.RevisedExpectedArtifact,
            parsedJudgment.RevisedRationale,
            parsedJudgment.NewSkillName) { ToolIds = parsedJudgment.ToolIds };
    }

    /// <summary>
    /// 実現可能性の判断応答の解釈結果。usage は含まない
    /// （GoalFeasibilityJudgment への組み立ては呼び出し側が行う）。
    /// </summary>
    private sealed record ParsedFeasibilityJudgment(
        GoalFeasibilityDecision Decision,
        string Reason,
        string? RevisedExpectedArtifact,
        string? RevisedRationale,
        string? NewSkillName,
        IReadOnlyList<string> ToolIds);

    /// <summary>実現可能性の判断応答をパースする。解釈できなければ null。</summary>
    private static ParsedFeasibilityJudgment? TryParseFeasibilityJudgment(
        string text, IReadOnlyList<SkillMetadata> skills, ToolSetup? setup)
    {
        var dto = MafJson.Parse<FeasibilityJudgmentDto>(text);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Decision))
        {
            return null;
        }
        var decision = dto.Decision.Trim().ToLowerInvariant() switch
        {
            "revise_goal" or "revisedgoal" or "revise" =>
                GoalFeasibilityDecision.RevisedGoal,
            "change_skill" or "changedskill" or "change" =>
                GoalFeasibilityDecision.ChangedSkill,
            "reject" or "rejected" => GoalFeasibilityDecision.Rejected,
            _ => (GoalFeasibilityDecision?)null,
        };
        if (decision is null)
        {
            return null;
        }
        var skillName = string.IsNullOrWhiteSpace(dto.NewSkillName) ? null : dto.NewSkillName.Trim();
        var ids = PlannerValidation.ValidateToolIds(decision == GoalFeasibilityDecision.ChangedSkill ? skillName : null,
            dto.ToolIds, skills, setup);
        if (ids is null)
        {
            return null;
        }
        return new ParsedFeasibilityJudgment(
            decision.Value,
            string.IsNullOrWhiteSpace(dto.Reason) ? "（理由の記載なし）" : dto.Reason.Trim(),
            string.IsNullOrWhiteSpace(dto.RevisedExpectedArtifact)
                ? null : dto.RevisedExpectedArtifact.Trim(),
            string.IsNullOrWhiteSpace(dto.RevisedRationale)
                ? null : dto.RevisedRationale.Trim(),
            skillName, ids);
    }

    private sealed class FeasibilityJudgmentDto
    {
        public string Decision { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string? RevisedExpectedArtifact { get; set; }
        public string? RevisedRationale { get; set; }
        public string? NewSkillName { get; set; }
        public List<string> ToolIds { get; set; } = [];
    }
}
