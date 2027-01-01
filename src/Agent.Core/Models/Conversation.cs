using System.Text.Json.Serialization;

namespace Agent.Core.Models;

/// <summary>
/// 会話の入口（チャンネル）と相手を指す出所（Issue #33）。
/// 枠組みを作った入口・相手を記録し、完了・確認待ち・エラー時の報告を
/// その入口へ返すために使う。Windows 画面はデバッグ・観測用であり、
/// 本番の報告先は入口（画面チャット／社内チャットCLI／メール等）ごとに変わる。
/// </summary>
public sealed class ConversationOrigin
{
    /// <summary>入口 Id（例: "screen"。将来のCLIアダプタは設定で増やす）。</summary>
    [JsonRequired]
    public string ChannelId { get; set; } = ConversationChannels.ScreenChannelId;

    /// <summary>相手の Id（入口内での発信者・会話相手の識別子）。</summary>
    [JsonRequired]
    public string ParticipantId { get; set; } = ConversationChannels.SupervisorParticipantId;

    /// <summary>セッションと会話履歴を分けるためのキー（入口＋相手）。</summary>
    public string ConversationKey => $"{ChannelId}:{ParticipantId}";

    /// <summary>画面チャット（上司役）の出所。</summary>
    public static ConversationOrigin Screen() => new();

    public ConversationOrigin Clone() => new()
    {
        ChannelId = ChannelId,
        ParticipantId = ParticipantId,
    };
}

/// <summary>
/// 入口（チャンネル）の設定（Issue #33 の安全面の土台）。
/// 発信者の許可リストと使えるツールの絞り込みを入口ごとに持てる。
/// CLIアダプタ本体は段階3で、ここでは抽象と設定の形までを用意する。
/// </summary>
public sealed class ConversationChannelConfig
{
    /// <summary>入口 Id。</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>表示名（例: 画面チャット）。</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 発信者の許可リスト。空なら制限なし（画面チャット用）。
    /// 外部入口では必ず指定し、リスト外の発信は会話層で弾く（コードで強制）。
    /// 外部からの依頼は上司の指示と同格に扱わない。
    /// </summary>
    public List<string> AllowedSenders { get; set; } = new();

    /// <summary>
    /// この入口の会話で使える窓口ツールの名前一覧。空なら全ツール可。
    /// 読み取りだけの入口など、入口ごとに権限を絞れる。
    /// </summary>
    public List<string> AllowedTools { get; set; } = new();

    /// <summary>
    /// 外部依頼で枠組みを作る前に上司の確認を挟むかどうか。
    /// true の入口では、確認の仕組みが入るまでゴール作成系ツール
    /// （add_goal／add_schedule／reopen_goal／derive_goal）を会話へ渡さない（安全側）。
    /// </summary>
    public bool RequireApprovalForGoalCreation { get; set; }

    /// <summary>発信者が許可されているか（許可リストが空なら常に許可）。</summary>
    public bool IsSenderAllowed(string participantId) =>
        AllowedSenders.Count == 0
        || AllowedSenders.Contains(participantId, StringComparer.OrdinalIgnoreCase);

    /// <summary>ツールがこの入口で使えるか。</summary>
    public bool IsToolAllowed(string toolName)
    {
        if (RequireApprovalForGoalCreation
            && toolName is "add_goal" or "add_schedule" or "reopen_goal" or "derive_goal")
        {
            return false;
        }
        return AllowedTools.Count == 0
               || AllowedTools.Contains(toolName, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>既定の入口と、その設定の解決（Issue #33）。</summary>
public static class ConversationChannels
{
    /// <summary>画面チャットの入口 Id（デバッグ・観測用の入口）。</summary>
    public const string ScreenChannelId = "screen";

    /// <summary>画面チャットでの上司役の相手 Id。</summary>
    public const string SupervisorParticipantId = "supervisor";

    /// <summary>画面チャットの既定設定（制限なし）。</summary>
    public static ConversationChannelConfig ScreenConfig() => new()
    {
        Id = ScreenChannelId,
        DisplayName = "画面チャット",
    };

    /// <summary>
    /// 状態に保存された入口設定から Id で引く。未登録の入口は、
    /// 画面以外は安全側（発信者許可リスト必須として全て弾く）ではなく、
    /// 登録されていない入口自体を受け付けない形にするため null を返す。
    /// 画面チャットだけは未登録でも既定設定で使える。
    /// </summary>
    public static ConversationChannelConfig? Resolve(
        AgentState state, string channelId)
    {
        var config = state.ConversationChannels.FirstOrDefault(
            c => string.Equals(c.Id, channelId, StringComparison.OrdinalIgnoreCase));
        if (config is not null)
        {
            return config;
        }
        return string.Equals(channelId, ScreenChannelId, StringComparison.OrdinalIgnoreCase)
            ? ScreenConfig()
            : null;
    }
}
