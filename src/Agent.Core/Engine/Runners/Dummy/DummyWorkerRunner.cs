using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ワーカーのダミー実装（決定的な再現ルールは DummyAgentRunner 参照）。
/// 本物と同じく枠組みごとのインスタンスで、生成時に GoalFramework 実体が固定される。
/// 文脈の継続状態は所有者である組み立て側（レジストリ）が作った
/// DummyWorkerSession が保存済みの状態として持ち、実行ごとに
/// 読み込み→実行→保存の形で回す（Issue #53 続き）。
/// </summary>
internal sealed class DummyWorkerRunner : IWorkerRunner
{
    private readonly IAgentCallObserver _observer;
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyCallMeasurement _measurement;
    private readonly GoalFramework _framework;
    private readonly DummyWorkerSession _session;

    public string FrameworkId => _framework.Id;

    internal DummyWorkerRunner(
        IAgentCallObserver observer, KnowledgeDistributor distributor,
        DummyCallMeasurement measurement, GoalFramework framework,
        DummyWorkerSession session)
    {
        _observer = observer;
        _distributor = distributor;
        _measurement = measurement;
        _framework = framework;
        _session = session;
    }

    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken) =>
        await _session.RunSerializedAsync(async () =>
        {
            // 中止時は保存しないため、最後に保存できた継続状態が残る
            cancellationToken.ThrowIfCancellationRequested();
            return await ExecuteCoreAsync(goal, feasibilityDirective);
        }, cancellationToken);

    private Task<ExecutionResult> ExecuteCoreAsync(
        ShortTermGoal goal, string? feasibilityDirective)
    {
        var (kind, contextLabel) = _session.LoadContext(goal);
        _measurement.Measure(kind, _framework,
            _distributor.KnowledgeSectionFor(KnowledgeRole.Worker,
                _session.Distribution, _framework.Goal.Version).Length,
            goal.Title.Length + goal.ExpectedArtifact.Length);
        // ゴールの実現可能性の申告の決定的再現（Issue #27、#30 で再定義）:
        // 実行冒頭に、タイトル／期待成果物へマーカー付きのゴールがあれば作業を
        // 始めず申告だけを返す。却下の指示が付いた再実行では「（申告を退ける）」の
        // 申告は繰り返さない（判断に従って実行する）。「（往復上限）」は指示が
        // 付いても申告し続け、往復上限の再現にする。
        var markerText = goal.Title + "／" + goal.ExpectedArtifact;
        var declares = markerText.Contains("（往復上限）")
                       || feasibilityDirective is null
                       && (markerText.Contains("（ツールで実現不可能）")
                           || markerText.Contains("（申告を退ける）"));
        if (declares)
        {
            var declarations = new List<CriteriaInfeasibilityDeclaration>
            {
                new()
                {
                    Criterion = goal.ExpectedArtifact,
                    Reason = "（ダミー申告）与えられたツールではこのゴールを実現できません。",
                },
            };
            _session.SaveContext(goal);
            return Task.FromResult(new ExecutionResult(
                Succeeded: false,
                Summary: "（ダミー実行）ゴールの実現可能性を申告しました（作業は未開始）。",
                Evidence: Array.Empty<string>(),
                Usage: TokenUsage.Zero,
                Steps: Array.Empty<AttemptStep>(),
                GoalInfeasibility: declarations));
        }
        // 記録は作業ログファイルではなく枠組みメモへ残す（Issue #44。
        // 本物のワーカーが framework_note_append を呼ぶ経路の決定的な再現）
        var noteTool = new FrameworkNoteToolFunctions(_framework, "ワーカー");
        var noteResult = noteTool.AppendFrameworkNote(
            $"（ダミーメモ）短期ゴール『{goal.Title}』の棚卸し: a.xlsx / b.pdf / c.docx の3件を確認。");
        var result = new ExecutionResult(
            Succeeded: true,
            Summary: $"（ダミー実行／{contextLabel}）短期ゴール『{goal.Title}』を実行した体で完了扱いにしました。",
            Evidence: new[] { "dummy://inventory-memo" },
            Usage: TokenUsage.Zero,
            Steps: DummySteps(
                ("file_list", "dir=., pattern=*", "3 件: a.xlsx / b.pdf / c.docx"),
                ("framework_note_append", "content: （ダミーメモ）棚卸し結果",
                    noteResult)));
        foreach (var step in result.Steps!)
        {
            _observer.OnStepRecorded(step);
        }
        _session.SaveContext(goal);
        // ダミーは API を呼ばない（使用量 0）。ライブ更新の配線確認のため完了通知だけ出す
        try
        {
            _observer.OnApiCallCompleted(TokenUsage.Zero);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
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
}
