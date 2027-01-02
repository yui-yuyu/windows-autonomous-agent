using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Models;
using Agent.Core.State;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>窓口チャットの1ターンの結果（画面側の後処理用）。</summary>
/// <param name="ReplyText">窓口の返答文（画面に表示済みのものと同じ）。</param>
/// <param name="AppliedResponse">このターンで確認応答が適用された場合、その種別（状態の変化から検出）。無ければ null。</param>
/// <param name="RespondedReport">応答が適用された確認待ち報告。画面の再表示用。無ければ null。</param>
/// <param name="InstructionRecorded">このターンで上司指示が状態ストアへ記録されたか（状態の変化から検出）。</param>
/// <param name="FrameworkChanged">このターンで枠組みの登録簿が変わったか（追加・切り替え・アーカイブ。状態の変化から検出）。</param>
/// <param name="Usage">このターンで消費したトークン（窓口分）。</param>
public sealed record FrontDeskTurnResult(
    string ReplyText,
    SupervisorResponseKind? AppliedResponse,
    CycleReport? RespondedReport,
    bool InstructionRecorded,
    bool FrameworkChanged,
    TokenUsage Usage);

/// <summary>報告配達の種別（粒度は「完了＋確認待ち＋エラー」。Issue #33）。</summary>
public enum ReportDeliveryKind
{
    /// <summary>長期ゴール達成（定時実行では今回分の達成）。</summary>
    Completed,
    /// <summary>確認待ちに入った。</summary>
    AttentionRequired,
    /// <summary>常駐ループがエラー停止した。</summary>
    LoopError,
}

/// <summary>配達された報告1件（画面の即時表示と保存のきっかけ用）。</summary>
public sealed record DeliveredReport(
    ReportDeliveryKind Kind,
    ConversationOrigin Origin,
    string Text,
    GoalFramework? Framework,
    CycleReport? Report);

/// <summary>
/// 会話層（Issue #33）と共通受信箱・送信箱（Issue #41）。
/// 入口アダプタ（画面チャット／将来の社内チャットCLI・メール等）と
/// 作業層（枠組み・プランナー・ワーカー）の間に立つ。
///
/// - 画面入力、外部メッセージ、完了・確認待ち・エラー報告の配達要求は、
///   まず状態へ永続化された共通受信箱へ入る。単一ワーカーが順に処理し、
///   同じ会話で連続して溜まったメッセージは1ターンへ束ねる
/// - 窓口返答と報告は永続化された共通送信箱へ入り、入口アダプタへ配達する。
///   未配達・配達失敗は上限付きで再送し、再起動後も引き継ぐ
/// - セッションと会話履歴は入口・相手ごとに分けて文脈を混ぜない。
///   人格と共有ナレッジは共通で、使えるツールだけ入口設定で絞る
/// - 発信者の許可リストはここでコードとして強制する。未登録入口・
///   許可リスト外は受信箱へ記録したうえで拒否し、窓口へ渡さない。
///   外部からの依頼は上司の指示と同格に扱わない
/// - 枠組みを作った入口・相手（出所）を記録し、報告を出所の入口へ返す
///
/// 定時実行の発火も受信箱へ記録するが、実行の駆動は既存の実行キューが担う
/// （一時停止・確認待ち・作業中の順番待ちを壊さないため）。受信箱側は
/// 発火・開始・達成・取消の状態遷移を対で記録する。
/// </summary>
public sealed class FrontDeskService
{
    /// <summary>会話履歴の保持上限（全会話合計の件数）。古いものから落とす。</summary>
    public const int MaxChatHistoryMessages = 200;

    /// <summary>受信イベント処理の試行上限（無限リトライ防止）。</summary>
    public const int MaxInboxAttempts = 3;

    /// <summary>送信箱配達の試行上限（無限リトライ防止）。</summary>
    public const int MaxOutboxAttempts = 5;

    /// <summary>同じ会話の連続メッセージを1ターンへ束ねる上限。</summary>
    public const int MaxConversationBatchSize = 10;

    private readonly IFrontDeskRunner _runner;
    private readonly GoalCycleEngine _engine;
    private readonly FrontDeskActionBridge? _bridge;
    private readonly Func<Task<StateSaveResult>>? _persistAsync;

