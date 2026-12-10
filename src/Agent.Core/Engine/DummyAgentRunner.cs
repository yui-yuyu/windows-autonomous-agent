using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 骨格用のダミー実装。MAF／Azure 接続前の配線確認に使う。
/// </summary>
public sealed class DummyAgentRunner : IAgentRunner
{
    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        var goalTitle = state.CurrentGoal?.Title ?? "（長期ゴール未設定）";
        IReadOnlyList<ShortTermGoalProposal> proposals = new[]
        {
            new ShortTermGoalProposal(
                Title: $"現状棚卸し: {goalTitle}",
                Rationale: "長期ゴールの現在地を把握し、次の作業の前提を固める",
                ExpectedArtifact: "現状メモ（Markdown）",
                Criteria: new[] { "棚卸しメモが作成されている", "未解決事項が列挙されている" },
                BudgetSteps: 10),
            new ShortTermGoalProposal(
                Title: "対象フォルダの文書抽出と要約レポート作成",
                Rationale: "最初のスキル doc-summary の実地確認",
                ExpectedArtifact: "要約レポート（Markdown）",
                Criteria: new[] { "棚卸し件数 = 要約件数 + スキップ件数" },
                BudgetSteps: 20,
                SkillName: "doc-summary"),
        };
        // ダミーは API を呼ばないためトークン消費は 0
        // 決定的ルール: 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
        // それ以外のサイクルは通常報告として止まらず流れる。
        var nextCycle = state.CycleCount + 1;
        if (nextCycle % 3 == 0 && state.CurrentGoal is not null)
        {
            var currentTitle = state.CurrentGoal.Title;
            return Task.FromResult(new ProposalsResult(
                proposals,
                TokenUsage.Zero,
                LongTermGoalChangeProposal:
                    $"（ダミー提案）サイクル {nextCycle} の現状把握で、対象に月次サマリーの作成を加えると" +
                    "長期ゴールの価値が上がると判断しました。長期ゴールの対象範囲の拡張を提案します。",
                ProposedGoalTitle: $"{currentTitle}＋月次サマリーの作成",
                ProposedGoalDescription: "（ダミー提案による新版の説明）対象範囲に月次サマリーの作成を追加する。"));
        }
        return Task.FromResult(new ProposalsResult(proposals, TokenUsage.Zero));
    }

    public Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, CancellationToken cancellationToken)
    {
        var result = new ExecutionResult(
            Succeeded: true,
            Summary: $"（ダミー実行）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
            Evidence: new[] { "dummy://no-artifact" },
            Usage: TokenUsage.Zero);
        return Task.FromResult(result);
    }

    public Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken)
    {
        var passed = result.Succeeded && goal.Criteria.Count > 0;
        var notes = passed
            ? "（ダミー検証）証拠が提示され、検証基準が固定されていたため合格扱い。"
            : "（ダミー検証）証拠不足または検証基準未設定のため不合格。";
        return Task.FromResult(new VerificationResult(passed, notes, TokenUsage.Zero));
    }
}
