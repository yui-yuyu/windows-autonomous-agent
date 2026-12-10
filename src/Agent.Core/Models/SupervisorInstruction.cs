namespace Agent.Core.Models;

/// <summary>
/// 上司役の自由文の指示（窓口チャット等で受け取ったもの）。
/// 決定事項は文脈だけでなく状態ストアへ残すという §13 の原則に基づき、ここへ記録する。
/// プランナーは提案時にこの一覧を参照し、継続セッションへも投入される。
/// </summary>
public sealed class SupervisorInstruction
{
    /// <summary>指示の内容（窓口が要約した文面）。</summary>
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.Now;
    /// <summary>受け取り経路（例: 窓口チャット）。</summary>
    public string Source { get; set; } = string.Empty;
}