    // 受信箱・送信箱を捌く単一ワーカーの排他。窓口ターンの排他も兼ねるが、
    // 既存の窓口ターン排他（_turnLock）と整合させるため両方を通す
    private readonly SemaphoreSlim _mailboxLock = new(1, 1);
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly SemaphoreSlim _workerSignal = new(0, 1);
    private readonly Dictionary<string, IConversationAdapter> _adapters = new(
        StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource<FrontDeskTurnResult>>
        _completions = new();
    private readonly object _stateLock = new();
    private readonly FrontDeskLifetime _lifetime = new();
    private volatile bool _mailboxStarted;

    public FrontDeskService(
        IFrontDeskRunner runner, GoalCycleEngine engine,
        FrontDeskActionBridge? bridge = null,
        Func<Task<StateSaveResult>>? persistAsync = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _bridge = bridge;
        _persistAsync = persistAsync;

        // 完了イベントの配達: 達成・確認待ちはサイクル報告から、
        // エラー停止はループ失敗から拾い、受信箱へ入れてから処理する
        _engine.ReportProduced += OnReport;
        _engine.LoopFailed += OnLoopFailed;
    }

    private void OnReport(CycleReport report) => _ = DeliverCycleReportAsync(report);
    private void OnLoopFailed(string message) => _ = DeliverLoopErrorAsync(message);

    /// <summary>起動時に未処理分の復旧と常駐処理を開始する。</summary>
    public Task StartAsync(CancellationToken cancellationToken = default) =>
        ResumePendingAsync(cancellationToken);

    /// <summary>受付を終了し、進行中の状態遷移の保存まで待つ。停止後の再起動はしない。</summary>
    public Task StopAsync()
    {
        var stopped = _lifetime.StopAsync();
        _engine.ReportProduced -= OnReport;
        _engine.LoopFailed -= OnLoopFailed;
        return stopped;
    }

    /// <summary>報告が送信箱へ入り画面へ見える形になったときに発行する。</summary>
    public event Action<DeliveredReport>? ReportDelivered;

    /// <summary>入口アダプタを登録する（同じ入口 Id は置き換える）。</summary>
    public void RegisterAdapter(IConversationAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_stateLock)
        {
            _adapters[adapter.ChannelId] = adapter;
        }
        // 未配達分がこの入口待ちだった場合に備え、起動済みなら捌き直す
        if (_mailboxStarted)
        {
            SignalWorker();
            _ = ProcessPendingAsync();
        }
    }

    /// <summary>登録済みアダプタの一覧。</summary>
    public IReadOnlyList<IConversationAdapter> Adapters
    {
        get
        {
            lock (_stateLock)
            {
                return _adapters.Values.ToList();
            }
        }
    }

    /// <summary>
    /// 指定会話（入口＋相手）の履歴だけを取り出す。
    /// </summary>
    public IReadOnlyList<ChatMessageRecord> HistoryFor(ConversationOrigin origin) =>
        _engine.State.ChatHistory
            .Where(m => m.Origin.ConversationKey == origin.ConversationKey)
            .ToList();

    /// <summary>
    /// アプリ起動後に呼ぶ再開口（Issue #41）。処理中・配達中で落ちた分を
    /// 未処理へ戻し、未処理・未配達を単一ワーカーで捌き直す。
    /// 定時実行の Processing は実行中の回を表すため戻さない。
    /// </summary>
    public async Task ResumePendingAsync(
        CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        if (!_engine.CanRun)
        {
            return;
        }
        var state = _engine.State;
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
        MailboxState.Prune(state);
        if (await PersistAsync() == StateSaveResult.Blocked)
        {
            return;
        }
        _mailboxStarted = true;
        StartWorker();
        await ProcessPendingAsync(cancellationToken);
    }

    /// <summary>
    /// 画面チャット（上司役）の発話を1ターン処理する（従来の口）。
    /// 発話はまず受信箱へ永続化され、単一ワーカーが処理して返答を
    /// 送信箱へ入れる。呼び出し側はそのターンの結果を待つため、
    /// 画面の応答性と既存UXは従来どおり。
    /// </summary>
    public Task<FrontDeskTurnResult> SendAsync(
        string userText, CancellationToken cancellationToken = default) =>
        SendAsync(ConversationOrigin.Screen(), userText, cancellationToken);

