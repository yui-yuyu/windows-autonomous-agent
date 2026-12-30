using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Runners.Dummy;

/// <summary>
/// ワーカーのダミー実装（決定的な再現ルールは DummyAgentRunner 参照）。
/// 本物と同じく枠組みごとのインスタンスで、生成時に frameworkId が固定される。
/// </summary>
internal sealed class DummyWorkerRunner : IWorkerRunner
{
    private readonly DummyAgentRuntime _runtime;

    public string FrameworkId { get; }

    internal DummyWorkerRunner(DummyAgentRuntime runtime, string frameworkId)
    {
        _runtime = runtime;
        FrameworkId = frameworkId;
    }

    // ワーカー文脈の継続状態（Issue #29 の配線確認用）
    private bool _hasWorkerContext;
    private int _workerContextGoalVersion;
    private string? _workerContextGoalId;

    /// <summary>
    /// ワーカー文脈の継続状態を判定して記録し、表示用ラベルを返す（Issue #29）。
    /// 長期ゴールの版が前回と合えば文脈引き継ぎ、合わなければ新規。
    /// </summary>
    private string TrackWorkerContext(GoalFramework framework, ShortTermGoal goal)
    {
        var label = _hasWorkerContext
                    && _workerContextGoalVersion == framework.Goal.Version
            ? _workerContextGoalId == goal.Id
                ? "同一ゴールの文脈継続"
                : "前ゴールから文脈引き継ぎ"
            : "新規文脈";
        _hasWorkerContext = true;
        _workerContextGoalVersion = framework.Goal.Version;
        _workerContextGoalId = goal.Id;
        return label;
    }

    private void ResetWorkerContext()
    {
        _hasWorkerContext = false;
        _workerContextGoalVersion = 0;
        _workerContextGoalId = null;
    }

    public Task DiscardSessionAsync(CancellationToken cancellationToken = default)
    {
        ResetWorkerContext();
        return Task.CompletedTask;
    }

    public Task InvalidateSessionAsync(CancellationToken cancellationToken = default)
    {
        // 中止時はメモリ上の文脈だけ落とす扱い（ダミーでは次回を新規文脈にする）
        ResetWorkerContext();
        return Task.CompletedTask;
    }

    public Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        if (framework.Id != FrameworkId)
        {
            throw new ArgumentException(
                $"枠組み {FrameworkId} のワーカーに別枠組み {framework.Id} の仕事が渡されました。",
                nameof(framework));
        }
        _runtime.Measure("ワーカー", "実行", framework,
            _runtime.DistributeKnowledge(KnowledgeRole.Worker),
            goal.Title.Length + goal.ExpectedArtifact.Length);
        var contextLabel = TrackWorkerContext(framework, goal);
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
        var noteTool = new FrameworkNoteToolFunctions(framework, "ワーカー");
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
            _runtime.RaiseStepRecorded(step);
        }
        // ダミーは API を呼ばない（使用量 0）。ライブ更新の配線確認のため完了通知だけ出す
        try
        {
            _runtime.RaiseApiCallCompleted(TokenUsage.Zero);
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
