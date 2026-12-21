namespace Agent.Core.Models;

/// <summary>共通受信箱へ入る起動要因の種別（Issue #41）。</summary>
public enum InboxEventKind
{
    /// <summary>画面・外部アダプタからの会話メッセージ。</summary>
    ConversationMessage,
    /// <summary>完了・確認待ち報告の配達要求。</summary>
    ReportDelivery,
    /// <summary>常駐ループのエラー停止報告の配達要求。</summary>
    LoopError,
    /// <summary>定時実行の発火。実行自体は既存の実行キューが駆動する。</summary>
    ScheduleFired,
}

/// <summary>受信箱イベントの状態（Issue #41）。</summary>
public enum InboxEventStatus
{
    Pending,
    Processing,
    Completed,
    Failed,
    Rejected,
}

/// <summary>共通送信箱へ入る配達物の種別（Issue #41）。</summary>
public enum OutboxMessageKind
{
    FrontReply,
    Completed,
    AttentionRequired,
    LoopError,
}

/// <summary>送信箱メッセージの配達状態（Issue #41）。</summary>
public enum OutboxMessageStatus
{
    Pending,
    Delivering,
    Delivered,
    Failed,
}

/// <summary>
/// 永続化された共通受信箱の1件（Issue #41）。
/// 全入口・起動要因をまずここへ記録し、単一ワーカーが順に処理する。
/// 処理途中でアプリが落ちても、再起動後に Pending／Processing から再開できる。
/// 外部メッセージはここに入っても許可リスト判定を通るまで窓口へ渡らない。
/// </summary>
public sealed class InboxEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public InboxEventKind Kind { get; set; }
    public string ChannelId { get; set; } = ConversationChannels.ScreenChannelId;
    public string ParticipantId { get; set; } = ConversationChannels.SupervisorParticipantId;

    /// <summary>本文。報告配達では材料文、定時実行では要約を入れる。</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>報告文生成に失敗した場合の決定的な代替文（報告配達のみ）。</summary>
    public string? FallbackText { get; set; }

    /// <summary>報告配達の種別名（Completed／AttentionRequired／LoopError）。</summary>
    public string? ReportKind { get; set; }

    /// <summary>枠組み・スケジュール・報告など、本文以外の参照先 Id。</summary>
    public string? ReferenceId { get; set; }
    public string? FrameworkId { get; set; }
    public string? ScheduleId { get; set; }
    public int? CycleNumber { get; set; }
    public DateTimeOffset? ScheduledFor { get; set; }

    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.Now;
    public InboxEventStatus Status { get; set; } = InboxEventStatus.Pending;

    /// <summary>同じ起動要因を二重に処理しないためのキー。保持期間内だけ効く。</summary>
    public string DedupKey { get; set; } = string.Empty;
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>会話履歴へ発話を記録済みか（再試行時の二重記録防止）。</summary>
    public bool HistoryRecorded { get; set; }

    /// <summary>このイベントから作られた送信箱メッセージの Id。</summary>
    public string? OutboxMessageId { get; set; }
}

/// <summary>
/// 永続化された共通送信箱の1件（Issue #41）。
/// 窓口返答と完了・確認待ち・エラー報告はすべてここを経由して入口へ配達する。
/// 配達途中で落ちても再起動後に未配達分を再送できる。外部投稿そのものは
/// at-least-once のため、アダプタは DedupKey で二重投稿を避けられる。
/// </summary>
public sealed class OutboxMessage
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public OutboxMessageKind Kind { get; set; }
    public string ChannelId { get; set; } = ConversationChannels.ScreenChannelId;
    public string ParticipantId { get; set; } = ConversationChannels.SupervisorParticipantId;
    public string Text { get; set; } = string.Empty;

    /// <summary>元の受信箱イベント、枠組み、報告などへの参照。</summary>
    public string? ReferenceId { get; set; }
    public string? FrameworkId { get; set; }
    public int? CycleNumber { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public OutboxMessageStatus Status { get; set; } = OutboxMessageStatus.Pending;
    public string DedupKey { get; set; } = string.Empty;
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? NextAttemptAt { get; set; }
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>会話履歴へ窓口発言として記録済みか（画面の即時表示と二重記録防止）。</summary>
    public bool HistoryRecorded { get; set; }
}

/// <summary>
/// 受信箱・送信箱の状態操作（Issue #41）。
/// 会話層と定時実行エンジンの両方から使うため、モデル層に置く。
/// </summary>
public static class MailboxState
{
    /// <summary>完了・失敗・拒否済み受信イベントの保持上限。</summary>
    public const int MaxRetainedTerminalInboxEvents = 200;

    /// <summary>配達済み・失敗済み送信メッセージの保持上限。</summary>
    public const int MaxRetainedTerminalOutboxMessages = 200;

    /// <summary>旧 state.json や明示 null から読んだ場合も箱を使える形にそろえる。</summary>
    public static void EnsureLists(AgentState state)
    {
        state.InboxEvents ??= new List<InboxEvent>();
        state.OutboxMessages ??= new List<OutboxMessage>();
    }

