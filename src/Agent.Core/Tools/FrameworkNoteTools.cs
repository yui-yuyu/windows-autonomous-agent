using System.ComponentModel;
using Agent.Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// 枠組みメモの追記を MAF のツール関数として公開するホスト（Issue #44）。
/// 対象の枠組みと書き手の役割を固定して持ち、追記は枠組みの状態へ直接残る
/// （状態の保存はサイクル完了時など既存の保存タイミングで行われる）。
/// 記録目的の作業ログ・中間メモをファイル量産せずここへ寄せるための口で、
/// 成果物ファイルの代わりではない。検証者には渡さない。
/// ワーカー用に StepRecorder を渡すと、呼び出しがステップトレースにも残る。
/// </summary>
public sealed class FrameworkNoteToolFunctions
{
    private readonly GoalFramework _framework;
    private readonly string _author;
    private readonly StepRecorder? _recorder;

    public FrameworkNoteToolFunctions(
        GoalFramework framework, string author, StepRecorder? recorder = null)
    {
        _framework = framework ?? throw new ArgumentNullException(nameof(framework));
        _author = author;
        _recorder = recorder;
    }

    [Description("枠組みメモへ記録を1件追記する。棚卸し結果、判断の経緯、次に効く気付きなど、後続の作業やプランナーの判断で参照する記録は、作業ログファイルを作らずここへ短く残すこと。成果物そのものはファイルに書き出すこと（メモは成果物の代わりではない）。記録が不要な単純な作業では書かなくてよい。")]
    public string AppendFrameworkNote(
        [Description("メモ本文（短く具体的に。数行まで）")] string content)
    {
        string Core()
        {
            var note = FrameworkNotes.Append(_framework, _author, content);
            return note is null
                ? "メモ本文が空のため記録しませんでした。"
                : $"枠組みメモに記録しました（現在 {_framework.Notes.Count} 件）。";
        }
        return _recorder is null
            ? Core()
            : _recorder.Record("framework_note_append",
                StepRecorder.Summarize($"content: {content}"),
                Core, result => result);
    }
}

/// <summary>枠組みメモツールを組み立てる（ワーカー・プランナー用）。</summary>
public static class FrameworkNoteToolBuilder
{
    /// <summary>
    /// framework_note_append を組み立てる。author は書き手の役割ラベル
    /// （「ワーカー」「プランナー」）で、メモに記録される。
    /// </summary>
    public static IList<AITool> Build(
        GoalFramework framework, string author, StepRecorder? recorder = null)
    {
        var host = new FrameworkNoteToolFunctions(framework, author, recorder);
        var method = host.GetType().GetMethod(
                         nameof(FrameworkNoteToolFunctions.AppendFrameworkNote))
                     ?? throw new InvalidOperationException(
                         "メソッド AppendFrameworkNote が見つかりません。");
        return new List<AITool>
        {
            AIFunctionFactory.Create(method, host, new AIFunctionFactoryOptions
            {
                Name = "framework_note_append",
                Description = "枠組みメモへ記録を1件追記する（作業ログ・中間メモの置き場所。成果物はファイルへ）。",
            }),
        };
    }
}