    /// <summary>
    /// 指定入口・相手の発話を1ターン処理する。発話と返答は受信箱・送信箱を
    /// 経由し、出所付きで状態の会話履歴へ残る。未登録の入口、許可リスト外の
    /// 発信者は受信箱へ拒否として記録し、窓口セッションへは渡さない。
    /// </summary>
    public async Task<FrontDeskTurnResult> SendAsync(
        ConversationOrigin origin, string userText,
        CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        var item = await EnqueueConversationAsync(
            origin, userText, externalId: null, cancellationToken);
        if (item.Status == InboxEventStatus.Rejected)
        {
            throw new InvalidOperationException(item.LastError);
        }
        var completion = RegisterCompletion(item);
        StartWorker();
        await ProcessPendingAsync(cancellationToken);
        return await completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// 会話メッセージを共通受信箱へ入れるだけの口（Issue #41）。
    /// 外部アダプタの新着はまずここへ永続化し、処理は単一ワーカーが行う。
    /// externalId があれば重複防止キーに使い、同じ新着の再取得を二重処理しない。
    /// </summary>
    public async Task<InboxEvent> EnqueueConversationAsync(
        ConversationOrigin origin, string userText, string? externalId = null,
        CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        cancellationToken.ThrowIfCancellationRequested();
        const string blocked = "保存保留中のため受付を停止しています。原本を保全し、読み取り権限と保存先を確認して再起動してください。";
        if (!_engine.CanRun)
        {
            return new InboxEvent
            {
                Kind = InboxEventKind.ConversationMessage,
                ChannelId = origin.ChannelId,
                ParticipantId = origin.ParticipantId,
                Status = InboxEventStatus.Rejected,
                LastError = blocked,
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
        var (item, added) = MailboxState.EnqueueInbox(_engine.State, new InboxEvent
        {
            Kind = InboxEventKind.ConversationMessage,
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
            Text = text,
            ReceivedAt = DateTimeOffset.Now,
            DedupKey = dedupKey,
        });
        if (added)
        {
            if (await PersistAsync() == StateSaveResult.Blocked)
            {
                _engine.State.InboxEvents.Remove(item);
                item.Status = InboxEventStatus.Rejected;
                item.LastError = blocked;
                return item;
            }
            SignalWorker();
        }
        return item;
    }

    /// <summary>
    /// 登録済みアダプタの新着を共通受信箱へ入れ、単一ワーカーで処理する。
    /// 返答は送信箱経由で同じ入口へ配達する。許可リスト外・未登録入口は
    /// 拒否として記録し返答しない。完了した件数を返す。
    /// </summary>
    public async Task<int> PollAdaptersAsync(
        CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        if (!_engine.CanRun)
        {
            return 0;
        }
        var enqueued = new List<InboxEvent>();
        foreach (var adapter in Adapters)
        {
            IReadOnlyList<InboundConversationMessage> inbound;
            try
            {
                inbound = await adapter.PollAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _engine.LogForDiagnostics(
                    $"入口『{adapter.ChannelId}』の新着取得に失敗しました: {ex.Message}");
                continue;
            }
            foreach (var message in inbound)
            {
                var origin = new ConversationOrigin
                {
                    ChannelId = adapter.ChannelId,
                    ParticipantId = message.ParticipantId,
                };
                enqueued.Add(await EnqueueConversationAsync(
                    origin, message.Text, message.ExternalId, cancellationToken));
            }
        }
        StartWorker();
        await ProcessPendingAsync(cancellationToken);
        foreach (var item in enqueued.Where(e =>
                     e.Status == InboxEventStatus.Rejected))
        {
            _engine.LogForDiagnostics(
                $"入口『{item.ChannelId}』の発信を受け付けませんでした: {item.LastError}");
        }
        return enqueued.DistinctBy(e => e.Id)
            .Count(e => e.Status == InboxEventStatus.Completed);
    }

    /// <summary>
    /// 受信箱と送信箱の期限到来分を単一ワーカーで捌く。
    /// 画面送信・ポーリング・報告配達・再開・背景ワーカーの全経路が
    /// この排他を通るため、処理と配達は直列化される。
    /// </summary>
    public async Task ProcessPendingAsync(
        CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        if (!_engine.CanRun)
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
        var state = _engine.State;
        var now = DateTimeOffset.Now;
        var first = state.InboxEvents.FirstOrDefault(e =>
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
            foreach (var item in state.InboxEvents.SkipWhile(e => e != first))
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
            await ProcessConversationBatchAsync(batch, cancellationToken);
            return true;
        }

        await ProcessReportEventAsync(first, cancellationToken);
        return true;
    }

    private async Task ProcessConversationBatchAsync(
        List<InboxEvent> batch, CancellationToken cancellationToken)
    {
        var state = _engine.State;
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
        if (rejection is not null || channel is null)
        {
            foreach (var item in batch)
            {
                item.Status = InboxEventStatus.Rejected;
                item.LastError = rejection;
                item.CompletedAt = DateTimeOffset.Now;
            }
            MailboxState.Prune(state);
            await PersistAsync();
            CompleteBatchWithError(batch, new InvalidOperationException(rejection));
            return;
        }

        var conversation = new ConversationContext(origin.Clone(), channel);
        var acquired = false;
        try
        {
            await _turnLock.WaitAsync(cancellationToken);
            acquired = true;
            var activeBefore = state.ActiveFramework;
            var pendingBefore = activeBefore?.PendingAttentionCycleNumber;
            var instructionsBefore =
                activeBefore?.SupervisorInstructions.Count ?? 0;
            var frameworksBefore = state.Frameworks.Count;
            var activeIdBefore = state.ActiveFrameworkId;

            foreach (var item in batch.Where(e => !e.HistoryRecorded))
            {
                AppendChatMessage(state, ChatRole.Supervisor, item.Text, origin);
                item.HistoryRecorded = true;
            }
            await PersistAsync();

            // このターンで作る枠組みへ出所を記録できるよう、ブリッジへ渡す
            if (_bridge is not null)
            {
                _bridge.CurrentOrigin = origin.Clone();
            }
            FrontDeskReply reply;
            try
            {
                reply = await _runner.ChatWithFrontDeskAsync(
                    state, string.Join("\n", batch.Select(e => e.Text)),
                    _engine.Phase, _engine.RunState, _engine.LoopError,
                    conversation, cancellationToken);
            }
            finally
            {
                if (_bridge is not null)
                {
                    _bridge.CurrentOrigin = null;
                }
            }

            CycleReport? respondedReport = null;
            SupervisorResponseKind? applied = null;
            if (pendingBefore is { } cycleNumber
                && activeBefore is not null
                && activeBefore.PendingAttentionCycleNumber is null)
            {
                respondedReport = activeBefore.Reports
                    .FirstOrDefault(r => r.CycleNumber == cycleNumber);
                applied = respondedReport?.SupervisorResponses
                    .LastOrDefault()?.Kind;
            }
            var instructionRecorded =
                (state.ActiveFramework?.SupervisorInstructions.Count ?? 0)
                > instructionsBefore;
            var frameworkChanged = state.Frameworks.Count != frameworksBefore
                                   || state.ActiveFrameworkId != activeIdBefore;

            if (reply.Usage.InputTokens > 0 || reply.Usage.OutputTokens > 0
                || reply.Usage.TotalTokens > 0)
            {
                state.AddUsage(reply.Usage);
            }

            var outbox = EnqueueOutboxWithHistory(new OutboxMessage
            {
                Kind = OutboxMessageKind.FrontReply,
                ChannelId = origin.ChannelId,
                ParticipantId = origin.ParticipantId,
                Text = reply.Text,
                ReferenceId = first.Id,
                CreatedAt = DateTimeOffset.Now,
                DedupKey = $"reply:{first.Id}",
            }, origin);
            foreach (var item in batch)
            {
                item.Status = InboxEventStatus.Completed;
                item.CompletedAt = DateTimeOffset.Now;
                item.LastError = null;
                item.NextAttemptAt = null;
                item.OutboxMessageId = outbox.Id;
            }
            MailboxState.Prune(state);
            await PersistAsync();
            CompleteBatch(batch, new FrontDeskTurnResult(
                reply.Text, applied, respondedReport, instructionRecorded,
                frameworkChanged, reply.Usage.Normalized()));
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
            MailboxState.Prune(state);
            await PersistAsync();
            if (batch.All(e => e.Status == InboxEventStatus.Failed))
            {
                CompleteBatchWithError(batch, ex);
            }
            else
            {
                SignalWorker();
            }
        }
        finally
        {
            if (acquired) _turnLock.Release();
        }
    }

    /// <summary>報告配達・エラー報告の受信イベントを処理して送信箱へ入れる。</summary>
    private async Task ProcessReportEventAsync(
        InboxEvent item, CancellationToken cancellationToken)
    {
        var state = _engine.State;
        item.Status = InboxEventStatus.Processing;
        item.AttemptCount++;
        item.NextAttemptAt = null;
        await PersistAsync();
        try
        {
            var kind = Enum.TryParse<ReportDeliveryKind>(
                item.ReportKind, out var parsed)
                ? parsed
                : item.Kind == InboxEventKind.LoopError
                    ? ReportDeliveryKind.LoopError
                    : ReportDeliveryKind.Completed;
            var framework = state.FindFramework(item.FrameworkId);
            var report = framework?.Reports.FirstOrDefault(
                r => r.CycleNumber == item.CycleNumber);
            if (item.Kind == InboxEventKind.ReportDelivery
                && (framework is null || report is null))
            {
                throw new InvalidOperationException(
                    "報告の参照先（枠組み／サイクル報告）が見つかりません。");
            }
            var origin = new ConversationOrigin
            {
                ChannelId = item.ChannelId,
                ParticipantId = item.ParticipantId,
            };
            var fallback = item.FallbackText ?? item.Text;
            var text = await ComposeReportTextAsync(
                kind, origin, framework?.Goal.Title, item.Text, fallback,
                cancellationToken);
            var outbox = EnqueueOutboxWithHistory(new OutboxMessage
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
            }, origin);
            item.Status = InboxEventStatus.Completed;
            item.CompletedAt = DateTimeOffset.Now;
            item.LastError = null;
            item.OutboxMessageId = outbox.Id;
            MailboxState.Prune(state);
            await PersistAsync();
            try
            {
                ReportDelivered?.Invoke(new DeliveredReport(
                    kind, origin, text, framework, report));
            }
            catch
            {
                // 画面表示側の失敗で配達自体は止めない
            }
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested)
        {
            item.Status = InboxEventStatus.Pending;
            item.NextAttemptAt = null;
            await PersistAsync();
            throw;
        }
        catch (Exception ex)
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
                SignalWorker();
            }
            MailboxState.Prune(state);
            await PersistAsync();
        }
    }