    /// <summary>
    /// 受信箱へ1件入れる。同じ DedupKey が保持期間内にあれば既存を返し、
    /// 新規には入れない（戻り値の Added が false）。
    /// </summary>
    public static (InboxEvent Event, bool Added) EnqueueInbox(
        AgentState state, InboxEvent item)
    {
        EnsureLists(state);
        var existing = state.InboxEvents.FirstOrDefault(e =>
            string.Equals(e.DedupKey, item.DedupKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            return (existing, false);
        }
        state.InboxEvents.Add(item);
        Prune(state);
        return (item, true);
    }

    /// <summary>
    /// 送信箱へ1件入れる。同じ DedupKey が保持期間内にあれば既存を返す。
    /// </summary>
    public static (OutboxMessage Message, bool Added) EnqueueOutbox(
        AgentState state, OutboxMessage item)
    {
        EnsureLists(state);
        var existing = state.OutboxMessages.FirstOrDefault(m =>
            string.Equals(m.DedupKey, item.DedupKey, StringComparison.Ordinal));
        if (existing is not null)
        {
            return (existing, false);
        }
        state.OutboxMessages.Add(item);
        Prune(state);
        return (item, true);
    }

    /// <summary>
    /// 終端状態の古いものだけを上限まで落とす。
    /// 未処理・処理中・未配達は、件数が多くても落とさない。
    /// </summary>
    public static void Prune(AgentState state)
    {
        EnsureLists(state);
        PruneTerminal(
            state.InboxEvents,
            e => e.Status is InboxEventStatus.Completed
                or InboxEventStatus.Failed or InboxEventStatus.Rejected,
            e => e.CompletedAt ?? e.ReceivedAt,
            MaxRetainedTerminalInboxEvents);
        PruneTerminal(
            state.OutboxMessages,
            m => m.Status is OutboxMessageStatus.Delivered or OutboxMessageStatus.Failed,
            m => m.DeliveredAt ?? m.CreatedAt,
            MaxRetainedTerminalOutboxMessages);
    }

    private static void PruneTerminal<T>(
        List<T> items, Func<T, bool> isTerminal,
        Func<T, DateTimeOffset> terminalAt, int maxRetained)
    {
        var excess = items.Count(isTerminal) - maxRetained;
        if (excess <= 0)
        {
            return;
        }
        var remove = items.Where(isTerminal)
            .OrderBy(terminalAt)
            .Take(excess)
            .ToHashSet();
        items.RemoveAll(remove.Contains);
    }

    /// <summary>定時実行の発火を受信箱へ記録する（既存実行キューと対で使う）。</summary>
    public static InboxEvent EnqueueScheduleFired(
        AgentState state, GoalSchedule schedule, GoalFramework framework,
        DateTimeOffset scheduledFor, DateTimeOffset receivedAt)
    {
        var (item, _) = EnqueueInbox(state, new InboxEvent
        {
            Kind = InboxEventKind.ScheduleFired,
            ChannelId = framework.Origin?.ChannelId
                        ?? ConversationChannels.ScreenChannelId,
            ParticipantId = framework.Origin?.ParticipantId
                            ?? ConversationChannels.SupervisorParticipantId,
            Text = $"定時実行『{framework.Goal.Title}』の発火（予定 {scheduledFor:yyyy/MM/dd HH:mm}）",
            ReferenceId = schedule.Id,
            FrameworkId = framework.Id,
            ScheduleId = schedule.Id,
            ScheduledFor = scheduledFor,
            ReceivedAt = receivedAt,
            DedupKey = ScheduleDedupKey(schedule.Id, scheduledFor),
        });
        return item;
    }

    public static string ScheduleDedupKey(string scheduleId, DateTimeOffset scheduledFor) =>
        $"schedule:{scheduleId}:{scheduledFor:O}";

    /// <summary>定時実行の実行回開始を受信箱へ反映する。</summary>
    public static void MarkScheduleStarted(
        AgentState state, string scheduleId, DateTimeOffset scheduledFor)
    {
        var item = FindScheduleEvent(state, scheduleId, scheduledFor);
        if (item is null || item.Status is InboxEventStatus.Completed
            or InboxEventStatus.Failed or InboxEventStatus.Rejected)
        {
            return;
        }
        item.Status = InboxEventStatus.Processing;
        item.AttemptCount++;
        item.NextAttemptAt = null;
        item.LastError = null;
    }

    /// <summary>定時実行の今回分達成を受信箱へ反映する。</summary>
    public static void MarkScheduleCompleted(
        AgentState state, string scheduleId, DateTimeOffset scheduledFor)
    {
        var item = FindScheduleEvent(state, scheduleId, scheduledFor);
        if (item is null)
        {
            return;
        }
        item.Status = InboxEventStatus.Completed;
        item.CompletedAt = DateTimeOffset.Now;
        item.NextAttemptAt = null;
        item.LastError = null;
        Prune(state);
    }

    /// <summary>定時実行の取消・破棄・不整合を受信箱へ反映する。</summary>
    public static void MarkScheduleFailed(
        AgentState state, string scheduleId, DateTimeOffset? scheduledFor,
        string reason)
    {
        EnsureLists(state);
        foreach (var item in state.InboxEvents.Where(e =>
                     e.Kind == InboxEventKind.ScheduleFired
                     && e.ScheduleId == scheduleId
                     && (scheduledFor is null || e.ScheduledFor == scheduledFor)
                     && e.Status is InboxEventStatus.Pending
                         or InboxEventStatus.Processing))
        {
            item.Status = InboxEventStatus.Failed;
            item.LastError = reason;
            item.CompletedAt = DateTimeOffset.Now;
            item.NextAttemptAt = null;
        }
        Prune(state);
    }

    private static InboxEvent? FindScheduleEvent(
        AgentState state, string scheduleId, DateTimeOffset scheduledFor)
    {
        EnsureLists(state);
        return state.InboxEvents.FirstOrDefault(e =>
            e.DedupKey == ScheduleDedupKey(scheduleId, scheduledFor));
    }
}
