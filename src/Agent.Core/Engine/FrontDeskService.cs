using Agent.Core.Models;

namespace Agent.Core.Engine;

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
/// 会話層（Issue #33）。入口アダプタ（画面チャット／将来の社内チャットCLI・
/// メール等）と作業層（枠組み・プランナー・ワーカー）の間に立ち、
/// 会話で受けた依頼を枠組みツール経由で作業へ渡し、進捗と確認待ちを
/// 依頼を受けた入口へ返す。
///
/// - セッションと会話履歴は入口・相手ごとに分けて文脈を混ぜない。
///   人格と共有ナレッジは共通で、使えるツールだけ入口設定で絞る
/// - 発信者の許可リストはここでコードとして強制する。外部からの依頼は
///   上司の指示と同格に扱わない
/// - 枠組みを作った入口・相手（出所）を記録し、達成・確認待ち・エラー停止の
///   タイミングで報告文を出所の入口へ配達する。Windows 画面はデバッグ・
///   観測用であり、本番の報告先は入口ごとに変わる
///
/// 状態への作用は窓口セッションの関数ツールが IFrontDeskActions ブリッジ
/// 経由でエンジン／状態ストアを通して行うため、このサービス自体は作用の
/// 解釈も適用もしない。エンジンがサイクル実行中でも会話は使える。
/// </summary>
public sealed class FrontDeskService
{
    /// <summary>会話履歴の保持上限（全会話合計の件数）。古いものから落とす。</summary>
    public const int MaxChatHistoryMessages = 200;

    private readonly IAgentRunner _runner;
    private readonly GoalCycleEngine _engine;
    private readonly FrontDeskActionBridge? _bridge;
    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly Dictionary<string, IConversationAdapter> _adapters = new(
        StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _deliveredKeys = new();
    private readonly object _deliveryLock = new();

    public FrontDeskService(
        IAgentRunner runner, GoalCycleEngine engine,
        FrontDeskActionBridge? bridge = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _bridge = bridge;

        // 完了イベントの配達: 達成・確認待ちはサイクル報告から、
        // エラー停止はループ失敗から拾う（毎サイクルは配達しない）
        _engine.ReportProduced += report => _ = DeliverCycleReportAsync(report);
        _engine.LoopFailed += message => _ = DeliverLoopErrorAsync(message);
    }

    /// <summary>報告が配達されたときに発行する（画面の即時表示と状態保存用）。</summary>
    public event Action<DeliveredReport>? ReportDelivered;

    /// <summary>入口アダプタを登録する（同じ入口 Id は置き換える）。</summary>
    public void RegisterAdapter(IConversationAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        lock (_deliveryLock)
        {
            _adapters[adapter.ChannelId] = adapter;
        }
    }

    /// <summary>登録済みアダプタの一覧。</summary>
    public IReadOnlyList<IConversationAdapter> Adapters
    {
        get
        {
            lock (_deliveryLock)
            {
                return _adapters.Values.ToList();
            }
        }
    }

    /// <summary>
    /// 指定会話（入口＋相手）の履歴だけを取り出す。旧 state.json の履歴
    /// （入口未記録）は画面チャットの会話として扱う。
    /// </summary>
    public IReadOnlyList<ChatMessageRecord> HistoryFor(ConversationOrigin origin) =>
        _engine.State.ChatHistory
            .Where(m => m.Origin.ConversationKey == origin.ConversationKey)
            .ToList();

    /// <summary>
    /// 画面チャット（上司役）の発話を1ターン処理する（従来の口）。
    /// </summary>
    public Task<FrontDeskTurnResult> SendAsync(
        string userText, CancellationToken cancellationToken = default) =>
        SendAsync(ConversationOrigin.Screen(), userText, cancellationToken);

    /// <summary>
    /// 指定入口・相手の発話を1ターン処理する。発話と返答は出所付きで
    /// 状態の会話履歴へ残す。未登録の入口、許可リスト外の発信者は
    /// 会話層で弾き、窓口セッションへは渡さない。
    /// </summary>
    public async Task<FrontDeskTurnResult> SendAsync(
        ConversationOrigin origin, string userText,
        CancellationToken cancellationToken = default)
    {
        var text = userText.Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("発話が空です。", nameof(userText));
        }
        var channel = ConversationChannels.Resolve(_engine.State, origin.ChannelId)
                      ?? throw new InvalidOperationException(
                          $"未登録の会話入口です: {origin.ChannelId}" +
                          "（入口設定を登録してから使ってください）");
        if (!channel.IsSenderAllowed(origin.ParticipantId))
        {
            throw new InvalidOperationException(
                $"入口『{channel.DisplayName}』では発信者 {origin.ParticipantId} は" +
                "許可リストに無いため、依頼を受け付けません。");
        }
        var conversation = new ConversationContext(origin.Clone(), channel);

        await _turnLock.WaitAsync(cancellationToken);
        try
        {
            var state = _engine.State;
            var activeBefore = state.ActiveFramework;
            var pendingBefore = activeBefore?.PendingAttentionCycleNumber;
            var instructionsBefore = activeBefore?.SupervisorInstructions.Count ?? 0;
            var frameworksBefore = state.Frameworks.Count;
            var activeIdBefore = state.ActiveFrameworkId;
            AppendChatMessage(state, ChatRole.Supervisor, text, origin);

            // このターンで作る枠組みへ出所を記録できるよう、ブリッジへ渡す
            if (_bridge is not null)
            {
                _bridge.CurrentOrigin = origin.Clone();
            }
            FrontDeskReply reply;
            try
            {
                reply = await _runner.ChatWithFrontDeskAsync(
                    state, text, _engine.Phase, _engine.RunState, _engine.LoopError,
                    conversation, cancellationToken);
            }
            finally
            {
                if (_bridge is not null)
                {
                    _bridge.CurrentOrigin = null;
                }
            }
            var totalUsage = reply.Usage;
            var replyText = reply.Text;

            // 状態の変化から、このターンで起きた作用を検出する（画面の再表示用）
            CycleReport? respondedReport = null;
            SupervisorResponseKind? applied = null;
            if (pendingBefore is { } cycleNumber
                && activeBefore is not null
                && activeBefore.PendingAttentionCycleNumber is null)
            {
                respondedReport = activeBefore.Reports
                    .FirstOrDefault(r => r.CycleNumber == cycleNumber);
                applied = respondedReport?.SupervisorResponses.LastOrDefault()?.Kind;
            }
            var instructionRecorded =
                (state.ActiveFramework?.SupervisorInstructions.Count ?? 0) > instructionsBefore;
            var frameworkChanged = state.Frameworks.Count != frameworksBefore
                                   || state.ActiveFrameworkId != activeIdBefore;

            // チャットの消費トークンも全体の累計へ反映する（サイクル外の消費も漏らさない。
            // 窓口は枠組み横断のため、枠組み単位の累計には積まない）
            if (totalUsage.InputTokens > 0 || totalUsage.OutputTokens > 0 || totalUsage.TotalTokens > 0)
            {
                state.AddUsage(totalUsage);
            }

            AppendChatMessage(state, ChatRole.Front, replyText, origin);
            return new FrontDeskTurnResult(
                replyText, applied, respondedReport, instructionRecorded, frameworkChanged,
                totalUsage.Normalized());
        }
        finally
        {
            _turnLock.Release();
        }
    }

