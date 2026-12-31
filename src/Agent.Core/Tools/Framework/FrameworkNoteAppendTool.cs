using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Tools;

[Tool("framework_note_append",
    "枠組みメモへ記録を1件追記する（作業ログ・中間メモの置き場所。成果物はファイルへ）。",
    KnowledgeRole.Worker, KnowledgeRole.Planner,
    CatalogSummary = "記録を枠組みの状態へ直接残す。作業ログ・中間メモはファイルではなくこちらへ書く",
    DefaultRoles = [KnowledgeRole.Worker, KnowledgeRole.Planner])]
internal sealed class FrameworkNoteAppendTool(
    GoalFramework framework, string author, StepRecorder? recorder = null)
{
    [Description("枠組みメモへ記録を1件追記する。棚卸し結果、判断の経緯、次に効く気付きなど、後続の作業やプランナーの判断で参照する記録は、作業ログファイルを作らずここへ短く残すこと。成果物そのものはファイルに書き出すこと（メモは成果物の代わりではない）。記録が不要な単純な作業では書かなくてよい。")]
    public string AppendFrameworkNote(
        [Description("メモ本文（短く具体的に。数行まで）")] string content)
    {
        string Core()
        {
            var note = FrameworkNotes.Append(framework, author, content);
            return note is null
                ? "メモ本文が空のため記録しませんでした。"
                : $"枠組みメモに記録しました（現在 {framework.Notes.Count} 件）。";
        }
        return recorder is null
            ? Core()
            : recorder.Record("framework_note_append",
                StepRecorder.Summarize($"content: {content}"),
                Core, result => result);
    }
}
