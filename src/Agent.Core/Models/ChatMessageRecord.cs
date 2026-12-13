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

    /// <summary>
    /// 会話の入口 Id（Issue #33）。入口・相手ごとに会話を分け、文脈を混ぜない。
    /// 旧 state.json の履歴では null で、画面チャットの会話として扱う。
    /// </summary>
    public string? ChannelId { get; set; }

    /// <summary>会話相手の Id（入口内での識別子）。旧 state.json では null。</summary>
    public string? ParticipantId { get; set; }

    /// <summary>この発話が属する会話の出所（未記録分は画面チャット）。</summary>
    public ConversationOrigin Origin => new()
    {
        ChannelId = ChannelId ?? ConversationChannels.ScreenChannelId,
        ParticipantId = ParticipantId ?? ConversationChannels.SupervisorParticipantId,
    };
}
