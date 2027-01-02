using Agent.Core.Models;
using static Agent.App.ReportPresentation;

namespace Agent.Tests;

public class ReportPresentationTests
{
    [Fact]
    public void ResponseAndCacheFormattingReflectCurrentFramework()
    {
        var report = new CycleReport
        {
            CycleNumber = 7, ShortTermGoalTitle = "調査", CompletedSummary = "集計",
            ScheduleRunNumber = 2, EscalationReason = "再確認",
            InputTokens = 12, OutputTokens = 3, TotalTokens = 15,
            SupervisorResponses = [new()
            {
                Kind = SupervisorResponseKind.Redirect, Note = "再調査",
                RespondedAt = new DateTimeOffset(2026, 5, 1, 9, 2, 0, TimeSpan.Zero),
            }],
        };
        var framework = new GoalFramework { PendingAttentionCycleNumber = 7 };
        Assert.Equal("#7 【確認待ち】【定時実行 第2回】 調査 - 集計（トークン 入力 12 / 出力 3 / 合計 15）",
            FormatReportLine(report, framework));
        var detail = FormatReportDetail(report, framework);
        Assert.Contains("入力 12（読 0／書 0） / 出力 3 / 合計 15", detail);
        Assert.Contains("- 方向修正（2026/05/01 09:02、上司役）: 再調査", detail);

        framework.PendingAttentionCycleNumber = null;
        report.CacheWriteTokens = 4;
        Assert.Equal("#7 【対応済み】【定時実行 第2回】 調査 - 集計（トークン 入力 12（読 0／書 4） / 出力 3 / 合計 15）",
            FormatReportLine(report, framework));
    }

    [Fact]
    public void DetailAndLiveNodesAgreeWithCompletedTree()
    {
        var check = new DirectionCheckRecord { Severity = DriftSeverity.Major, DriftReason = "対象外" };
        var phase = new PhaseRecord
        {
            Name = "実行", Role = "ワーカー", Kind = CyclePhaseKind.Executing,
            DurationMilliseconds = 62000, AttemptNumber = 1, InputTokens = 9,
            OutputTokens = 4, TotalTokens = 13, CachedReadTokens = 5,
        };
        var step = new AttemptStep
        {
            Sequence = 1, ToolName = "read", Succeeded = true, ArgumentsSummary = "a", ResultSummary = "ok",
        };
        var report = new CycleReport
        {
            DirectionCheck = check, Phases = [phase],
            Attempts = [new() { AttemptNumber = 1, DirectionCheck = check, Steps = [step] }],
        };
        var detail = FormatReportDetail(report, null);
        var root = BuildReportNode(report, null);
        var execution = Assert.Single(root.Children);
        var attempt = Assert.Single(execution.Children);
        var action = Assert.Single(attempt.Children);
        Assert.Contains(" / 方向確認: 重大な逸脱", detail);
        Assert.Contains("／方向確認: 重大な逸脱", root.Header);
        Assert.Equal("試行 1（方向確認: 重大な逸脱／ステップ 1 件）", attempt.Header);
        foreach (var text in new[] { detail, root.Detail, attempt.Detail })
            Assert.Contains("  逸脱の理由: 対象外", text);
        Assert.Contains("- 試行1 実行（ワーカー）1分2秒 入力 9（読 5／書 0） / 出力 4 / 合計 13", detail);
        Assert.Equal("フェーズ: 実行（ワーカー／1分2秒／入力 9 / 出力 4）", execution.Header);
        Assert.Contains("トークン: 入力 9（読 5／書 0） / 出力 4 / 合計 13", execution.Detail);
        Assert.Contains("- 1. read（成功）a → ok", detail);
        Assert.Equal("1. read（成功）a", action.Header);
        Assert.Equal(BuildPhaseNode(phase).Detail, execution.Detail);
        Assert.Equal(BuildStepNode(step).Detail, action.Detail);
    }

    [Fact]
    public void AttemptWithoutExecutionPhaseAppearsDirectlyUnderReport()
    {
        var report = new CycleReport { CycleNumber = 1, Attempts = [new() { AttemptNumber = 2 }] };
        Assert.Equal("#1 【報告】  - ", FormatReportLine(report, null));
        var attempt = Assert.Single(BuildReportNode(report, null).Children);
        Assert.Equal("試行 2（方向確認なし／ステップ 0 件）", attempt.Header);
    }
}