    /// <summary>期限到来した送信箱メッセージを1件配達する。</summary>
    private async Task<bool> DeliverNextOutboxAsync(
        CancellationToken cancellationToken)
    {
        var state = _engine.State;
        var now = DateTimeOffset.Now;
        var message = state.OutboxMessages.FirstOrDefault(m =>
            m.Status == OutboxMessageStatus.Pending
            && (m.NextAttemptAt is null || m.NextAttemptAt <= now));
        if (message is null)
        {
            return false;
        }

        IConversationAdapter? adapter;
        lock (_stateLock)
        {
            _adapters.TryGetValue(message.ChannelId, out adapter);
        }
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
                _engine.LogForDiagnostics(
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
                SignalWorker();
            }
        }
        MailboxState.Prune(state);
        await PersistAsync();
        return true;
    }

    /// <summary>
    /// サイクル報告から配達要否を判定し、配達要求を受信箱へ入れて処理する。
    /// 粒度は「完了（達成）＋確認待ち＋エラー」で、通常サイクルは配達しない。
    /// 同じ報告の再通知は受信箱・送信箱の重複防止キーで二重配達しない。
    /// </summary>
    public async Task DeliverCycleReportAsync(
        CycleReport report, CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        if (!_engine.CanRun)
        {
            return;
        }
        var kind = report.LongTermGoalAchieved
            ? ReportDeliveryKind.Completed
            : report.NeedsSupervisorAttention
                ? ReportDeliveryKind.AttentionRequired
                : (ReportDeliveryKind?)null;
        if (kind is null)
        {
            return;
        }
        var framework = _engine.State.Frameworks
            .FirstOrDefault(f => f.Reports.Contains(report));
        var origin = framework?.Origin?.Clone() ?? ConversationOrigin.Screen();
        var headline = kind == ReportDeliveryKind.Completed
            ? framework?.ScheduleId is not null
                ? "定時実行の今回分が完了しました。"
                : "依頼の作業が完了しました。"
            : "確認をお願いしたい事項があります。";
        var material = new List<string> { headline };
        material.Add(string.IsNullOrWhiteSpace(report.FrontDeskHandover)
            ? report.CompletedSummary
            : report.FrontDeskHandover);
        var evidence = report.VerificationEvidence
            .Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        if (evidence.Count > 0)
        {
            material.Add("証拠: " + string.Join("／", evidence));
        }
        if (report.NeedsSupervisorAttention
            && !string.IsNullOrWhiteSpace(report.EscalationReason))
        {
            material.Add($"確認をお願いしたい理由: {report.EscalationReason}");
            if (!string.IsNullOrWhiteSpace(report.LongTermGoalChangeProposal))
            {
                material.Add($"目標の変更提案: {report.LongTermGoalChangeProposal}");
            }
        }
        var materialText = string.Join(
            "\n", material.Where(m => !string.IsNullOrWhiteSpace(m)));
        var fallback = kind == ReportDeliveryKind.AttentionRequired
            ? materialText +
              "\n承認／方向修正／やり直し／ゴール更新のどれで進めるか教えてください。"
            : materialText;
        var (item, added) = MailboxState.EnqueueInbox(_engine.State, new InboxEvent
        {
            Kind = InboxEventKind.ReportDelivery,
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
            Text = materialText,
            FallbackText = fallback,
            ReportKind = kind.Value.ToString(),
            ReferenceId = framework?.Id,
            FrameworkId = framework?.Id,
            CycleNumber = report.CycleNumber,
            ReceivedAt = DateTimeOffset.Now,
            DedupKey = $"report:{framework?.Id ?? "?"}:{report.CycleNumber}:{kind}",
        });
        if (added)
        {
            await PersistAsync();
        }
        StartWorker();
        await ProcessPendingAsync(cancellationToken);
    }

    /// <summary>常駐ループのエラー停止を受信箱へ入れ、アクティブ枠組みの出所へ配達する。</summary>
    public async Task DeliverLoopErrorAsync(
        string message, CancellationToken cancellationToken = default)
    {
        using var operation = _lifetime.Enter(cancellationToken);
        cancellationToken = operation.Token;
        if (!_engine.CanRun)
        {
            return;
        }
        var framework = _engine.State.ActiveFramework;
        var origin = framework?.Origin?.Clone() ?? ConversationOrigin.Screen();
        var fallback =
            $"エラーで止まってしまいました。理由は{message}です。" +
            "再開を指示してもらえれば再起動します" +
            "（一時停止中だった場合は停止したままです）。";
        var (_, added) = MailboxState.EnqueueInbox(_engine.State, new InboxEvent
        {
            Kind = InboxEventKind.LoopError,
            ChannelId = origin.ChannelId,
            ParticipantId = origin.ParticipantId,
            Text = fallback,
            FallbackText = fallback,
            ReportKind = ReportDeliveryKind.LoopError.ToString(),
            ReferenceId = framework?.Id,
            FrameworkId = framework?.Id,
            ReceivedAt = DateTimeOffset.Now,
            // 同じエラーの二重配達は防ぐが、再開後の再発は別件として配達する
            DedupKey = $"loop-error:{DateTimeOffset.Now:yyyyMMddHHmmss}:{message}",
        });
        if (added)
        {
            await PersistAsync();
        }
        StartWorker();
        await ProcessPendingAsync(cancellationToken);
    }

    /// <summary>
    /// 報告文を窓口に書かせる（Issue #38）。材料は申し送り等の報告材料と、
    /// 出所の会話履歴の直近分（依頼を受けたときの文脈）。生成に失敗したら
    /// 決定的な組み立て文へフォールバックする。生成のトークンは全体累計へ積む。
    /// </summary>
    private async Task<string> ComposeReportTextAsync(
        ReportDeliveryKind kind, ConversationOrigin origin,
        string? frameworkTitle, string materialText, string fallbackText,
        CancellationToken cancellationToken)
    {
        var channel = ConversationChannels.Resolve(_engine.State, origin.ChannelId)
                      ?? ConversationChannels.ScreenConfig();
        var recentHistory = HistoryFor(origin)
            .TakeLast(6)
            .Select(m => $"{(m.Role == ChatRole.Front ? "窓口" : "相手")}: {m.Text}")
            .ToList();
        try
        {
            var reply = await _runner.ComposeFrontReportAsync(
                new FrontReportRequest(
                    kind, new ConversationContext(origin.Clone(), channel),
                    frameworkTitle, materialText, recentHistory, fallbackText),
                cancellationToken);
            if (reply is null || string.IsNullOrWhiteSpace(reply.Text))
            {
                return fallbackText;
            }
            if (reply.Usage.InputTokens > 0 || reply.Usage.OutputTokens > 0
                || reply.Usage.TotalTokens > 0)
            {
                _engine.State.AddUsage(reply.Usage);
            }
            return reply.Text.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.LogForDiagnostics(
                $"配達文の生成に失敗したため、決定的な報告文で配達します: {ex.Message}");
            return fallbackText;
        }
    }

    /// <summary>
    /// 送信箱へ入れ、会話履歴へも窓口発言として一度だけ記録する。
    /// 履歴記録を配達より先に行うことで、画面では即時に見え、
    /// 外部配達が失敗・再送されても履歴は二重にならない。
    /// </summary>
    private OutboxMessage EnqueueOutboxWithHistory(
        OutboxMessage message, ConversationOrigin origin)
    {
        var (stored, _) = MailboxState.EnqueueOutbox(_engine.State, message);
        if (!stored.HistoryRecorded)
        {
            AppendChatMessage(
                _engine.State, ChatRole.Front, stored.Text, origin);
            stored.HistoryRecorded = true;
        }
        return stored;
    }

    private TaskCompletionSource<FrontDeskTurnResult> RegisterCompletion(
        InboxEvent item)
    {
        lock (_stateLock)
        {
            if (!_completions.TryGetValue(item.Id, out var completion))
            {
                completion = new TaskCompletionSource<FrontDeskTurnResult>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _completions[item.Id] = completion;
            }
            return completion;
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
        _engine.State.LastUpdatedAt = DateTimeOffset.Now;
        if (_persistAsync is null)
        {
            return StateSaveResult.Saved;
        }
        try
        {
            return await _persistAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.LogForDiagnostics(
                $"受信箱・送信箱の状態保存に失敗しました: {ex.Message}");
            return StateSaveResult.Failed;
        }
    }

    // 手動で受信箱を処理するテストでは、背景ワーカーとの競合を避ける。
    internal bool UseBackgroundWorker { get; init; } = true;

    private void StartWorker()
    {
        if (!UseBackgroundWorker)
        {
            return;
        }
        _lifetime.Start(RunWorkerAsync);
        SignalWorker();
    }

    /// <summary>
    /// 再試行期限と新規投入を拾う背景ワーカー。処理本体は
    /// ProcessPendingAsync の単一排他を通るため、画面送信等と競合しない。
    /// </summary>
    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await ProcessPendingAsync(cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _engine.LogForDiagnostics(
                    $"受信箱・送信箱ワーカーでエラーが発生しました: {ex.Message}");
            }
            try
            {
                await _workerSignal.WaitAsync(
                    TimeSpan.FromSeconds(1), cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private void SignalWorker()
    {
        try
        {
            if (_workerSignal.CurrentCount == 0)
            {
                _workerSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // 既に起床予約済み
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
