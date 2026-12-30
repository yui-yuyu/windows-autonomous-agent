using Agent.Core.Models;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>入口アダプタが拾った新着メッセージ1件（Issue #33）。</summary>
/// <param name="ParticipantId">発信者・会話相手の Id（入口内での識別子）。</param>
/// <param name="Text">本文。</param>
/// <param name="ExternalId">
/// 入口側のメッセージ Id（Issue #41）。ポーリングで同じ新着を再取得しても
/// 受信箱の重複防止キーとして効くため、外部アダプタは可能な限り渡す。
/// </param>
public sealed record InboundConversationMessage(
    string ParticipantId, string Text, string? ExternalId = null);

/// <summary>
/// 会話の入口アダプタ（Issue #33）。会話層と外部インタフェースの境界で、
/// アダプタの仕事は3つだけに絞る: 新着を拾う、会話層へ渡す、返答を投稿する。
/// 画面チャットはその1実装（デバッグ・観測用）で、社内チャットCLIやメールは
/// 段階3でこの抽象の実装として足す。作業層（枠組み・プランナー・ワーカー）は
/// 入口の違いを知らず、会話層からは枠組みツール経由でしか触らない。
/// </summary>
public interface IConversationAdapter
{
    /// <summary>入口 Id（ConversationChannelConfig.Id と対応する）。</summary>
    string ChannelId { get; }

    /// <summary>
    /// 新着メッセージを拾う。画面チャットのようにプッシュ型の入口は
    /// 空を返してよい（入力は会話層が受信箱へ入れる）。
    /// 定期ポーリング型（CLIアダプタ）はここで外部を読みに行く。
    /// </summary>
    Task<IReadOnlyList<InboundConversationMessage>> PollAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 会話相手へ文を投稿する。窓口の返答と、完了・確認待ち・エラー時の
    /// 報告配達の両方に使う。配達方法の違い（画面表示／CLI投稿／メール送信）は
    /// アダプタが吸収する。送信箱の再送は at-least-once のため、外部アダプタは
    /// dedupKey が同じ投稿を二重に送らないよう使える（Issue #41）。
    /// </summary>
    Task PostAsync(
        string participantId, string text,
        CancellationToken cancellationToken = default,
        string? dedupKey = null);
}

/// <summary>
/// 1回の会話ターンが属する文脈（Issue #33）。入口・相手と、その入口で
/// 使えるツールの絞り込みを運ぶ。ランナーはこれでセッションを分け、
/// 渡すツールを絞る。人格と共有ナレッジは入口によらず共通。
/// </summary>
public sealed record ConversationContext(
    ConversationOrigin Origin,
    ConversationChannelConfig Channel)
{
    /// <summary>セッションと会話履歴を分けるキー（入口＋相手）。</summary>
    public string ConversationKey => Origin.ConversationKey;

    /// <summary>画面チャット（上司役）の文脈。</summary>
    public static ConversationContext Screen() =>
        new(ConversationOrigin.Screen(), ConversationChannels.ScreenConfig());
}