    /// <summary>
    /// 登録済みアダプタの新着を拾って会話層へ渡し、返答を同じ入口へ投稿する。
    /// 定期ポーリング型アダプタ（段階3のCLIアダプタ）用の受け皿で、
    /// 呼び出し側（常駐ループ側）が周期的に呼ぶ。許可リスト外の発信は
    /// 記録だけして返答しない。処理した件数を返す。
    /// </summary>
    public async Task<int> PollAdaptersAsync(
        CancellationToken cancellationToken = default)
    {
        var processed = 0;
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
                try
                {
                    var result = await SendAsync(origin, message.Text, cancellationToken);
                    await adapter.PostAsync(
                        message.ParticipantId, result.ReplyText, cancellationToken);
                    processed++;
                }
                catch (InvalidOperationException ex)
                {
                    // 未登録入口・許可リスト外は受け付けず、記録だけ残す
                    _engine.LogForDiagnostics(
                        $"入口『{adapter.ChannelId}』の発信を受け付けませんでした: {ex.Message}");
                }
            }
        }
        return processed;
    }

    /// <summary>
    /// サイクル報告から配達要否を判定して配達する。
    /// 粒度は「完了（達成）＋確認待ち＋エラー」で、通常サイクルは配達しない。
    /// </summary>
    public async Task DeliverCycleReportAsync(
        CycleReport report, CancellationToken cancellationToken = default)
    {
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
        var key = $"report:{framework?.Id ?? "?"}:{report.CycleNumber}:{kind}";
        if (!TryMarkDelivered(key))
        {
            return;
        }
        var headline = kind == ReportDeliveryKind.Completed
            ? framework?.ScheduleId is not null
                ? "定時実行の今回分が完了しました。"
                : "依頼の作業が完了しました。"
            : "確認をお願いしたい事項があります。";
        var fallback = framework is not null
            ? headline + "\n" + FrameworkReportSummary.Build(framework, report)
            : headline + $"\n- サイクル #{report.CycleNumber}『{report.ShortTermGoalTitle}』" +
              $"\n- 完了内容: {report.CompletedSummary}";
        // 窓口に会話の文脈へ合う報告文を書かせる（Issue #38）。
        // 材料は申し送り（無ければ作業概要）と成果物の所在・確認理由
        var material = new List<string> { headline };
        material.Add(string.IsNullOrWhiteSpace(report.FrontDeskHandover)
            ? report.CompletedSummary
            : report.FrontDeskHandover);
        var evidence = report.VerificationEvidence
            .Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        if (evidence.Count > 0)
        {
            material.Add("成果物の所在: " + string.Join("／", evidence));
        }
        if (report.NeedsSupervisorAttention
            && !string.IsNullOrWhiteSpace(report.EscalationReason))
        {
            material.Add($"確認をお願いしたい理由: {report.EscalationReason}");
            if (!string.IsNullOrWhiteSpace(report.LongTermGoalChangeProposal))
            {
                material.Add($"長期ゴールの変更提案: {report.LongTermGoalChangeProposal}");
            }
        }
        var text = await ComposeReportTextAsync(
            kind.Value, origin, framework?.Goal.Title,
            string.Join("\n", material.Where(m => !string.IsNullOrWhiteSpace(m))),
            fallback, cancellationToken);
        await DeliverAsync(
            new DeliveredReport(kind.Value, origin, text, framework, report),
            cancellationToken);
    }

    /// <summary>常駐ループのエラー停止を、アクティブ枠組みの出所（無ければ画面）へ配達する。</summary>
    public async Task DeliverLoopErrorAsync(
        string message, CancellationToken cancellationToken = default)
    {
        var framework = _engine.State.ActiveFramework;
        var origin = framework?.Origin?.Clone() ?? ConversationOrigin.Screen();
        // 同じエラーの二重配達は防ぐが、再開後の再発は別件として配達する
        var key = $"loop-error:{DateTimeOffset.Now:yyyyMMddHHmmss}:{message}";
        if (!TryMarkDelivered(key))
        {
            return;
        }
        var fallback = "エラーで停止しました。\n" +
                       $"- 理由: {message}\n" +
                       "- 次にやること: 窓口で再開を指示するとループを再起動します" +
                       "（一時停止中だった場合は停止したままです）。";
        var text = await ComposeReportTextAsync(
            ReportDeliveryKind.LoopError, origin, framework?.Goal.Title,
            $"エラーで停止しました。理由: {message}。" +
            "窓口で再開を指示するとループを再起動します" +
            "（一時停止中だった場合は停止したままです）。",
            fallback, cancellationToken);
        await DeliverAsync(
            new DeliveredReport(
                ReportDeliveryKind.LoopError, origin, text, framework, null),
            cancellationToken);
    }

    /// <summary>
    /// 報告文を出所の会話履歴へ窓口の発言として追加し、登録済みアダプタが
    /// あればその入口へ投稿する。アダプタ未登録の入口でも履歴には残るため、
    /// 後からその会話を開けば読める。配達失敗で作業層は止めない。
    /// </summary>
    /// <summary>配達済みとして記録する。既に配達済みなら false（二重配達と
    /// 配達文生成の二重実行を防ぐため、生成の前に判定する）。</summary>
    private bool TryMarkDelivered(string dedupKey)
    {
        lock (_deliveryLock)
        {
            return _deliveredKeys.Add(dedupKey);
        }
    }

    /// <summary>
    /// 配達文を窓口に書かせる（Issue #38）。材料は申し送り等の報告材料と、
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

    private async Task DeliverAsync(
        DeliveredReport delivered, CancellationToken cancellationToken)
    {
        AppendChatMessage(
            _engine.State, ChatRole.Front, delivered.Text, delivered.Origin);
        IConversationAdapter? adapter;
        lock (_deliveryLock)
        {
            _adapters.TryGetValue(delivered.Origin.ChannelId, out adapter);
        }
        if (adapter is not null)
        {
            try
            {
                await adapter.PostAsync(
                    delivered.Origin.ParticipantId, delivered.Text, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _engine.LogForDiagnostics(
                    $"入口『{delivered.Origin.ChannelId}』への報告配達に失敗しました" +
                    $"（会話履歴には残っています）: {ex.Message}");
            }
        }
        try
        {
            ReportDelivered?.Invoke(delivered);
        }
        catch
        {
            // 画面表示側の失敗で配達自体は止めない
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
