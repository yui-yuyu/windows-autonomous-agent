using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Models;
using Agent.Core.State;
using static Agent.Core.Engine.FrontDesk.FrontDeskService;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>受信・配達の順序、再試行、履歴と状態の保存を管理する。</summary>
internal sealed class MailboxProcessor(
    GoalCycleEngine engine,
    Func<Task<StateSaveResult>>? persistAsync,
    Action signalWorker,
    Func<string, IConversationAdapter?> resolveAdapter,
    Func<ConversationContext, string, CancellationToken, Task<FrontDeskTurnResult>> handleConversation,
    Func<InboxEvent, CancellationToken, Task<DeliveredReport>> handleReport,
    Action<DeliveredReport> notifyReport)
{
    private readonly SemaphoreSlim _mailboxLock = new(1, 1);
    private readonly Dictionary<string, TaskCompletionSource<FrontDeskTurnResult>>
        _completions = new();
    private readonly object _stateLock = new();

    internal async Task<bool> RestoreAsync()
    {
        if (!engine.CanRun) return false;
        var state = engine.State;
        foreach (var item in state.InboxEvents.Where(e =>
                     e.Kind != InboxEventKind.ScheduleFired
                     && e.Status == InboxEventStatus.Processing))
        {
            item.Status = InboxEventStatus.Pending;
            item.NextAttemptAt = null;
        }
        foreach (var item in state.InboxEvents.Where(e =>
                     e.Kind != InboxEventKind.ScheduleFired
                     && e.Status == InboxEventStatus.Pending))
        {
            // 再起動直後は待ち時間を置かず再試行する（試行回数は引き継ぐ）
            item.NextAttemptAt = null;
        }
        foreach (var message in state.OutboxMessages.Where(m =>
                     m.Status is OutboxMessageStatus.Delivering
                         or OutboxMessageStatus.Pending))
        {
            message.Status = OutboxMessageStatus.Pending;
            message.NextAttemptAt = null;
        }
        lock (_stateLock) MailboxState.Prune(state);
        return await PersistAsync() != StateSaveResult.Blocked;
    }

    // 保存中の項目とその後続は、保存完了までバッチに含めない。
    private readonly HashSet<InboxEvent> _saving = new();

    internal Task EnqueueReportAsync(InboxEvent report) =>
        EnqueueAsync(report, null);

    private const string Blocked = "保存保留中のため受付を停止しています。原本を保全し、読み取り権限と保存先を確認して再起動してください。";

    private async Task<InboxEvent> EnqueueAsync(InboxEvent item,
        TaskCompletionSource<FrontDeskTurnResult>? completion)
    {
        lock (_stateLock)
        {
            var (stored, added) = MailboxState.EnqueueInbox(engine.State, item);
            if (!added) return stored;
            _saving.Add(item);
        }

        var saved = false;
        try
        {
            saved = await PersistAsync() == StateSaveResult.Saved;
        }
        finally
        {
            lock (_stateLock)
            {
                if (!saved && item.Kind == InboxEventKind.ConversationMessage)
                {
                    engine.State.InboxEvents.Remove(item);
                    item.Status = InboxEventStatus.Rejected;
                    item.LastError = Blocked;
                }
                else if (completion is not null)
                {
                    _completions.Add(item.Id, completion);
                }
                _saving.Remove(item);
            }
            signalWorker();
        }
        return item;
    }

    internal async Task<InboxEvent> EnqueueConversationAsync(
        ConversationOrigin origin, string userText, string? externalId = null,
        CancellationToken cancellationToken = default,
        TaskCompletionSource<FrontDeskTurnResult>? completion = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!engine.CanRun)
        {
            return new InboxEvent
            {
                Kind = InboxEventKind.ConversationMessage,
                ChannelId = origin.ChannelId,
                ParticipantId = origin.ParticipantId,
                Status = InboxEventStatus.Rejected,
                LastError = Blocked,
            };
        }
        var text = userText.Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("発話が空です。", nameof(userText));
        }
        var dedupKey = string.IsNullOrWhiteSpace(externalId)
            ? $"conversation:{Guid.NewGuid():N}"
            : $"conversation:{origin.ChannelId}:{origin.ParticipantId}:{externalId}";
        return await EnqueueAsync(new InboxEvent
        {
            Kind = InboxEventKind.ConversationMessage,
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
            Text = text,
            ReceivedAt = DateTimeOffset.Now,
            DedupKey = dedupKey,
        }, completion);
    }

    internal async Task ProcessPendingAsync(
        CancellationToken cancellationToken = default)
    {
        if (!engine.CanRun)
        {
            return;
        }
        await _mailboxLock.WaitAsync(cancellationToken);
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (await ProcessNextInboxAsync(cancellationToken))
                {
                    continue;
                }
                if (await DeliverNextOutboxAsync(cancellationToken))
                {
                    continue;
                }
                break;
            }
        }
        finally
        {
            _mailboxLock.Release();
        }
    }

    /// <summary>期限到来した受信イベントを1件（会話は連続分を束ねて）処理する。</summary>
    private async Task<bool> ProcessNextInboxAsync(
        CancellationToken cancellationToken)
    {
        var state = engine.State;
        var now = DateTimeOffset.Now;
        List<InboxEvent> ready;
        lock (_stateLock)
        {
            ready = state.InboxEvents.TakeWhile(e => !_saving.Contains(e)).ToList();
        }
        var first = ready.FirstOrDefault(e =>
            e.Kind != InboxEventKind.ScheduleFired
            && e.Status == InboxEventStatus.Pending
            && (e.NextAttemptAt is null || e.NextAttemptAt <= now));
        if (first is null)
        {
            return false;
        }

        if (first.Kind == InboxEventKind.ConversationMessage)
        {
            // 同じ会話で連続して溜まった分だけを束ねる（順序を崩さない）。
            // 画面送信は入力が無効化されるため通常1件で、応答性は変わらない
            var batch = new List<InboxEvent>();
            foreach (var item in ready.SkipWhile(e => e != first))
            {
                if (batch.Count >= MaxConversationBatchSize
                    || item.Kind != InboxEventKind.ConversationMessage
                    || item.Status != InboxEventStatus.Pending
                    || (item.NextAttemptAt is { } next && next > now)
                    || !string.Equals(item.ChannelId, first.ChannelId,
                        StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(item.ParticipantId, first.ParticipantId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                batch.Add(item);
            }
            await ProcessBatchAsync(batch, cancellationToken);
            return true;
        }

        await ProcessBatchAsync([first], cancellationToken);
        return true;
    }

    private async Task ProcessBatchAsync(
        List<InboxEvent> batch, CancellationToken cancellationToken)
    {
        var state = engine.State;
        var first = batch[0];
        var origin = new ConversationOrigin
        {
            ChannelId = first.ChannelId,
            ParticipantId = first.ParticipantId,
        };
        foreach (var item in batch)
        {
            item.Status = InboxEventStatus.Processing;
            item.AttemptCount++;
            item.NextAttemptAt = null;
        }
        await PersistAsync();

        FrontDeskTurnResult? turn = null;
        DeliveredReport? report = null;
        try
        {
            OutboxMessage message;
            if (first.Kind == InboxEventKind.ConversationMessage)
            {
                var (channel, rejection) = CheckSender(state, origin);
                if (channel is null)
                {
                    foreach (var item in batch)
                    {
                        item.Status = InboxEventStatus.Rejected;
                        item.LastError = rejection;
                        item.CompletedAt = DateTimeOffset.Now;
                    }
                    lock (_stateLock) MailboxState.Prune(state);
                    await PersistAsync();
                    CompleteBatchWithError(batch, new InvalidOperationException(rejection));
                    return;
                }

                foreach (var item in batch.Where(e => !e.HistoryRecorded))
                {
                    AppendChatMessage(state, ChatRole.Supervisor, item.Text, origin);
                    item.HistoryRecorded = true;
                }
                await PersistAsync();
                turn = await handleConversation(new ConversationContext(origin.Clone(), channel),
                    string.Join("\n", batch.Select(e => e.Text)), cancellationToken);
                message = new OutboxMessage
                {
                    Kind = OutboxMessageKind.FrontReply,
                    ChannelId = origin.ChannelId,
                    ParticipantId = origin.ParticipantId,
                    Text = turn.ReplyText,
                    ReferenceId = first.Id,
                    CreatedAt = DateTimeOffset.Now,
                    DedupKey = $"reply:{first.Id}",
                };
            }
            else
            {
                report = await handleReport(first, cancellationToken);
                message = CreateReportMessage(first, report);
            }

            var outbox = EnqueueOutboxWithHistory(message, origin);
            foreach (var item in batch)
            {
                item.Status = InboxEventStatus.Completed;
                item.CompletedAt = DateTimeOffset.Now;
                item.LastError = null;
                item.NextAttemptAt = null;
                item.OutboxMessageId = outbox.Id;
            }
            lock (_stateLock) MailboxState.Prune(state);
            await PersistAsync();
            if (turn is not null)
            {
                CompleteBatch(batch, turn);
            }
            else if (report is not null)
            {
                try
                {
                    notifyReport(report);
                }
                catch
                {
                    // 画面表示側の失敗で配達自体は止めない
                }
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            // 終了等による中断は失敗に数えず、再起動後に再開する
            foreach (var item in batch)
            {
                item.Status = InboxEventStatus.Pending;
                item.NextAttemptAt = null;
            }
            await PersistAsync();
            throw;
        }
        catch (Exception ex)
        {
            foreach (var item in batch)
            {
                item.LastError = ex.Message;
                if (item.AttemptCount >= MaxInboxAttempts)
                {
                    item.Status = InboxEventStatus.Failed;
                    item.CompletedAt = DateTimeOffset.Now;
                    item.NextAttemptAt = null;
                }
                else
                {
                    item.Status = InboxEventStatus.Pending;
                    item.NextAttemptAt = DateTimeOffset.Now
                        + TimeSpan.FromSeconds(Math.Pow(2, item.AttemptCount - 1));
                }
            }
            lock (_stateLock) MailboxState.Prune(state);
            await PersistAsync();
            if (batch.All(e => e.Status == InboxEventStatus.Failed))
            {
                CompleteBatchWithError(batch, ex);
            }
            else
            {
                signalWorker();
            }
        }
    }

    private static (ConversationChannelConfig? Channel, string? Rejection) CheckSender(
        AgentState state, ConversationOrigin origin)
    {
        var channel = ConversationChannels.Resolve(state, origin.ChannelId);
        string? rejection = null;
        if (channel is null)
        {
            rejection = $"未登録の会話入口です: {origin.ChannelId}" +
                        "（入口設定を登録してから使ってください）";
        }
        else if (!channel.IsSenderAllowed(origin.ParticipantId))
        {
            rejection = $"入口『{channel.DisplayName}』では発信者 {origin.ParticipantId} は" +
                        "許可リストに無いため、依頼を受け付けません。";
        }
        return (rejection is null ? channel : null, rejection);
    }

    private static OutboxMessage CreateReportMessage(InboxEvent item, DeliveredReport delivery)
    {
        var (kind, origin, text, framework, report) = delivery;
        return new OutboxMessage
        {
            Kind = kind switch
            {
                ReportDeliveryKind.Completed => OutboxMessageKind.Completed,
                ReportDeliveryKind.AttentionRequired =>
                    OutboxMessageKind.AttentionRequired,
                _ => OutboxMessageKind.LoopError,
            },
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
            Text = text,
            ReferenceId = item.Id,
            FrameworkId = framework?.Id,
            CycleNumber = report?.CycleNumber,
            CreatedAt = DateTimeOffset.Now,
            DedupKey = $"outbox:{item.DedupKey}",
        };
    }

    /// <summary>期限到来した送信箱メッセージを1件配達する。</summary>
    private async Task<bool> DeliverNextOutboxAsync(
        CancellationToken cancellationToken)
    {
        var state = engine.State;
        var now = DateTimeOffset.Now;
        var message = state.OutboxMessages.FirstOrDefault(m =>
            m.Status == OutboxMessageStatus.Pending
            && (m.NextAttemptAt is null || m.NextAttemptAt <= now));
        if (message is null)
        {
            return false;
        }

        var adapter = resolveAdapter(message.ChannelId);
        if (adapter is null)
        {
            // 入口アダプタ未登録は試行回数を消費せず、登録・再起動を待つ
            message.LastError =
                $"入口『{message.ChannelId}』のアダプタが未登録のため配達待ちです。";
            message.NextAttemptAt = now + TimeSpan.FromSeconds(30);
            await PersistAsync();
            return true;
        }

        message.Status = OutboxMessageStatus.Delivering;
        message.AttemptCount++;
        message.NextAttemptAt = null;
        await PersistAsync();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await adapter.PostAsync(
                message.ParticipantId, message.Text, cancellationToken,
                message.DedupKey);
            message.Status = OutboxMessageStatus.Delivered;
            message.DeliveredAt = DateTimeOffset.Now;
            message.LastError = null;
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            message.Status = OutboxMessageStatus.Pending;
            message.NextAttemptAt = null;
            await PersistAsync();
            throw;
        }
        catch (Exception ex)
        {
            message.LastError = ex.Message;
            if (message.AttemptCount >= MaxOutboxAttempts)
            {
                message.Status = OutboxMessageStatus.Failed;
                message.NextAttemptAt = null;
                engine.LogForDiagnostics(
                    $"入口『{message.ChannelId}』への配達が上限回数失敗しました" +
                    $"（会話履歴と送信箱に残っています）: {ex.Message}");
            }
            else
            {
                message.Status = OutboxMessageStatus.Pending;
                var delaySeconds = Math.Min(
                    60, 5 * Math.Pow(2, message.AttemptCount - 1));
                message.NextAttemptAt =
                    DateTimeOffset.Now + TimeSpan.FromSeconds(delaySeconds);
                signalWorker();
            }
        }
        lock (_stateLock) MailboxState.Prune(state);
        await PersistAsync();
        return true;
    }

    /// <summary>
    /// 送信箱へ入れ、会話履歴へも窓口発言として一度だけ記録する。
    /// 履歴記録を配達より先に行うことで、画面では即時に見え、
    /// 外部配達が失敗・再送されても履歴は二重にならない。
    /// </summary>
    private OutboxMessage EnqueueOutboxWithHistory(
        OutboxMessage message, ConversationOrigin origin)
    {
        OutboxMessage stored;
        lock (_stateLock)
        {
            (stored, _) = MailboxState.EnqueueOutbox(engine.State, message);
        }
        if (!stored.HistoryRecorded)
        {
            AppendChatMessage(
                engine.State, ChatRole.Front, stored.Text, origin);
            stored.HistoryRecorded = true;
        }
        return stored;
    }

    internal void RemoveCompletion(InboxEvent item)
    {
        lock (_stateLock)
        {
            _completions.Remove(item.Id);
        }
    }

    private void CompleteBatch(
        List<InboxEvent> batch, FrontDeskTurnResult result)
    {
        foreach (var item in batch)
        {
            TaskCompletionSource<FrontDeskTurnResult>? completion;
            lock (_stateLock)
            {
                _completions.Remove(item.Id, out completion);
            }
            completion?.TrySetResult(result);
        }
    }

    private void CompleteBatchWithError(
        List<InboxEvent> batch, Exception error)
    {
        foreach (var item in batch)
        {
            TaskCompletionSource<FrontDeskTurnResult>? completion;
            lock (_stateLock)
            {
                _completions.Remove(item.Id, out completion);
            }
            completion?.TrySetException(error);
        }
    }

    /// <summary>状態遷移を永続化する。保存失敗で処理自体は止めない。</summary>
    private async Task<StateSaveResult> PersistAsync()
    {
        engine.State.LastUpdatedAt = DateTimeOffset.Now;
        if (persistAsync is null)
        {
            return StateSaveResult.Saved;
        }
        try
        {
            return await persistAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            engine.LogForDiagnostics(
                $"受信箱・送信箱の状態保存に失敗しました: {ex.Message}");
            return StateSaveResult.Failed;
        }
    }

    /// <summary>会話履歴へ出所付きで1件追加し、上限を超えた分は古いものから落とす。</summary>
    private static void AppendChatMessage(
        AgentState state, ChatRole role, string text, ConversationOrigin origin)
    {
        state.ChatHistory.Add(new ChatMessageRecord
        {
            Role = role,
            Text = text,
            SentAt = DateTimeOffset.Now,
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
        });
        while (state.ChatHistory.Count > MaxChatHistoryMessages)
        {
            state.ChatHistory.RemoveAt(0);
        }
    }
}
