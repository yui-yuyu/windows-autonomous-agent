using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 骨格用のダミー実装。MAF／Azure 接続前の配線確認に使う。
/// 決定的な再現ルール:
/// - 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
/// - 最初のサイクルの短期ゴールは「検証フィードバックループ」の再現用に、初回の検証で
///   証跡不足を指摘して不合格になり、指摘を受けて再実行すると合格する。
/// </summary>
public sealed class DummyAgentRunner : IAgentRunner
{
    private int _proposeCallCount;
    private string? _feedbackDemoGoalTitle;
    private bool _feedbackDemoArmed;
    private readonly Dictionary<string, int> _executionCounts = new();

    public Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        _proposeCallCount++;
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
        if (_proposeCallCount == 1)
        {
            // 検証フィードバックループの再現対象は、最初のサイクルで選ばれる短期ゴール。
            // 同じタイトルのゴールが次サイクル以降も提案されるため、再現は初回の一度きりにする。
            _feedbackDemoGoalTitle = proposals[0].Title;
            _feedbackDemoArmed = true;
        }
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
        ShortTermGoal goal, string? verificationFeedback, CancellationToken cancellationToken)
    {
        _executionCounts[goal.Id] = _executionCounts.GetValueOrDefault(goal.Id) + 1;
        if (verificationFeedback is not null)
        {
            // 指摘を受けての再実行: 証跡を補って改善した体にする
            var improved = new ExecutionResult(
                Succeeded: true,
                Summary: $"（ダミー実行・改善版）検証の指摘を踏まえて『{goal.Title}』を改善し、証跡を補って再実行しました。",
                Evidence: new[] { "dummy://no-artifact", "dummy://inventory-memo", "dummy://open-issues-list" },
                Usage: TokenUsage.Zero,
                Steps: DummySteps(
                    ("file_read", "path=inventory-memo.md", "（ダミー）既存の棚卸しメモを読みました"),
                    ("file_write", "path=inventory-memo.md, content（128 文字）: （ダミー）不足していた証拠を追記",
                        "書き込みました: inventory-memo.md（128 文字）")));
            return Task.FromResult(improved);
        }
        var result = new ExecutionResult(
            Succeeded: true,
            Summary: $"（ダミー実行）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
            Evidence: new[] { "dummy://no-artifact" },
            Usage: TokenUsage.Zero,
            Steps: DummySteps(
                ("file_list", "dir=., pattern=*", "3 件: a.xlsx / b.pdf / c.docx"),
                ("file_write", "path=inventory-memo.md, content（96 文字）: （ダミー）棚卸しメモ",
                    "書き込みました: inventory-memo.md（96 文字）")));
        return Task.FromResult(result);
    }

    /// <summary>ツリー表示を Azure 無しで試せるよう、決まったダミーステップを組み立てる。</summary>
    private static IReadOnlyList<AttemptStep> DummySteps(
        params (string Tool, string Args, string Result)[] items)
    {
        var startedAt = DateTimeOffset.Now;
        return items.Select((item, index) => new AttemptStep
        {
            Sequence = index + 1,
            ToolName = item.Tool,
            ArgumentsSummary = item.Args,
            ResultSummary = item.Result,
            Succeeded = true,
            StartedAt = startedAt.AddSeconds(index),
            DurationMilliseconds = 12 + index * 7,
        }).ToList();
    }

    public Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken)
    {
        // 検証フィードバックループの決定的再現: 再現対象ゴールは初回実行の証拠だけでは
        // 「棚卸しメモが作成されている」を確認できないとして落とし、再実行後は合格にする。
        if (_feedbackDemoArmed
            && goal.Title == _feedbackDemoGoalTitle
            && _executionCounts.GetValueOrDefault(goal.Id) <= 1)
        {
            _feedbackDemoArmed = false;
            return Task.FromResult(new VerificationResult(
                Passed: false,
                Notes: "（ダミー検証）基準「棚卸しメモが作成されている」について、証拠が成果物参照のみで" +
                       "メモ自体を確認できないため不合格。メモのパスと内容の抜粋を証拠に加えてください。",
                Usage: TokenUsage.Zero));
        }
        var passed = result.Succeeded && goal.Criteria.Count > 0;
        var notes = passed
            ? "（ダミー検証）証拠が提示され、検証基準が固定されていたため合格扱い。"
            : "（ダミー検証）証拠不足または検証基準未設定のため不合格。";
        return Task.FromResult(new VerificationResult(passed, notes, TokenUsage.Zero));
    }

    public Task<EscalationSummaryResult> SummarizeEscalationAsync(
        ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts, CancellationToken cancellationToken)
    {
        var result = new EscalationSummaryResult(
            RemainingIssues:
                $"（ダミー）{attempts.Count} 回の試行でも、検証基準の一部が証拠から確認できていません。",
            Recommendation:
                "（ダミー推奨案）不足している証拠を成果物へ追加する方針で承認し、次サイクルで補完させることを推奨します。",
            Usage: TokenUsage.Zero);
        return Task.FromResult(result);
    }
}
