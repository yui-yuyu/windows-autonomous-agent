namespace Agent.Core.Models;

/// <summary>窓口チャットの発話者。</summary>
public enum ChatRole
{
    /// <summary>上司役（Namiki）。</summary>
    Supervisor,
    /// <summary>窓口エージェント。</summary>
    Front,
}

/// <summary>
/// 窓口チャットの会話履歴1件。アプリ再起動後も画面に残るよう状態ストアへ保存する。
/// 保持件数には上限を設ける（FrontDeskService.MaxChatHistoryMessages）。
/// 会話の正本はここ（状態ストア）であり、窓口セッションの文脈は作業用の記憶にすぎない
/// （§13 の原則: 決定を文脈だけに置かない）。
/// </summary>
public sealed class ChatMessageRecord
{
    public ChatRole Role { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTimeOffset SentAt { get; set; } = DateTimeOffset.Now;
}
