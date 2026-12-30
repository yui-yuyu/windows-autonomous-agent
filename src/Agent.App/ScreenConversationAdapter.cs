using Agent.Core.Engine.FrontDesk;
using Agent.Core.Models;

namespace Agent.App;

/// <summary>
/// 画面チャットの入口アダプタ（Issue #33）。
/// Windows 画面はデバッグ・観測用であり、会話インタフェースとしては
/// 入口の1実装にすぎない。新着は画面の入力から会話層へ直接渡るため
/// Poll は空で、投稿は画面への即時表示（コールバック）として行う。
/// 報告文そのものは会話層が会話履歴へ記録済みのため、ここでは
/// 表示の更新だけを通知する。
/// </summary>
public sealed class ScreenConversationAdapter : IConversationAdapter
{
    private readonly Action<string, string> _onPosted;

    /// <param name="onPosted">投稿通知（相手 Id、本文）。画面表示の更新用。</param>
    public ScreenConversationAdapter(Action<string, string> onPosted)
    {
        _onPosted = onPosted ?? throw new ArgumentNullException(nameof(onPosted));
    }

    public string ChannelId => ConversationChannels.ScreenChannelId;

    public Task<IReadOnlyList<InboundConversationMessage>> PollAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<InboundConversationMessage>>(
            Array.Empty<InboundConversationMessage>());

    public Task PostAsync(
        string participantId, string text,
        CancellationToken cancellationToken = default,
        string? dedupKey = null)
    {
        _onPosted(participantId, text);
        return Task.CompletedTask;
    }
}
