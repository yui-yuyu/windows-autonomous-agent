namespace Agent.Core.Models;

/// <summary>
/// 枠組みメモ1件（Issue #44）。ワーカー／プランナーが作業中の記録
/// （棚卸し結果、判断の経緯、次に効く気付きなど）を、作業ログファイルではなく
/// 枠組みの状態へ直接残すための時系列メモ。プランナーの文脈（直近分）と
/// 窓口の報告要約、画面のゴールツリー／報告詳細で参照される。
/// 成果物ファイルの代わりではなく、記録目的の中間メモの置き場所である。
/// 検証者には渡さない（方向確認の独立性のため）。
/// </summary>
public sealed class FrameworkNote
{
    /// <summary>記録日時。</summary>
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>書いた役割（「ワーカー」「プランナー」等）。</summary>
    public string Author { get; set; } = string.Empty;

    /// <summary>メモ本文（短く具体的に。上限を超えた分は切り詰めて保存される）。</summary>
    public string Text { get; set; } = string.Empty;
}

/// <summary>枠組みメモの上限と表示・文脈用の整形（Issue #44）。</summary>
public static class FrameworkNotes
{
    /// <summary>枠組みごとに保持するメモの上限件数（超えたら古いものから落とす）。</summary>
    public const int MaxNotes = 200;

    /// <summary>メモ1件の本文の上限文字数（超えたら切り詰める）。</summary>
    public const int MaxNoteChars = 2000;

    /// <summary>
    /// メモを枠組みへ追記し、保存されたメモを返す。空の本文は記録せず null。
    /// 件数上限を超えたら古いものから落とし、本文は上限で切り詰める。
    /// </summary>
    public static FrameworkNote? Append(GoalFramework framework, string author, string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }
        if (trimmed.Length > MaxNoteChars)
        {
            trimmed = trimmed[..MaxNoteChars] + "…（長いため切り詰めました）";
        }
        var note = new FrameworkNote
        {
            RecordedAt = DateTimeOffset.Now,
            Author = author,
            Text = trimmed,
        };
        framework.Notes.Add(note);
        while (framework.Notes.Count > MaxNotes)
        {
            framework.Notes.RemoveAt(0);
        }
        framework.UpdatedAt = DateTimeOffset.Now;
        return note;
    }

    /// <summary>メモ1件の1行表示（時刻・書き手・本文）。</summary>
    public static string FormatLine(FrameworkNote note) =>
        $"[{note.RecordedAt:MM/dd HH:mm} {note.Author}] {note.Text}";

    /// <summary>
    /// 直近メモの行一覧（古い順）。文脈・報告要約へ含める分だけを取る。
    /// メモが無ければ空リスト。
    /// </summary>
    public static List<string> RecentLines(GoalFramework framework, int count) =>
        framework.Notes.TakeLast(count).Select(FormatLine).ToList();
}
