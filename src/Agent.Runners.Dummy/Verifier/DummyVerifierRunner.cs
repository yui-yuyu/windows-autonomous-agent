using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Engine.Runners.Verifier;
using Agent.Core.Engine.Runners.Worker;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Runners.Dummy.Shared;

namespace Agent.Runners.Dummy.Verifier;

/// <summary>検証者（方向確認）のダミー実装。</summary>
internal sealed class DummyVerifierRunner : IVerifierRunner
{
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyCallMeasurement _measurement;

    internal DummyVerifierRunner(KnowledgeDistributor distributor, DummyCallMeasurement measurement)
    {
        _distributor = distributor;
        _measurement = measurement;
    }

    /// <summary>
    /// 方向確認のダミー実装（決定的。Issue #30）。短期ゴールのタイトル／期待成果物に
    /// 「（重大な逸脱）」があれば重大な逸脱、「（逸脱）」があれば軽微な逸脱として
    /// 再現し、それ以外は軌道上とする。品質や細部の合否は判定しない。
    /// </summary>
    public Task<DirectionCheckResult> CheckDirectionAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken)
    {
        // 検証者へ渡るのは環境系のみ（タグで絞られる）
        _measurement.Measure(AgentCallKind.VerifierDirectionCheck, framework,
            _distributor.KnowledgeSectionFor(KnowledgeRole.Verifier).Length,
            result.Summary.Length);
        var markerText = goal.Title + "／" + goal.ExpectedArtifact;
        if (markerText.Contains("（重大な逸脱）"))
        {
            var reason = "（ダミー方向確認）作業が目的と無関係な方向へ進んでいます。";
            var evidence = "（ダミー方向確認）作業概要と成果物の所在が短期ゴールの狙いと一致しません。";
            return Task.FromResult(new DirectionCheckResult(
                OnTrack: false,
                Severity: DriftSeverity.Major,
                DriftReason: reason,
                Evidence: evidence,
                Notes: DirectionText.ComposeNotes(false, DriftSeverity.Major, reason, evidence),
                Usage: TokenUsage.Zero));
        }
        if (markerText.Contains("（逸脱）"))
        {
            var reason = "（ダミー方向確認）作業の一部が現在のステップの範囲から外れています。";
            var evidence = "（ダミー方向確認）成果物の所在の一部が短期ゴールの狙いとずれています。";
            return Task.FromResult(new DirectionCheckResult(
                OnTrack: false,
                Severity: DriftSeverity.Minor,
                DriftReason: reason,
                Evidence: evidence,
                Notes: DirectionText.ComposeNotes(false, DriftSeverity.Minor, reason, evidence),
                Usage: TokenUsage.Zero));
        }
        var onTrackEvidence = "（ダミー方向確認）作業概要と証拠が目的・短期ゴールの狙いに沿っています（成果物ファイルの有無は根拠にしません）。";
        return Task.FromResult(new DirectionCheckResult(
            OnTrack: true,
            Severity: DriftSeverity.None,
            DriftReason: string.Empty,
            Evidence: onTrackEvidence,
            Notes: DirectionText.ComposeNotes(true, DriftSeverity.None, string.Empty, onTrackEvidence),
            Usage: TokenUsage.Zero));
    }
}
