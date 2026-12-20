using System.ComponentModel;
using System.Text.Json;
using Agent.Core.Engine;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.State;
using Agent.Core.Tools;

namespace Agent.App;

public partial class MainWindow : System.Windows.Window
{
    private readonly AgentSettings _settings = new();
    private readonly AgentStateStore _store;
    private readonly AgentState _state = new();
    private readonly ToolSetup _toolSetup;
    private readonly KnowledgeStore _knowledge;
    private bool _knowledgeCurating;
    private readonly GoalCycleEngine _engine;
    private readonly FrontDeskService _frontDesk;
    private readonly string _runnerName;
    private bool _chatSending;
    // 窓口チャットのライブ更新用（Issue #28）: 応答待ちプレースホルダの状態。
    // プレースホルダは画面だけの表示で、状態ストアの会話履歴には保存しない
    private bool _chatPlaceholderVisible;
    private DateTimeOffset _chatPendingStartedAt;
    private string? _chatPendingToolName;
    private bool _refreshingFrameworkCombo;
    private System.Windows.Controls.TreeViewItem? _activeFrameworkNode;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private bool _exitRequested;
    private bool _stateCorrupted;
    private bool _stateRestored;
    // 設定タブの対象フォルダ編集（folders.json の生項目。保存しても反映は再起動後）
    private readonly System.Collections.ObjectModel.ObservableCollection<FolderEditItem>
        _folderEditItems = new();

    // ライブ更新用: 実行中サイクルの状態と、ツリー上の「実行中」ノードの参照
    private readonly System.Windows.Threading.DispatcherTimer _elapsedTimer;
    private int _liveCycleNumber;
    private CyclePhase? _livePhase;
    private int? _liveAttemptNumber;
    private string? _liveGoalTitle;
    private int _liveStepCount;
    private string? _liveCompactionNote;
    private DateTimeOffset? _liveCycleStartedAt;
    private bool _liveCycleActive;
    private System.Windows.Controls.TreeViewItem? _liveReportNode;
    private readonly Dictionary<int, System.Windows.Controls.TreeViewItem> _liveAttemptNodes = new();
    // ライブ更新用: 実行中サイクルのフェーズ記録（到着順）と、表示済み件数・実行フェーズのノード対応
    private readonly List<PhaseRecord> _livePhaseRecords = new();
    private readonly Dictionary<int, System.Windows.Controls.TreeViewItem> _livePhaseNodesByAttempt = new();
    private int _livePhaseDisplayedCount;

    public MainWindow()
    {
        InitializeComponent();

        _store = new AgentStateStore(_settings.StateFilePath);
        // ツール台帳（tools.json）を読み込む。検証は OnLoaded で非同期に行い、
        // ランナーは実行時点の検証結果を参照する（検証OKなツールだけが渡る）
        _toolSetup = ToolSetup.Load();
        // 共有ナレッジ（Issue #25）: 枠組み横断の知識ストア。ランナーと画面で
        // 同じ実体を共有し、配布・書き込み・整理・表示を一貫させる
        _knowledge = new KnowledgeStore(_settings.ResolvedKnowledgeRoot);
        // 選択中プロバイダ（Azure 既定／Meta）の設定が揃っていれば MAF 実装、
        // 無ければダミーにフォールバックする。Meta 選択時のキー欠落等は
        // ModelConfigurationError としてランナー名に表示し、黙ってダミーで
        // 動いている状態に気づけるようにする（Issue #46）
        IAgentRunner runner = _settings.HasModelConfiguration
            ? new MafAgentRunner(_settings, toolSetup: _toolSetup, knowledgeStore: _knowledge)
            : new DummyAgentRunner(_knowledge, _settings.LogDirectory);
        if (runner is MafAgentRunner mafRunner)
        {
            // プランナーの継続セッションの診断（復元失敗・単発フォールバック等）を画面にも出す
            mafRunner.DiagnosticLog += message => Dispatcher.Invoke(
                () => StatusText.Text = $"状態: {message}");
        }
        _runnerName = runner is MafAgentRunner
            ? _settings.ResolvedModelProvider == ModelProvider.MetaModelApi
                ? $"MAF（Meta Model API / {_settings.ResolvedMetaModel}）"
                : "MAF（Azure OpenAI）"
            : _settings.ModelConfigurationError is { } configurationError
                ? $"ダミー（設定エラー: {configurationError}）"
                : "ダミー";
        _engine = new GoalCycleEngine(
            runner, _state, _settings.ResolvedMaxFeasibilityRounds,
            stagnationCycleLimit: _settings.ResolvedStagnationCycleLimit,
            frameworksRoot: _settings.ResolvedFrameworksRoot);
        // 窓口の枠組みツール（Phase C）: 状態への作用はブリッジ経由でエンジン／
        // 状態ストアを通す。ランナーへ作用先として設定し、窓口セッションの
        // 関数ツール（MAF）／ダミーのツール相当経路から使えるようにする
        var frontActions = new FrontDeskActionBridge(
            _engine, runner, _settings.ResolvedWorkFolders.Summary);
        if (runner is MafAgentRunner maf)
        {
            maf.FrontDeskActions = frontActions;
        }
        else if (runner is DummyAgentRunner dummy)
        {
            dummy.FrontDeskActions = frontActions;
        }
        // 会話層（Phase C、汎用化は Issue #33）: 入口アダプタと作業層の仲介役。
        // 画面チャットは入口の1実装（デバッグ・観測用）として登録し、
        // 完了・確認待ち・エラー時の報告は依頼を受けた入口へ配達される
        _frontDesk = new FrontDeskService(runner, _engine, frontActions);
        _frontDesk.RegisterAdapter(new ScreenConversationAdapter(
            (_, _) => Dispatcher.BeginInvoke(RefreshChatList)));
        _frontDesk.ReportDelivered += delivered => Dispatcher.BeginInvoke(async () =>
        {
            RefreshChatList();
            StatusText.Text = delivered.Kind switch
            {
                ReportDeliveryKind.Completed =>
                    $"状態: 『{delivered.Framework?.Goal.Title}』が完了し、窓口へ報告しました",
                ReportDeliveryKind.AttentionRequired =>
                    $"状態: 確認待ち - {delivered.Report?.EscalationReason}",
                _ => StatusText.Text,
            };
            await SaveStateAsync();
        });
        // 窓口チャットのライブ更新: ツール呼び出し中であることをプレースホルダへ反映する
        runner.FrontDeskToolCalled += info => Dispatcher.BeginInvoke(
            () => OnFrontDeskToolCalled(info));
        _engine.ReportProduced += OnReportProduced;
        _engine.Log += message => Dispatcher.Invoke(
            () => StatusText.Text = $"状態: {message}");
        // ライブ更新: フェーズ遷移・ステップ記録・トークン途中経過を即時反映する
        _engine.PhaseChanged += info => Dispatcher.BeginInvoke(() => OnPhaseChanged(info));
        _engine.StepRecorded += info => Dispatcher.BeginInvoke(() => OnLiveStepRecorded(info));
        _engine.PhaseRecorded += info => Dispatcher.BeginInvoke(() => OnPhaseRecorded(info));
        _engine.TokenUsageUpdated += info => Dispatcher.BeginInvoke(() => OnTokenUsageProgress(info));
        _engine.CompactionRecorded += info => Dispatcher.BeginInvoke(() => OnCompactionRecorded(info));
        // 枠組みの登録簿が変わったら（窓口ツール・画面操作のどちらでも）一覧と表示を揃える
        _engine.FrameworkChanged += () => Dispatcher.BeginInvoke(RefreshFrameworkViews);
        // 定時実行の発火・キュー変化をスケジュールタブへ反映し、状態へ保存する
        // （発火済み予定時刻と実行キューは再起動後も引き継ぐ。Issue #32）
        _engine.ScheduleChanged += () => Dispatcher.BeginInvoke(async () =>
        {
            RefreshScheduleViews();
            await SaveStateAsync();
        });
        // 常駐ループの稼働状態（Issue #31）: 開始ボタンは無く、状態表示とトレイで
        // 「動いている／なぜ止まっているか」が分かるようにする。制御は窓口経由
        _engine.RunStateChanged += _ => Dispatcher.BeginInvoke(UpdateRunStateText);
        _engine.LoopFailed += message => Dispatcher.BeginInvoke(() =>
        {
            UpdateRunStateText();
            StatusText.Text = $"状態: エラーで停止しました - {message}" +
                              "（窓口チャットで再開を指示すると再起動します）";
            _trayIcon?.ShowBalloonTip(5000, "エラーで停止しました",
                $"{message}（窓口チャットで再開を指示してください）",
                System.Windows.Forms.ToolTipIcon.Error);
        });
        // 共有ナレッジの配布を「直近の配布」一覧へ流す（どの役割に何が渡ったかの可視化）
        _engine.KnowledgeDistributed += info => Dispatcher.BeginInvoke(
            () => OnKnowledgeDistributed(info));
        // 経過時間の定期更新（イベントが無い間も固まって見えないようにする）
        _elapsedTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _elapsedTimer.Tick += (_, _) =>
        {
            if (_liveCycleActive)
            {
                UpdateLiveStatusText();
            }
            if (_chatPlaceholderVisible)
            {
                UpdateChatPlaceholder();
            }
        };
        // 窓口チャットはサイクル停止中も使うため、タイマーは常時回す
        // （Tick 側で表示対象が無い場合は何もしない）
        _elapsedTimer.Start();

        // トレイ常駐の土台: 最小化=トレイ格納、閉じる=確認ダイアログを経て
        // 完全終了（Window_Closing）。トレイメニューからの終了も維持する
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Windows Autonomous Agent",
            Visible = true,
        };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("開く", null, (_, _) => ShowFromTray());
        menu.Items.Add("終了", null, (_, _) => ExitApp());
        StateChanged += Window_StateChanged;
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();

        // 設定タブ: 対象フォルダ編集の初期値と現在の設定表示
        InitializeFolderEditor();
        RefreshSettingsTab();

        Loaded += OnLoaded;
    }

    /// <summary>起動時に前回の状態を復元する。壊れていても新規状態で起動し、落とさない。</summary>
    private async void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        // ツールの起動時検証（存在チェック＋バージョン確認）。失敗しても起動は継続する
        try
        {
            await _toolSetup.ValidateAsync();
        }
        catch (Exception ex)
        {
            ToolsStatusText.Text = $"ツール: 検証に失敗しました - {ex.Message}";
        }
        RefreshToolsStatus();

        string? loadError = null;
        try
        {
            var loaded = await _store.LoadAsync();
            CopyStateInto(_state, loaded);
            _stateRestored = loaded.Frameworks.Count > 0;
        }
        catch (JsonException)
        {
            // 状態ファイルが壊れている場合は新規状態のまま起動する
            _stateCorrupted = true;
        }
        catch (Exception ex)
        {
            loadError = ex.Message;
        }
        RefreshFromState();
        if (loadError is not null)
        {
            StatusText.Text = $"状態: 状態ファイルの読み込みに失敗しました（新規状態で起動） - {loadError}";
        }
        // 常駐ループを開始する（Issue #31）。未完了ゴールがあれば自動で回り、
        // 無ければ待機するだけ。一時停止中だった場合は停止したままになる
        _engine.StartLoop();
        UpdateRunStateText();
    }

    private static void CopyStateInto(AgentState target, AgentState source)
    {
        target.Frameworks.Clear();
        target.Frameworks.AddRange(source.Frameworks);
        target.ActiveFrameworkId = source.ActiveFrameworkId;
        target.TotalInputTokens = source.TotalInputTokens;
        target.TotalOutputTokens = source.TotalOutputTokens;
        target.TotalTokens = source.TotalTokens;
        target.TotalCachedReadTokens = source.TotalCachedReadTokens;
        target.TotalCacheWriteTokens = source.TotalCacheWriteTokens;
        target.ChatHistory.Clear();
        target.ChatHistory.AddRange(source.ChatHistory);
        target.ConversationChannels.Clear();
        target.ConversationChannels.AddRange(source.ConversationChannels);
        target.IsPaused = source.IsPaused;
        target.Schedules.Clear();
        target.Schedules.AddRange(source.Schedules);
        target.ScheduleQueue.Clear();
        target.ScheduleQueue.AddRange(source.ScheduleQueue);
        target.LastUpdatedAt = source.LastUpdatedAt;
    }

    /// <summary>アクティブな枠組み（無ければ null）。画面の報告・ツリーはこれを表示する。</summary>
    private GoalFramework? ActiveFw => _state.ActiveFramework;

    /// <summary>復元した状態を画面に反映する（枠組み一覧、報告履歴、復元した旨の表示）。</summary>
    private void RefreshFromState()
    {
        RefreshFrameworkCombo();
        RefreshReportsList();
        RefreshGoalTree();
        RefreshScheduleViews();
        RefreshChatList();
        RefreshKnowledgeList();
        UpdateTokenUsageDisplay();
        UpdateTrayText();

        if (_engine.IsAwaitingSupervisorResponse && _engine.PendingAttentionReport is { } pending)
        {
            // 確認待ちのまま再起動した場合も、確認待ち状態を引き継いで表示する
            StatusText.Text = $"状態: 確認待ち - {pending.EscalationReason}";
            SelectReport(pending);
        }
        else
        {
            StatusText.Text = _stateCorrupted
                ? "状態: 状態ファイルが壊れていたため、新規状態で起動しました"
                : _stateRestored
                    ? $"状態: 前回の状態を復元しました（枠組み {_state.Frameworks.Count} 件、アクティブな枠組みの完了サイクル {ActiveFw?.CycleCount ?? 0} 件、最終更新 {_state.LastUpdatedAt:yyyy/MM/dd HH:mm}）／ ランナー: {_runnerName}"
                    : $"状態: ゴール未登録（窓口チャットか「ゴール追加」で登録すると自動で作業が始まります）／ ランナー: {_runnerName}";
        }
        UpdateRunStateText();
    }

    /// <summary>
    /// 稼働状態の表示をエンジンの現在値へ揃える（Issue #31）。開始ボタンは無く、
    /// 一時停止中／待機中／稼働中／確認待ち／エラー停止はここで分かる。
    /// トレイのツールチップにも同じ状態を反映する。
    /// </summary>
    private void UpdateRunStateText()
    {
        var label = FrontStatusSnapshot.RunStateLabel(_engine.RunState);
        RunStateText.Text = _engine.RunState == EngineRunState.Error
                            && _engine.LoopError is { } error
            ? $"稼働状態: {label}（{error}）"
            : $"稼働状態: {label}";
        UpdateTrayText();
    }

    /// <summary>枠組みコンボの1行分。表示文字列は都度組み立てる（状態変化を反映するため）。</summary>
    private sealed class FrameworkListItem
    {
        private readonly Func<string> _display;
        public FrameworkListItem(GoalFramework framework, Func<string> display)
        {
            Framework = framework;
            _display = display;
        }
        public GoalFramework Framework { get; }
        public override string ToString() => _display();
    }

    private string FormatFrameworkLine(GoalFramework framework)
    {
        var activeMark = _state.ActiveFrameworkId == framework.Id ? "【作業中】" : string.Empty;
        var pendingMark = framework.PendingAttentionReport is not null ? "／確認待ちあり" : string.Empty;
        return $"{activeMark}『{framework.Goal.Title}』（v{framework.Goal.Version}／" +
               $"{FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}／" +
               $"完了サイクル {framework.CycleCount}{pendingMark}）";
    }

    /// <summary>枠組み一覧コンボを登録簿へ揃え、アクティブな枠組みを選択状態にする。</summary>
    private void RefreshFrameworkCombo()
    {
        _refreshingFrameworkCombo = true;
        try
        {
            FrameworkCombo.Items.Clear();
            foreach (var framework in _state.Frameworks)
            {
                FrameworkCombo.Items.Add(new FrameworkListItem(
                    framework, () => FormatFrameworkLine(framework)));
            }
            FrameworkCombo.SelectedItem = FrameworkCombo.Items
                .OfType<FrameworkListItem>()
                .FirstOrDefault(item => item.Framework.Id == _state.ActiveFrameworkId);
            var hasSelection = FrameworkCombo.SelectedItem is not null;
            SwitchFrameworkButton.IsEnabled = hasSelection;
            ArchiveFrameworkButton.IsEnabled = hasSelection;
        }
        finally
        {
            _refreshingFrameworkCombo = false;
        }
    }

    /// <summary>報告リストをアクティブな枠組みの報告へ揃える（切り替え時に混ざらない）。</summary>
    private void RefreshReportsList()
    {
        ReportsList.Items.Clear();
        if (ActiveFw is { } framework)
        {
            foreach (var report in framework.Reports)
            {
                ReportsList.Items.Insert(0, new ReportListItem(report, () => FormatReportLine(report)));
            }
        }
        DetailText.Text = "報告を選択すると詳細が表示されます。";
        UpdateResponseButtons(null);
    }

    /// <summary>
    /// 定時実行スケジュール一覧と実行キューを現在の状態へ揃える（Issue #32）。
    /// 次回発火時刻・実行中／実行待ち／次回待ちが分かる形にする。
    /// </summary>
    private void RefreshScheduleViews()
    {
        var now = _engine.Now;
        ScheduleList.Items.Clear();
        if (_state.Schedules.Count == 0)
        {
            ScheduleList.Items.Add("（まだ登録なし。窓口チャットで「月曜9時に◯◯して」と頼んでください）");
        }
        foreach (var schedule in _state.Schedules)
        {
            var framework = _state.FindFramework(schedule.FrameworkId);
            var title = framework?.Goal.Title ?? schedule.FrameworkId;
            var status = !schedule.Enabled
                ? schedule.CancelledAt is not null ? "取消済み" : "無効（一回限り実行済み等）"
                : framework?.CurrentScheduleRunNumber is { } runNumber
                    ? $"第{runNumber}回を実行中"
                    : _state.ScheduleQueue.Any(q => q.ScheduleId == schedule.Id)
                        ? "発火済み・実行待ち"
                        : "次回待ち";
            var next = ScheduleCalculator.NextFireAt(schedule, now);
            var nextNote = next is { } nextAt
                ? $"／次回発火 {nextAt:yyyy/MM/dd}({ScheduleCalculator.DayLabel(nextAt.DayOfWeek)}) {nextAt:HH:mm}"
                : string.Empty;
            var runNote = framework is { ScheduleRunCount: > 0 }
                ? $"／通算 {framework.ScheduleRunCount} 回実行"
                : string.Empty;
            ScheduleList.Items.Add(
                $"『{title}』（{ScheduleCalculator.Describe(schedule)}／{status}{nextNote}{runNote}）");
        }
        ScheduleQueueList.Items.Clear();
        if (_state.ScheduleQueue.Count == 0)
        {
            ScheduleQueueList.Items.Add("（空）");
        }
        foreach (var (item, index) in _state.ScheduleQueue.Select((q, i) => (q, i)))
        {
            var title = _state.FindFramework(item.FrameworkId)?.Goal.Title ?? item.FrameworkId;
            ScheduleQueueList.Items.Add(
                $"{index + 1}. 『{title}』（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm} に発火、順番待ち）");
        }
    }

    /// <summary>登録簿が変わったときの共通再表示（一覧・報告・ツリー・トークン・トレイ）。</summary>
    private void RefreshFrameworkViews()
    {
        RefreshFrameworkCombo();
        RefreshReportsList();
        RefreshGoalTree();
        RefreshScheduleViews();
        UpdateTokenUsageDisplay();
        UpdateTrayText();
        if (_engine.PendingAttentionReport is { } pending)
        {
            SelectReport(pending);
        }
    }

    private async void SwitchFrameworkButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_refreshingFrameworkCombo
            || FrameworkCombo.SelectedItem is not FrameworkListItem item)
        {
            return;
        }
        try
        {
            var framework = await _engine.SwitchFrameworkAsync(item.Framework.Id);
            StatusText.Text = $"状態: アクティブな枠組みを『{framework.Goal.Title}』へ切り替えました";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: 切り替えられませんでした - {ex.Message}";
        }
        RefreshFrameworkViews();
        await SaveStateAsync();
    }

    private async void ArchiveFrameworkButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_refreshingFrameworkCombo
            || FrameworkCombo.SelectedItem is not FrameworkListItem item)
        {
            return;
        }
        try
        {
            var framework = await _engine.ArchiveFrameworkAsync(item.Framework.Id);
            StatusText.Text = $"状態: 枠組み『{framework.Goal.Title}』をアーカイブしました（記録は残ります）";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: アーカイブできませんでした - {ex.Message}";
        }
        RefreshFrameworkViews();
        await SaveStateAsync();
    }

    private async void AddGoalButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var title = GoalTitleBox.Text.Trim();
        if (title.Length == 0)
        {
            StatusText.Text = "状態: 新しい長期ゴールのタイトルを入力してください";
            return;
        }
        var framework = _engine.AddFramework(
            title, null, null, ConversationOrigin.Screen());
        StatusText.Text = _state.ActiveFrameworkId == framework.Id
            ? $"状態: 新しい長期ゴール『{framework.Goal.Title}』を登録し、アクティブにしました" +
              (_engine.IsPaused
                  ? "（現在は一時停止中です。窓口チャットで再開を指示すると作業が始まります）"
                  : "（自動で作業が始まります。目的の深掘りは窓口チャットでどうぞ）")
            : $"状態: 新しい長期ゴール『{framework.Goal.Title}』を下書きとして登録しました" +
              "（切り替えると作業が始まります。目的の深掘りは窓口チャットでどうぞ）";
        RefreshFrameworkViews();
        await SaveStateAsync();
    }

    /// <summary>報告リストの1行分。表示文字列は都度組み立てる（確認待ち→対応済みの変化を反映するため）。</summary>
    private sealed class ReportListItem
    {
        private readonly Func<string> _display;
        public ReportListItem(CycleReport report, Func<string> display)
        {
            Report = report;
            _display = display;
        }
        public CycleReport Report { get; }
        public override string ToString() => _display();
    }

    private string FormatReportLine(CycleReport report)
    {
        var mark = report.CycleNumber == ActiveFw?.PendingAttentionCycleNumber
            ? "【確認待ち】"
            : report.SupervisorResponses.Count > 0
                ? "【対応済み】"
                : report.NeedsSupervisorAttention ? "【確認待ち】" : "【報告】";
        var cache = report.CachedReadTokens > 0 || report.CacheWriteTokens > 0
            ? $"（読 {report.CachedReadTokens:N0}／書 {report.CacheWriteTokens:N0}）"
            : string.Empty;
        var tokens = report.TotalTokens > 0
            ? $"（トークン 入力 {report.InputTokens:N0}{cache} / 出力 {report.OutputTokens:N0} / 合計 {report.TotalTokens:N0}）"
            : string.Empty;
        var scheduleMark = report.ScheduleRunNumber is { } runNumber
            ? $"【定時実行 第{runNumber}回】"
            : string.Empty;
        return $"#{report.CycleNumber} {mark}{scheduleMark} {report.ShortTermGoalTitle} - {report.CompletedSummary}{tokens}";
    }

    /// <summary>選択した報告の詳細テキスト（完了内容・方向確認と証拠・進捗・次案・変更提案・応答履歴・上司の介入）。</summary>
    private string FormatReportDetail(CycleReport report)
    {
        var lines = new List<string>
        {
            $"サイクル #{report.CycleNumber}（{report.StartedAt:yyyy/MM/dd HH:mm:ss} 〜 {report.FinishedAt:HH:mm:ss}）",
            $"結果: {report.Outcome} / {ReportDirectionLabel(report)}",
        };
        if (report.ScheduleRunNumber is { } scheduleRunNumber)
        {
            lines.Add($"定時実行: 第{scheduleRunNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）");
        }
        lines.AddRange(new[]
        {
            "",
            "■ 短期ゴール",
            report.ShortTermGoalTitle,
            "",
            "■ 完了内容",
            report.CompletedSummary,
            "",
        });
        if (!string.IsNullOrWhiteSpace(report.FrontDeskHandover))
        {
            lines.AddRange(new[]
            {
                "■ 窓口への申し送り（プランナー報告）",
                report.FrontDeskHandover,
                "",
            });
        }
        lines.AddRange(new[]
        {
            report.DirectionCheck is not null ? "■ 方向確認" : "■ 自己検証（旧形式）",
        });
        lines.AddRange(report.DirectionCheck is not null
            ? FormatDirectionLines(report.DirectionCheck)
            : FormatVerificationLines(
                report.VerificationItems, report.VerificationOpinions,
                report.VerificationAmbiguities, report.VerificationNotes));
        lines.Add("証拠（成果物の所在）:");
        lines.AddRange(report.VerificationEvidence.Select(e => $"- {e}"));
        if (report.CriteriaFeasibilityRecords.Count > 0)
        {
            lines.Add("");
            lines.Add("■ ゴールの実現可能性（申告と判断）");
            lines.AddRange(report.CriteriaFeasibilityRecords.SelectMany(FormatFeasibilityLines));
        }
        if (report.Attempts.Count > 1)
        {
            lines.Add("");
            lines.Add($"■ 試行履歴（{report.Attempts.Count} 回）");
            foreach (var attempt in report.Attempts)
            {
                lines.Add($"- {attempt.AttemptNumber}回目: {AttemptDirectionLabel(attempt)}");
                lines.AddRange(attempt.DirectionCheck is not null
                    ? FormatDirectionLines(attempt.DirectionCheck, "  ")
                    : FormatVerificationLines(
                        attempt.VerificationItems, attempt.VerificationOpinions,
                        attempt.VerificationAmbiguities, attempt.VerificationNotes, "  "));
                lines.AddRange(attempt.Steps.Select(s => $"  {FormatStepLine(s)}"));
            }
        }
        else if (report.Attempts.Count == 1 && report.Attempts[0].Steps.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 実行ステップ（ワーカーの動き）");
            lines.AddRange(report.Attempts[0].Steps.Select(FormatStepLine));
        }
        lines.Add("");
        lines.Add("■ 長期ゴールへの進捗");
        lines.Add(report.ProgressNote);
        if (report.RoadmapStepTitle is not null)
        {
            lines.Add($"紐づくロードマップステップ: {report.RoadmapStepTitle}");
        }
        if (report.RoadmapNote is not null)
        {
            lines.Add("");
            lines.Add("■ ロードマップ");
            lines.Add(report.RoadmapNote);
        }
        if (report.LongTermGoalAchieved)
        {
            lines.Add("");
            if (report.ScheduleRunNumber is { } achievedRunNumber)
            {
                lines.Add("■ 定時実行 今回分達成");
                lines.Add($"第{achievedRunNumber}回の全ステップが完了し、今回分の完了条件を満たしたため達成と判定しました。次回発火まで待機します。");
            }
            else
            {
                lines.Add("■ 長期ゴール達成");
                lines.Add("全ステップが完了し、長期ゴールの完了条件を満たしたため達成と判定しました。次のゴールが登録されるまで待機します。");
            }
        }
        lines.Add("");
        lines.Add("■ 次の短期ゴール案");
        lines.Add(report.NextProposal);
        if (report.LongTermGoalChangeProposal is not null)
        {
            lines.Add("");
            lines.Add("■ 長期ゴール変更提案");
            lines.Add(report.LongTermGoalChangeProposal);
            if (!string.IsNullOrWhiteSpace(report.ProposedGoalTitle))
            {
                lines.Add($"新しいタイトル案: {report.ProposedGoalTitle}");
            }
        }
        if (report.EscalationReason is not null)
        {
            lines.Add("");
            lines.Add("■ 確認事項");
            lines.Add(report.EscalationReason);
        }
        if (report.NoEscalationReason is not null)
        {
            lines.Add("");
            lines.Add("■ 相談しなかった理由");
            lines.Add(report.NoEscalationReason);
        }
        lines.Add("");
        lines.Add("■ トークン");
        lines.Add($"入力 {report.InputTokens:N0}（読 {report.CachedReadTokens:N0}／書 {report.CacheWriteTokens:N0}）" +
                  $" / 出力 {report.OutputTokens:N0} / 合計 {report.TotalTokens:N0}");
        if (report.Phases.Count > 0)
        {
            lines.Add("");
            lines.Add("■ フェーズ内訳（作業単位の消費）");
            foreach (var phase in report.Phases)
            {
                var attemptText = phase.AttemptNumber is { } n ? $"試行{n} " : string.Empty;
                lines.Add($"- {attemptText}{phase.Name}（{phase.Role}）{FormatPhaseDuration(phase.DurationMilliseconds)}" +
                          $" 入力 {phase.InputTokens:N0}（読 {phase.CachedReadTokens:N0}／書 {phase.CacheWriteTokens:N0}）" +
                          $" / 出力 {phase.OutputTokens:N0} / 合計 {phase.TotalTokens:N0}");
                if (!string.IsNullOrWhiteSpace(phase.Summary))
                {
                    lines.Add($"  {phase.Summary}");
                }
                if (phase.KnowledgeCategories.Count > 0)
                {
                    lines.Add($"  渡したナレッジ: {string.Join("、", phase.KnowledgeCategories)}");
                }
                lines.AddRange(FormatPhaseTimingLines(phase, "  "));
            }
            // 計測サマリー（Issue #42）: このサイクルの時間の使い道と、
            // 直近サイクル分の役割別平均・最大（LLM待ち）
            var cycleCalls = report.Phases.SelectMany(p => p.ApiCalls).ToList();
            if (cycleCalls.Count > 0)
            {
                lines.Add("");
                lines.Add("■ 計測サマリー（時間の内訳）");
                var llmWait = report.Phases.Sum(p => p.LlmWaitMilliseconds);
                var toolTime = report.Phases.Sum(p => p.ToolMilliseconds);
                var phaseTotal = report.Phases.Sum(p => p.DurationMilliseconds);
                var other = Math.Max(0, phaseTotal - llmWait - toolTime);
                lines.Add($"このサイクル: API呼び出し {cycleCalls.Count} 回／" +
                          $"LLM待ち {FormatPhaseDuration(llmWait)}／" +
                          $"ツール実行 {FormatPhaseDuration(toolTime)}／" +
                          $"その他 {FormatPhaseDuration(other)}");
                var recentCalls = (ActiveFw?.Reports ?? new List<CycleReport>())
                    .OrderByDescending(r => r.CycleNumber).Take(10)
                    .SelectMany(r => r.Phases).SelectMany(p => p.ApiCalls).ToList();
                foreach (var summary in TimingSummary.AggregateByRole(recentCalls))
                {
                    lines.Add($"- {summary.Role}: 直近{Math.Min(10, ActiveFw?.Reports.Count ?? 0)}サイクルで " +
                              $"{summary.CallCount} 回／LLM待ち 平均 {FormatPhaseDuration(summary.AverageDurationMilliseconds)}" +
                              $"・最大 {FormatPhaseDuration(summary.MaxDurationMilliseconds)}／" +
                              $"入力 平均 {summary.AverageInputTokens:N0} トークン／" +
                              $"リクエスト 平均 {summary.AverageRequestChars:N0} 文字");
                }
                lines.Add("詳細な計測ログ: logs フォルダの timing-*.jsonl（1行1呼び出し）");
            }
        }
        if (report.SupervisorResponses.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 上司役の応答履歴");
            lines.AddRange(report.SupervisorResponses.Select(r =>
                $"- {SupervisorResponseLabel(r.Kind)}（{r.RespondedAt:yyyy/MM/dd HH:mm}、{r.RespondedBy}）" +
                (string.IsNullOrWhiteSpace(r.Note) ? string.Empty : $": {r.Note}")));
        }
        // このサイクルの時間帯に記録された介入と、報告自体に残された介入記録
        var cycleInterventions = (ActiveFw?.Interventions ?? new List<SupervisorIntervention>())
            .Where(i => i.OccurredAt >= report.StartedAt && i.OccurredAt <= report.FinishedAt)
            .ToList();
        if (report.InterventionNote is not null || cycleInterventions.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 上司の介入");
            if (report.InterventionNote is not null)
            {
                lines.Add(report.InterventionNote);
            }
            lines.AddRange(cycleInterventions.Select(i =>
                $"- [{InterventionKindLabel(i.Kind)}] {i.Detail}（{i.OccurredAt:yyyy/MM/dd HH:mm:ss}）"));
        }
        // このサイクルで起きた文脈圧縮（全役割）。ワーカー分は試行のステップ列にも
        // マーカーとして出るが、ここでは規模感つきでまとめて見せる
        var cycleCompactions = (ActiveFw?.CompactionEvents ?? new List<CompactionEvent>())
            .Where(e => e.CycleNumber == report.CycleNumber)
            .OrderBy(e => e.OccurredAt)
            .ToList();
        if (cycleCompactions.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 文脈圧縮");
            lines.AddRange(cycleCompactions.Select(e => $"- {FormatCompactionLine(e)}"));
        }
        // このサイクルの時間帯に追記された枠組みメモ（Issue #44）
        var cycleNotes = (ActiveFw?.Notes ?? new List<FrameworkNote>())
            .Where(n => n.RecordedAt >= report.StartedAt && n.RecordedAt <= report.FinishedAt)
            .OrderBy(n => n.RecordedAt)
            .ToList();
        if (cycleNotes.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 枠組みメモ（このサイクルで追記）");
            lines.AddRange(cycleNotes.Select(n => $"- {FrameworkNotes.FormatLine(n)}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>介入履歴の種別ラベル（表示用）。</summary>
    private static string InterventionKindLabel(SupervisorInterventionKind kind) => kind switch
    {
        SupervisorInterventionKind.Directive => "指示",
        SupervisorInterventionKind.Cancel => "中止",
        SupervisorInterventionKind.Pause => "一時停止",
        SupervisorInterventionKind.Resume => "再開",
        SupervisorInterventionKind.AttentionResponse => "確認応答",
        SupervisorInterventionKind.GoalAdded => "ゴール登録",
        SupervisorInterventionKind.GoalSwitched => "切り替え",
        SupervisorInterventionKind.GoalArchived => "アーカイブ",
        SupervisorInterventionKind.GoalPurposeUpdated => "目的更新",
        SupervisorInterventionKind.ScheduleAdded => "定時実行登録",
        SupervisorInterventionKind.ScheduleCancelled => "定時実行取消",
        SupervisorInterventionKind.GoalReopened => "再開・版上げ",
        SupervisorInterventionKind.GoalDerived => "派生登録",
        _ => kind.ToString(),
    };

    /// <summary>
    /// 報告の方向確認ラベル（Issue #30）。方向確認の記録が無い旧報告は、
    /// 旧形式の検証合否で表示する。
    /// </summary>
    private static string ReportDirectionLabel(CycleReport report) =>
        report.DirectionCheck is not null
            ? $"方向確認: {DirectionText.Label(report.DirectionCheck)}"
            : $"自己検証（旧形式）: {(report.VerificationPassed ? "合格" : "不合格")}";

    /// <summary>試行の方向確認ラベル。旧試行は旧形式の検証合否で表示する。</summary>
    private static string AttemptDirectionLabel(CycleAttempt attempt) =>
        attempt.DirectionCheck is not null
            ? $"方向確認: {DirectionText.Label(attempt.DirectionCheck)}"
            : $"検証（旧形式）: {(attempt.VerificationPassed ? "合格" : "不合格")}";

    /// <summary>方向確認の記録を、報告詳細とゴールツリーで読める形に整形する（Issue #30）。</summary>
    private static List<string> FormatDirectionLines(
        DirectionCheckRecord record, string indent = "")
    {
        var lines = new List<string>
        {
            $"{indent}- {DirectionText.Label(record)}（{record.CheckedAt:yyyy/MM/dd HH:mm:ss}）",
        };
        if (!record.OnTrack && !string.IsNullOrWhiteSpace(record.DriftReason))
        {
            lines.Add($"{indent}  逸脱の理由: {record.DriftReason}");
        }
        if (!string.IsNullOrWhiteSpace(record.Evidence))
        {
            lines.Add($"{indent}  判定の根拠: {record.Evidence}");
        }
        if (!string.IsNullOrWhiteSpace(record.Notes))
        {
            lines.Add($"{indent}  {record.Notes}");
        }
        return lines;
    }

    /// <summary>
    /// 検証結果を基準単位で読める形に整形する。構造化判定がある場合は、基準ごとの
    /// 判定・根拠・不足分を並べ、参考意見と基準の曖昧さは「判定には使わない」ことを
    /// 明記して分けて出す。構造化が無い旧報告は、従来どおり自由文のメモを出す。
    /// </summary>
    private static List<string> FormatVerificationLines(
        IReadOnlyList<VerificationItem> items,
        IReadOnlyList<string> opinions,
        IReadOnlyList<string> ambiguities,
        string notes,
        string indent = "")
    {
        var lines = new List<string>();
        if (items.Count > 0)
        {
            foreach (var item in items)
            {
                var line = $"{indent}- 基準「{item.Criterion}」: {VerificationText.VerdictLabel(item.Verdict)}";
                if (!string.IsNullOrWhiteSpace(item.Evidence))
                {
                    line += $"（根拠: {item.Evidence}）";
                }
                if (item.Verdict != VerificationVerdict.Met
                    && !string.IsNullOrWhiteSpace(item.Missing))
                {
                    line += $" 不足分: {item.Missing}";
                }
                lines.Add(line);
            }
            if (ambiguities.Count > 0)
            {
                lines.Add($"{indent}【基準の曖昧さ（判定には不使用）】");
                lines.AddRange(ambiguities.Select(a => $"{indent}- {a}"));
            }
            if (opinions.Count > 0)
            {
                lines.Add($"{indent}【参考意見（合否・改善リトライには不使用）】");
                lines.AddRange(opinions.Select(o => $"{indent}- {o}"));
            }
            return lines;
        }
        lines.Add(string.IsNullOrWhiteSpace(notes) ? $"{indent}（メモなし）" : notes);
        return lines;
    }

    /// <summary>
    /// 実現可能性の申告→判断1回分を、報告詳細とゴールツリーで読める形に整形する
    /// （Issue #27、#30 で再定義）。ゴールが修正された場合は修正前後の期待成果物を並べる
    /// （旧形式の記録では検証基準一式が入っている）。
    /// </summary>
    private static List<string> FormatFeasibilityLines(CriteriaFeasibilityRecord record)
    {
        var lines = new List<string>
        {
            $"- {record.Round}回目: {GoalCycleEngine.FeasibilityDecisionLabel(record.Decision)}" +
            $"（{record.DecisionReason}）",
        };
        lines.AddRange(record.Declarations.Select(d =>
            $"  申告: 「{d.Criterion}」: {d.Reason}"));
        if (record.Decision == CriteriaFeasibilityDecision.RevisedCriteria)
        {
            lines.Add("  修正前の期待成果物:");
            lines.AddRange(record.CriteriaBefore.Select(c => $"  - {c}"));
            lines.Add("  修正後の期待成果物:");
            lines.AddRange(record.CriteriaAfter.Select(c => $"  - {c}"));
        }
        if (record.Decision == CriteriaFeasibilityDecision.ChangedSkill)
        {
            lines.Add($"  スキル: {record.SkillBefore ?? "（指定なし）"} → {record.SkillAfter ?? "（指定なし）"}");
        }
        return lines;
    }

    private static string FormatStepLine(AttemptStep step) =>
        CompactionMarker.IsMarker(step)
            ? $"- 文脈圧縮: {step.ResultSummary}"
            : $"- {step.Sequence}. {step.ToolName}（{(step.Succeeded ? "成功" : "失敗")}）{step.ArgumentsSummary} → {step.ResultSummary}";

    private static string SupervisorResponseLabel(SupervisorResponseKind kind) => kind switch
    {
        SupervisorResponseKind.Approve => "承認",
        SupervisorResponseKind.Redirect => "方向修正",
        SupervisorResponseKind.Retry => "やり直し",
        SupervisorResponseKind.UpdateGoal => "ゴール更新",
        _ => kind.ToString(),
    };

    /// <summary>トレイアイコンのツールチップに稼働状態を反映する（63文字制限に収める）。</summary>
    private void UpdateTrayText()
    {
        _trayIcon.Text = _engine.RunState switch
        {
            EngineRunState.WaitingForSupervisor => "Windows Autonomous Agent（確認待ち）",
            EngineRunState.Paused => "Windows Autonomous Agent（一時停止中）",
            EngineRunState.Error => "Windows Autonomous Agent（エラー停止）",
            EngineRunState.Running => "Windows Autonomous Agent（稼働中）",
            _ => "Windows Autonomous Agent",
        };
    }

    private void SelectReport(CycleReport report)
    {
        foreach (var item in ReportsList.Items.OfType<ReportListItem>())
        {
            if (item.Report.CycleNumber == report.CycleNumber)
            {
                ReportsList.SelectedItem = item;
                ReportsList.ScrollIntoView(item);
                return;
            }
        }
    }

    /// <summary>
    /// ゴールツリーを現在の状態から組み直す。
    /// 階層: 枠組みの登録簿 → 各枠組み（アクティブな枠組みは詳細、他は要約）
    /// → ロードマップ／短期ゴール → サイクル（報告）→ 試行 → ステップ。
    /// 各ノードの Tag に詳細テキストを持たせ、選択時に右ペインへ出す。
    /// </summary>
    private void RefreshGoalTree()
    {
        GoalTree.Items.Clear();
        _activeFrameworkNode = null;
        var root = new System.Windows.Controls.TreeViewItem
        {
            Header = _state.Frameworks.Count == 0
                ? "枠組みの登録簿: （まだ登録なし）"
                : $"枠組みの登録簿（{_state.Frameworks.Count} 件）",
            Tag = _state.Frameworks.Count == 0
                ? "長期ゴールがまだ登録されていません。画面の「ゴール追加」か、窓口チャットで登録してください。"
                : "長期ゴール1つに枠組み1つ。エンジンが作業するのはアクティブな枠組み1つだけです。" +
                  "切り替えると今の枠組みは進捗ごと保存されて寝て、別の枠組みが起きます。",
            IsExpanded = true,
        };
        GoalTree.Items.Add(root);
        foreach (var framework in _state.Frameworks)
        {
            var isActive = _state.ActiveFrameworkId == framework.Id;
            var node = BuildFrameworkNode(framework, detailed: isActive);
            root.Items.Add(node);
            if (isActive)
            {
                _activeFrameworkNode = node;
            }
        }
    }

    /// <summary>
    /// 枠組み1件のノード。アクティブな枠組みはロードマップ・介入・圧縮・短期ゴール
    /// まで詳細に展開し、それ以外は要約だけにする（切り替えれば詳細が見える）。
    /// </summary>
    private System.Windows.Controls.TreeViewItem BuildFrameworkNode(
        GoalFramework framework, bool detailed)
    {
        var goal = framework.Goal;
        var roadmap = framework.Roadmap;
        var tagLines = new List<string>
        {
            $"タイトル: {goal.Title}",
            $"説明: {goal.Description}",
            $"版: v{goal.Version}／枠組みの状態: {FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}",
            $"作成: {goal.CreatedAt:yyyy/MM/dd HH:mm}／更新: {goal.UpdatedAt:yyyy/MM/dd HH:mm}",
            $"完了サイクル数: {framework.CycleCount}",
            $"この枠組みの累計トークン: 合計 {framework.TotalTokens:N0}" +
            $"（入力 {framework.TotalInputTokens:N0}／出力 {framework.TotalOutputTokens:N0}）",
        };
        if (!string.IsNullOrWhiteSpace(framework.WorkFolderName))
        {
            tagLines.Add($"専用の作業フォルダ: {FrameworkWorkspace.FolderPath(_settings.ResolvedFrameworksRoot, framework)}");
        }
        if (framework.ParentFrameworkId is { } parentId)
        {
            tagLines.Add($"派生元: 『{_state.FindFramework(parentId)?.Goal.Title ?? parentId}』" +
                         (string.IsNullOrWhiteSpace(framework.ParentWorkFolderName)
                             ? string.Empty
                             : $"（フォルダ {FrameworkWorkspace.FolderPathForName(_settings.ResolvedFrameworksRoot, framework.ParentWorkFolderName)} は読み取り専用）"));
        }
        var purposeLines = framework.Purpose.ToPromptLines();
        if (framework.Purpose.IsEmpty)
        {
            tagLines.Add("目的: （未記録。窓口チャットで深掘りすると記録されます）");
        }
        else
        {
            tagLines.Add("目的:");
            tagLines.AddRange(purposeLines);
        }
        if (goal.CompletionCriteria.Count > 0)
        {
            tagLines.Add("完了条件（達成の定義）:");
            tagLines.AddRange(goal.CompletionCriteria.Select(c => $"- {c}"));
        }
        if (roadmap is not null)
        {
            tagLines.Add($"ロードマップ: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了");
        }
        if (framework.PendingAttentionReport is { } pending)
        {
            tagLines.Add($"確認待ち: サイクル #{pending.CycleNumber}『{pending.ShortTermGoalTitle}』" +
                         "（この枠組みへ切り替えると応答できます）");
        }
        if (framework.ScheduleId is { } scheduleId
            && _state.FindSchedule(scheduleId) is { } schedule)
        {
            var next = ScheduleCalculator.NextFireAt(schedule, _engine.Now);
            tagLines.Add($"定時実行: {ScheduleCalculator.Describe(schedule)}" +
                         (framework.CurrentScheduleRunNumber is { } runNumber
                             ? $"／第{runNumber}回を実行中（発火 {framework.CurrentScheduleRunScheduledFor:yyyy/MM/dd HH:mm}）"
                             : schedule.Enabled ? "／次回待ち" : "／無効") +
                         (next is { } nextAt ? $"／次回発火 {nextAt:yyyy/MM/dd HH:mm}" : string.Empty) +
                         $"／通算 {framework.ScheduleRunCount} 回実行");
        }
        var activeMark = detailed ? "【作業中】" : string.Empty;
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"{activeMark}長期ゴール: {goal.Title}（v{goal.Version}／" +
                     $"{FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}）",
            Tag = string.Join(Environment.NewLine, tagLines),
            IsExpanded = detailed,
        };
        if (!detailed)
        {
            return node;
        }

        // ロードマップは枠組みの直下にチェックリストとしてぶら下げる
        if (roadmap is not null)
        {
            node.Items.Add(BuildRoadmapNode(roadmap));
        }

        // 上司の介入履歴（窓口のツール呼び出し）も直下にぶら下げる
        if (framework.Interventions.Count > 0)
        {
            node.Items.Add(BuildInterventionsNode(framework.Interventions));
        }

        // 文脈圧縮の発生履歴も直下にぶら下げる（役割・サイクル・規模感）
        if (framework.CompactionEvents.Count > 0)
        {
            node.Items.Add(BuildCompactionsNode(framework.CompactionEvents));
        }

        // 枠組みメモ（ワーカー／プランナーの記録）も直下にぶら下げる（Issue #44）
        if (framework.Notes.Count > 0)
        {
            node.Items.Add(BuildFrameworkNotesNode(framework.Notes));
        }

        // 報告を短期ゴールへ対応付ける（Id 一致が基本。旧データはタイトルでフォールバック）
        var attached = new HashSet<int>();
        foreach (var shortGoal in framework.ShortTermGoals)
        {
            var goalNode = BuildShortTermGoalNode(shortGoal, roadmap);
            node.Items.Add(goalNode);
            foreach (var report in framework.Reports.Where(r =>
                         r.ShortTermGoalId == shortGoal.Id
                         || (r.ShortTermGoalId is null && r.ShortTermGoalTitle == shortGoal.Title)))
            {
                attached.Add(report.CycleNumber);
                goalNode.Items.Add(BuildReportNode(report));
            }
        }
        // 対応する短期ゴールが状態に無い報告（旧データ等）も落とさずに見せる
        foreach (var report in framework.Reports.Where(r => !attached.Contains(r.CycleNumber)))
        {
            var orphanNode = new System.Windows.Controls.TreeViewItem
            {
                Header = $"短期ゴール: {report.ShortTermGoalTitle}（記録なし）",
                Tag = "この報告に対応する短期ゴールの記録が状態に残っていません（旧データ）。",
            };
            orphanNode.Items.Add(BuildReportNode(report));
            node.Items.Add(orphanNode);
        }
        return node;
    }

    /// <summary>ロードマップ全体のノード。配下にステップをチェックリスト形式で並べる。</summary>
    private static System.Windows.Controls.TreeViewItem BuildRoadmapNode(Roadmap roadmap)
    {
        var lines = new List<string>
        {
            $"ロードマップ v{roadmap.Version}（ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了）",
            $"作成: {roadmap.CreatedAt:yyyy/MM/dd HH:mm}／更新: {roadmap.UpdatedAt:yyyy/MM/dd HH:mm}",
        };
        if (roadmap.CurrentStep is { } current)
        {
            lines.Add($"現在のステップ: ステップ{current.Order}『{current.Title}』");
        }
        else if (roadmap.AllStepsCompleted)
        {
            lines.Add("全ステップが完了しています。");
        }
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"ロードマップ（{roadmap.CompletedCount}/{roadmap.Steps.Count} 完了）",
            Tag = string.Join(Environment.NewLine, lines),
            IsExpanded = true,
        };
        foreach (var step in roadmap.Steps.OrderBy(s => s.Order))
        {
            node.Items.Add(BuildRoadmapStepNode(step));
        }
        return node;
    }

    /// <summary>上司の介入履歴のノード。窓口のツール呼び出しが新しい順に並ぶ。</summary>
    private System.Windows.Controls.TreeViewItem BuildInterventionsNode(
        IReadOnlyList<SupervisorIntervention> interventions)
    {
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"上司の介入（{interventions.Count} 件）",
            Tag = "窓口チャット経由の上司の介入履歴です。指示の差し込み・中止・一時停止/再開・確認応答が、" +
                  "ツール呼び出しのたびに状態へ記録されます。",
        };
        foreach (var intervention in interventions.OrderByDescending(i => i.OccurredAt))
        {
            node.Items.Add(new System.Windows.Controls.TreeViewItem
            {
                Header = $"[{InterventionKindLabel(intervention.Kind)}] {intervention.Detail}",
                Tag = $"{intervention.OccurredAt:yyyy/MM/dd HH:mm:ss}／種別: {intervention.Kind}\n{intervention.Detail}",
            });
        }
        return node;
    }

    /// <summary>枠組みメモのノード。新しい順に、書き手と本文を並べる（Issue #44）。</summary>
    private static System.Windows.Controls.TreeViewItem BuildFrameworkNotesNode(
        IReadOnlyList<FrameworkNote> notes)
    {
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"枠組みメモ（{notes.Count} 件）",
            Tag = "ワーカー／プランナーが framework_note_append で残した時系列の記録です。" +
                  "作業ログファイルの代わりの置き場所で、プランナーの文脈と窓口の報告要約にも直近分が入ります。",
        };
        foreach (var note in notes.OrderByDescending(n => n.RecordedAt))
        {
            node.Items.Add(new System.Windows.Controls.TreeViewItem
            {
                Header = FrameworkNotes.FormatLine(note),
                Tag = $"{note.RecordedAt:yyyy/MM/dd HH:mm:ss}／書き手: {note.Author}\n{note.Text}",
            });
        }
        return node;
    }

    /// <summary>文脈圧縮の発生履歴のノード。新しい順に、役割と規模感つきで並べる。</summary>
    private System.Windows.Controls.TreeViewItem BuildCompactionsNode(
        IReadOnlyList<CompactionEvent> compactionEvents)
    {
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"文脈圧縮（{compactionEvents.Count} 件）",
            Tag = "継続セッション（プランナー／ワーカー／窓口）の文脈が長くなったときに起きる" +
                  "要約圧縮の発生履歴です。要約生成の入力トークン数が圧縮前の履歴量の目安、" +
                  "圧縮後の入力が圧縮後の規模感の目安になります。",
        };
        foreach (var compactionEvent in compactionEvents.OrderByDescending(e => e.OccurredAt))
        {
            node.Items.Add(new System.Windows.Controls.TreeViewItem
            {
                Header = FormatCompactionLine(compactionEvent),
                Tag = $"{compactionEvent.OccurredAt:yyyy/MM/dd HH:mm:ss}／役割: {GoalCycleEngine.CompactionRoleLabel(compactionEvent.Role)}\n" +
                      (compactionEvent.CycleNumber > 0
                          ? $"サイクル #{compactionEvent.CycleNumber}" +
                            (compactionEvent.AttemptNumber is { } a ? $"／試行 {a}" : string.Empty) + "\n"
                          : string.Empty) +
                      CompactionMarker.BuildSummary(
                          compactionEvent.SummaryInputTokens,
                          compactionEvent.PostCompactionInputTokens),
            });
        }
        return node;
    }

    /// <summary>文脈圧縮1件の1行表示（ツリー見出し・報告詳細で共用）。</summary>
    private static string FormatCompactionLine(CompactionEvent compactionEvent)
    {
        var cycle = compactionEvent.CycleNumber > 0 ? $"サイクル #{compactionEvent.CycleNumber}／" : string.Empty;
        var attempt = compactionEvent.AttemptNumber is { } a ? $"試行 {a}／" : string.Empty;
        return $"文脈圧縮（{GoalCycleEngine.CompactionRoleLabel(compactionEvent.Role)}）" +
               $"{compactionEvent.OccurredAt:HH:mm:ss}／{cycle}{attempt}" +
               CompactionMarker.BuildSummary(
                   compactionEvent.SummaryInputTokens, compactionEvent.PostCompactionInputTokens);
    }

    /// <summary>ロードマップのステップ1件のノード。状態が一目で分かる見出しにする。</summary>
    private static System.Windows.Controls.TreeViewItem BuildRoadmapStepNode(RoadmapStep step)
    {
        var mark = step.Status switch
        {
            RoadmapStepStatus.Completed => "✓ 完了",
            RoadmapStepStatus.InProgress => "▶ 進行中",
            _ => "□ 未着手",
        };
        var lines = new List<string>
        {
            $"ステップ{step.Order}: {step.Title}",
            $"状態: {step.Status}",
            "完了条件:",
        };
        lines.AddRange(step.CompletionCriteria.Select(c => $"- {c}"));
        if (step.EvaluatedAt is not null)
        {
            lines.Add($"最終評価: {step.EvaluatedAt:yyyy/MM/dd HH:mm}");
        }
        if (!string.IsNullOrWhiteSpace(step.EvaluationNote))
        {
            lines.Add($"評価根拠: {step.EvaluationNote}");
        }
        return new System.Windows.Controls.TreeViewItem
        {
            Header = $"[{mark}] ステップ{step.Order}: {step.Title}",
            Tag = string.Join(Environment.NewLine, lines),
        };
    }

    private static System.Windows.Controls.TreeViewItem BuildShortTermGoalNode(ShortTermGoal goal, Roadmap? roadmap)
    {
        var linkedStep = goal.RoadmapStepId is not null && roadmap is not null
            ? roadmap.Steps.FirstOrDefault(s => s.Id == goal.RoadmapStepId)
            : null;
        var lines = new List<string>
        {
            $"タイトル: {goal.Title}",
            $"状態: {goal.Status}",
            $"狙い: {goal.Rationale}",
            $"期待する成果物: {goal.ExpectedArtifact}",
            $"使うスキル: {goal.SkillName ?? "（指定なし）"}",
            linkedStep is not null
                ? $"紐づくロードマップステップ: ステップ{linkedStep.Order}『{linkedStep.Title}』（{linkedStep.Status}）"
                : "紐づくロードマップステップ: （なし）",
        };
        if (!string.IsNullOrWhiteSpace(goal.ResultSummary))
        {
            lines.Add($"実行結果: {goal.ResultSummary}");
        }
        return new System.Windows.Controls.TreeViewItem
        {
            Header = $"短期ゴール: {goal.Title}（{goal.Status}）" +
                     (linkedStep is not null ? $" - ステップ{linkedStep.Order}: {linkedStep.Title}" : string.Empty),
            Tag = string.Join(Environment.NewLine, lines),
        };
    }

    private System.Windows.Controls.TreeViewItem BuildReportNode(CycleReport report)
    {
        var tagLines = new List<string>
        {
            $"サイクル #{report.CycleNumber}（{report.StartedAt:yyyy/MM/dd HH:mm:ss} 〜 {report.FinishedAt:HH:mm:ss}）",
            $"結果: {report.Outcome}／{ReportDirectionLabel(report)}",
            $"完了内容: {report.CompletedSummary}",
            $"試行回数: {report.Attempts.Count}",
        };
        if (report.DirectionCheck is not null)
        {
            tagLines.Add("方向確認:");
            tagLines.AddRange(FormatDirectionLines(report.DirectionCheck));
        }
        else
        {
            tagLines.Add($"検証メモ（旧形式）: {report.VerificationNotes}");
            if (report.VerificationItems.Count > 0)
            {
                tagLines.Add("検証（基準ごと、旧形式）:");
                tagLines.AddRange(FormatVerificationLines(
                    report.VerificationItems, report.VerificationOpinions,
                    report.VerificationAmbiguities, string.Empty));
            }
        }
        if (report.RoadmapStepTitle is not null)
        {
            tagLines.Add($"紐づくロードマップステップ: {report.RoadmapStepTitle}");
        }
        if (report.RoadmapNote is not null)
        {
            tagLines.Add($"ロードマップ: {report.RoadmapNote}");
        }
        if (report.ScheduleRunNumber is { } runNumber)
        {
            tagLines.Add($"定時実行: 第{runNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）");
        }
        if (report.LongTermGoalAchieved)
        {
            tagLines.Add(report.ScheduleRunNumber is not null
                ? "このサイクルで定時実行の今回分を達成し、次回待ちへ戻りました。"
                : "このサイクルで長期ゴールを達成しました。");
        }
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"サイクル #{report.CycleNumber}" +
                     (report.ScheduleRunNumber is { } headerRun
                         ? $"【定時実行 第{headerRun}回】"
                         : string.Empty) +
                     $"（{report.Outcome}／{ReportDirectionLabel(report)}）",
            Tag = string.Join(Environment.NewLine, tagLines),
        };
        // フェーズ記録がある報告は、フェーズノードを時系列で並べ、実行フェーズの
        // 配下に試行→ステップをぶら下げる。フェーズ記録の無い旧報告は従来どおり
        // 試行ノードを直接ぶら下げる
        var attachedAttempts = new HashSet<int>();
        foreach (var phase in report.Phases)
        {
            var phaseNode = BuildPhaseNode(phase);
            if (phase.Kind == CyclePhaseKind.Executing && phase.AttemptNumber is { } attemptNumber)
            {
                var attempt = report.Attempts.FirstOrDefault(a => a.AttemptNumber == attemptNumber);
                if (attempt is not null)
                {
                    phaseNode.Items.Add(BuildAttemptNode(attempt));
                    attachedAttempts.Add(attemptNumber);
                }
            }
            node.Items.Add(phaseNode);
        }
        foreach (var attempt in report.Attempts.Where(a => !attachedAttempts.Contains(a.AttemptNumber)))
        {
            node.Items.Add(BuildAttemptNode(attempt));
        }
        // ゴールの実現可能性の申告と判断（Issue #27、#30 で再定義）。フェーズノードにも
        // 出るが、修正前後の期待成果物まで見えるよう専用ノードもぶら下げる
        foreach (var record in report.CriteriaFeasibilityRecords)
        {
            node.Items.Add(new System.Windows.Controls.TreeViewItem
            {
                Header = $"ゴールの実現可能性 {record.Round}回目: " +
                         GoalCycleEngine.FeasibilityDecisionLabel(record.Decision),
                Tag = string.Join(Environment.NewLine, FormatFeasibilityLines(record)),
            });
        }
        // このサイクルで起きた文脈圧縮（プランナー／窓口分）の行をぶら下げる。
        // ワーカー分は試行のステップ列の先頭にマーカーとして出るため、ここには出さない
        foreach (var compactionEvent in (ActiveFw?.CompactionEvents ?? new List<CompactionEvent>())
                     .Where(e => e.CycleNumber == report.CycleNumber
                                 && e.Role != CompactionRole.Worker)
                     .OrderBy(e => e.OccurredAt))
        {
            node.Items.Add(new System.Windows.Controls.TreeViewItem
            {
                Header = FormatCompactionLine(compactionEvent),
                Tag = $"{compactionEvent.OccurredAt:yyyy/MM/dd HH:mm:ss}\n" +
                      CompactionMarker.BuildSummary(
                          compactionEvent.SummaryInputTokens,
                          compactionEvent.PostCompactionInputTokens),
            });
        }
        return node;
    }

    /// <summary>フェーズ所要時間の表示（1分以上は 分秒、それ未満は秒）。</summary>
    private static string FormatPhaseDuration(double durationMilliseconds)
    {
        var elapsed = TimeSpan.FromMilliseconds(durationMilliseconds);
        return elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}分{elapsed.Seconds}秒"
            : $"{elapsed.TotalSeconds:0.0}秒";
    }

    /// <summary>
    /// フェーズの計測表示（Issue #42）: API呼び出し回数、LLM待ち／ツール実行／
    /// その他の時間内訳と、最大リクエストの文脈内訳（何が入力を膨らませているか）。
    /// 計測記録が無いフェーズ（旧 state.json 等）では空を返す。
    /// </summary>
    private static IEnumerable<string> FormatPhaseTimingLines(PhaseRecord phase, string indent)
    {
        if (phase.ApiCalls.Count == 0)
        {
            yield break;
        }
        var other = Math.Max(0,
            phase.DurationMilliseconds - phase.LlmWaitMilliseconds - phase.ToolMilliseconds);
        yield return $"{indent}計測: API呼び出し {phase.ApiCalls.Count} 回／" +
                     $"LLM待ち {FormatPhaseDuration(phase.LlmWaitMilliseconds)}／" +
                     $"ツール実行 {FormatPhaseDuration(phase.ToolMilliseconds)}／" +
                     $"その他 {FormatPhaseDuration(other)}";
        var largest = phase.ApiCalls.OrderByDescending(c => c.RequestChars).First();
        if (largest.ContextBreakdown.Count > 0)
        {
            var parts = string.Join("、", largest.ContextBreakdown
                .OrderByDescending(p => p.Chars)
                .Select(p => $"{p.Label} {p.Chars:N0}字"));
            yield return $"{indent}文脈内訳（最大リクエスト {largest.RequestChars:N0}字）: {parts}";
        }
    }

    /// <summary>
    /// フェーズノード。見出しに所要時間とトークン（入力／出力）を含め、
    /// 詳細（Tag）に役割・開始時刻・キャッシュ内訳・要約を出す。
    /// </summary>
    private static System.Windows.Controls.TreeViewItem BuildPhaseNode(PhaseRecord phase)
    {
        var lines = new List<string>
        {
            $"{phase.Name}（役割: {phase.Role}）",
            $"開始: {phase.StartedAt:yyyy/MM/dd HH:mm:ss}／所要: {FormatPhaseDuration(phase.DurationMilliseconds)}",
            $"トークン: 入力 {phase.InputTokens:N0}（読 {phase.CachedReadTokens:N0}／書 {phase.CacheWriteTokens:N0}）" +
            $" / 出力 {phase.OutputTokens:N0} / 合計 {phase.TotalTokens:N0}",
        };
        if (phase.AttemptNumber is { } attemptNumber)
        {
            lines.Add($"試行: {attemptNumber}");
        }
        if (!string.IsNullOrWhiteSpace(phase.Summary))
        {
            lines.Add($"要約: {phase.Summary}");
        }
        if (phase.KnowledgeCategories.Count > 0)
        {
            lines.Add($"渡したナレッジ: {string.Join("、", phase.KnowledgeCategories)}");
        }
        lines.AddRange(FormatPhaseTimingLines(phase, string.Empty));
        return new System.Windows.Controls.TreeViewItem
        {
            Header = $"フェーズ: {phase.Name}（{phase.Role}／{FormatPhaseDuration(phase.DurationMilliseconds)}" +
                     $"／入力 {phase.InputTokens:N0} / 出力 {phase.OutputTokens:N0}）",
            Tag = string.Join(Environment.NewLine, lines),
        };
    }

    private static System.Windows.Controls.TreeViewItem BuildAttemptNode(CycleAttempt attempt)
    {
        var lines = new List<string>
        {
            $"試行 {attempt.AttemptNumber}（{AttemptDirectionLabel(attempt)}）",
            $"実行概要: {attempt.ExecutionSummary}",
        };
        if (attempt.DirectionCheck is not null)
        {
            lines.Add("方向確認:");
            lines.AddRange(FormatDirectionLines(attempt.DirectionCheck));
        }
        else
        {
            lines.Add($"検証メモ（旧形式）: {attempt.VerificationNotes}");
            if (attempt.VerificationItems.Count > 0)
            {
                lines.Add("検証（基準ごと、旧形式）:");
                lines.AddRange(FormatVerificationLines(
                    attempt.VerificationItems, attempt.VerificationOpinions,
                    attempt.VerificationAmbiguities, string.Empty));
            }
        }
        lines.Add("証拠（成果物の所在）:");
        lines.AddRange(attempt.Evidence.Select(e => $"- {e}"));
        lines.Add($"ステップ数: {attempt.Steps.Count}");
        lines.Add($"トークン: 入力 {attempt.InputTokens:N0} / 出力 {attempt.OutputTokens:N0} / 合計 {attempt.TotalTokens:N0}");
        var node = new System.Windows.Controls.TreeViewItem
        {
            Header = $"試行 {attempt.AttemptNumber}（{AttemptDirectionLabel(attempt)}／ステップ {attempt.Steps.Count} 件）",
            Tag = string.Join(Environment.NewLine, lines),
        };
        foreach (var step in attempt.Steps)
        {
            node.Items.Add(BuildStepNode(step));
        }
        return node;
    }

    private static System.Windows.Controls.TreeViewItem BuildStepNode(AttemptStep step)
    {
        if (CompactionMarker.IsMarker(step))
        {
            // 文脈圧縮のマーカー行: 連番や成否ではなく、圧縮の発生と規模感を見せる
            return new System.Windows.Controls.TreeViewItem
            {
                Header = $"文脈圧縮: {step.ResultSummary}",
                Tag = string.Join(Environment.NewLine, new[]
                {
                    "文脈圧縮（要約圧縮）がこの試行の呼び出し冒頭で発生しました。",
                    $"時刻: {step.StartedAt:yyyy/MM/dd HH:mm:ss}",
                    step.ResultSummary,
                }),
            };
        }
        var header = $"{step.Sequence}. {step.ToolName}（{(step.Succeeded ? "成功" : "失敗")}）{step.ArgumentsSummary}";
        return new System.Windows.Controls.TreeViewItem
        {
            Header = header.Length <= 90 ? header : header[..90] + "…",
            Tag = string.Join(Environment.NewLine, new[]
            {
                $"ツール: {step.ToolName}（{(step.Succeeded ? "成功" : "失敗")}）",
                $"時刻: {step.StartedAt:yyyy/MM/dd HH:mm:ss}／所要: {step.DurationMilliseconds:0} ms",
                $"引数: {step.ArgumentsSummary}",
                $"結果: {step.ResultSummary}",
            }),
        };
    }

    private void GoalTree_SelectedItemChanged(
        object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        TreeDetailText.Text = (GoalTree.SelectedItem as System.Windows.Controls.TreeViewItem)?.Tag as string
                              ?? "ツリーでノードを選択すると詳細が表示されます。";
    }

    private void ReportsList_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        var report = (ReportsList.SelectedItem as ReportListItem)?.Report;
        DetailText.Text = report is null
            ? "報告を選択すると詳細が表示されます。"
            : FormatReportDetail(report);
        UpdateResponseButtons(report);
    }

    /// <summary>応答ボタンは「確認待ち中の報告を選択している」ときだけ有効にする。</summary>
    private void UpdateResponseButtons(CycleReport? report)
    {
        var isPending = report is not null
                        && report.CycleNumber == ActiveFw?.PendingAttentionCycleNumber;
        ApproveButton.IsEnabled = isPending;
        RedirectButton.IsEnabled = isPending;
        RetryButton.IsEnabled = isPending;
        UpdateGoalButton.IsEnabled = isPending
                                     && (report!.LongTermGoalChangeProposal is not null
                                         || report.ProposedGoalTitle is not null);
    }

    private async Task RespondAsync(SupervisorResponseKind kind)
    {
        var report = (ReportsList.SelectedItem as ReportListItem)?.Report;
        if (report is null || report.CycleNumber != ActiveFw?.PendingAttentionCycleNumber)
        {
            return;
        }
        try
        {
            await _engine.RespondToSupervisorAsync(kind, ResponseNoteBox.Text);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: 応答を処理できませんでした - {ex.Message}";
            return;
        }
        ResponseNoteBox.Text = string.Empty;
        RefreshFrameworkCombo();
        ReportsList.Items.Refresh();
        DetailText.Text = FormatReportDetail(report);
        RefreshGoalTree();
        UpdateResponseButtons(report);
        UpdateTrayText();
        StatusText.Text = $"状態: サイクル {report.CycleNumber} へ「{SupervisorResponseLabel(kind)}」と応答しました";
        // 応答も状態として保存する（確認待ち解除と応答履歴を永続化）
        await SaveStateAsync();
    }

    /// <summary>
    /// 上司役の応答が適用された後の共通の再表示（ボタン応答・チャット応答で共用）。
    /// ゴール欄・報告リスト・ツリー・トレイ・応答ボタンの有効状態を現在状態へ揃える。
    /// </summary>
    private void RefreshAfterSupervisorResponse()
    {
        RefreshFrameworkCombo();
        ReportsList.Items.Refresh();
        RefreshGoalTree();
        UpdateTrayText();
        var selected = (ReportsList.SelectedItem as ReportListItem)?.Report;
        if (selected is not null)
        {
            DetailText.Text = FormatReportDetail(selected);
        }
        UpdateResponseButtons(selected);
    }

    // ===== 窓口チャット（Phase C） =====

    /// <summary>
    /// 状態の会話履歴をチャット欄へ表示し直し、末尾へスクロールする。
    /// 応答待ちの間は末尾に応答待ちプレースホルダを付け直す
    /// （ターン中に枠組み変更等で再表示されてもプレースホルダが消えないように）。
    /// </summary>
    private void RefreshChatList()
    {
        ChatList.Items.Clear();
        // 画面チャットは入口の1つなので、自分の会話（画面・上司役）だけを表示する
        foreach (var message in _frontDesk.HistoryFor(ConversationOrigin.Screen()))
        {
            var speaker = message.Role == ChatRole.Supervisor ? "上司役" : "窓口";
            ChatList.Items.Add($"[{message.SentAt:HH:mm}] {speaker}: {message.Text}");
        }
        if (_chatPlaceholderVisible)
        {
            ChatList.Items.Add(BuildChatPlaceholderText());
        }
        if (ChatList.Items.Count > 0)
        {
            ChatList.ScrollIntoView(ChatList.Items[^1]);
        }
    }

    /// <summary>応答待ちプレースホルダの文言（考え中／ツール実行中＋経過秒）。</summary>
    private string BuildChatPlaceholderText()
    {
        var elapsedSeconds = Math.Max(
            0, (int)(DateTimeOffset.Now - _chatPendingStartedAt).TotalSeconds);
        var activity = _chatPendingToolName is { } toolName
            ? FrontDeskToolActivityLabel(toolName)
            : "考えています…";
        return $"[{_chatPendingStartedAt:HH:mm}] 窓口: {activity}（経過 {elapsedSeconds} 秒）";
    }

    /// <summary>窓口ツールの名前を「何をしているか」の表示文言へ変換する。</summary>
    private static string FrontDeskToolActivityLabel(string toolName) => toolName switch
    {
        "get_status" => "状態を確認しています…",
        "list_goals" => "ゴール一覧を確認しています…",
        "get_framework_report" => "実施内容を確認しています…",
        "add_goal" => "ゴールを追加しています…",
        "switch_goal" => "枠組みを切り替えています…",
        "archive_goal" => "アーカイブしています…",
        "update_goal_purpose" => "目的を記録しています…",
        "inject_directive" => "指示を差し込んでいます…",
        "cancel_current_activity" => "中止処理をしています…",
        "pause_framework" => "一時停止しています…",
        "resume_framework" => "再開しています…",
        "add_schedule" => "定時実行を登録しています…",
        "list_schedules" => "スケジュールを確認しています…",
        "cancel_schedule" => "定時実行を取り消しています…",
        "respond_attention" => "確認応答を適用しています…",
        "knowledge_append" => "ナレッジに追記しています…",
        "knowledge_update" => "ナレッジを更新しています…",
        "knowledge_read" => "ナレッジを確認しています…",
        _ => $"ツール（{toolName}）を実行しています…",
    };

    /// <summary>応答待ちプレースホルダ行（末尾）の文言を現在の状態へ更新する。</summary>
    private void UpdateChatPlaceholder()
    {
        if (!_chatPlaceholderVisible || ChatList.Items.Count == 0)
        {
            return;
        }
        ChatList.Items[^1] = BuildChatPlaceholderText();
        ChatList.ScrollIntoView(ChatList.Items[^1]);
    }

    /// <summary>窓口のツール呼び出し通知をプレースホルダへ反映する。</summary>
    private void OnFrontDeskToolCalled(FrontDeskToolCallInfo info)
    {
        if (!_chatPlaceholderVisible)
        {
            return;
        }
        _chatPendingToolName = info.ToolName;
        UpdateChatPlaceholder();
    }

    private async void ChatSendButton_Click(object sender, System.Windows.RoutedEventArgs e)
        => await SendChatAsync();

    private void ChatInputBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter
            && !System.Windows.Input.Keyboard.Modifiers.HasFlag(System.Windows.Input.ModifierKeys.Shift))
        {
            e.Handled = true;
            _ = SendChatAsync();
        }
    }

    /// <summary>
    /// 窓口へ1ターン送信する。応答待ちの間は入力を無効化して二重送信を防ぐ。
    /// 確認応答がチャット経由で適用された場合は、ボタン応答と同じ後処理を行う。
    /// 会話履歴と状態変更を保存するため、ターン終了後に状態を保存する。
    /// </summary>
    private async Task SendChatAsync()
    {
        var text = ChatInputBox.Text.Trim();
        if (text.Length == 0 || _chatSending)
        {
            return;
        }
        _chatSending = true;
        ChatSendButton.IsEnabled = false;
        ChatInputBox.IsEnabled = false;
        ChatInputBox.Text = string.Empty;
        // 即時表示（Issue #28）: 応答を待たず、自分の発言と応答待ち
        // プレースホルダを先に出す。発言の正本は SendAsync が状態履歴へ
        // 記録するもので、完了後の RefreshChatList でそちらへ置き換わる
        _chatPendingStartedAt = DateTimeOffset.Now;
        _chatPendingToolName = null;
        _chatPlaceholderVisible = true;
        ChatList.Items.Add($"[{_chatPendingStartedAt:HH:mm}] 上司役: {text}");
        ChatList.Items.Add(BuildChatPlaceholderText());
        ChatList.ScrollIntoView(ChatList.Items[^1]);
        try
        {
            var result = await _frontDesk.SendAsync(text);
            _chatPlaceholderVisible = false;
            RefreshChatList();
            if (result.FrameworkChanged)
            {
                RefreshFrameworkViews();
            }
            else
            {
                RefreshGoalTree();
                UpdateTokenUsageDisplay();
            }
            if (result.AppliedResponse is { } kind && result.RespondedReport is { } responded)
            {
                RefreshAfterSupervisorResponse();
                StatusText.Text = $"状態: チャットから サイクル {responded.CycleNumber} へ" +
                                  $"「{SupervisorResponseLabel(kind)}」と応答しました";
            }
        }
        catch (Exception ex)
        {
            // プレースホルダを残さず、エラー表示へ置き換える（履歴には保存しない）
            _chatPlaceholderVisible = false;
            RefreshChatList();
            ChatList.Items.Add(
                $"[{DateTimeOffset.Now:HH:mm}] 窓口: （送信に失敗しました: {ex.Message}）");
            ChatList.ScrollIntoView(ChatList.Items[^1]);
            StatusText.Text = $"状態: 窓口への送信に失敗しました - {ex.Message}";
        }
        finally
        {
            _chatSending = false;
            ChatSendButton.IsEnabled = true;
            ChatInputBox.IsEnabled = true;
            ChatInputBox.Focus();
        }
        await SaveStateAsync();
    }

    private async void ApproveButton_Click(object sender, System.Windows.RoutedEventArgs e)
        => await RespondAsync(SupervisorResponseKind.Approve);

    private async void RedirectButton_Click(object sender, System.Windows.RoutedEventArgs e)
        => await RespondAsync(SupervisorResponseKind.Redirect);

    private async void RetryButton_Click(object sender, System.Windows.RoutedEventArgs e)
        => await RespondAsync(SupervisorResponseKind.Retry);

    private async void UpdateGoalButton_Click(object sender, System.Windows.RoutedEventArgs e)
        => await RespondAsync(SupervisorResponseKind.UpdateGoal);

    /// <summary>ツール配置状態の行（設定タブの表示用）。</summary>
    private IReadOnlyList<string> ToolStatusLines()
    {
        if (_toolSetup.LoadError is not null)
        {
            return new[] { $"{_toolSetup.LoadError}（ツール無しで動作）" };
        }
        if (_toolSetup.ConfigPath is null)
        {
            return new[] { "tools.json が見つかりません（ツール無しで動作）" };
        }
        var lines = new List<string> { $"tools.json: {_toolSetup.ConfigPath}" };
        lines.AddRange(_toolSetup.AllStatuses.Select(s => s.Status switch
        {
            ToolStatus.Ok => $"{s.ToolId} OK（{s.ResolvedPath}）",
            ToolStatus.Missing => $"{s.ToolId} 未配置（{s.Detail}）",
            ToolStatus.Error => $"{s.ToolId} エラー（{s.Detail}）",
            _ => $"{s.ToolId} 未検証",
        }));
        return lines;
    }

    /// <summary>
    /// ツール台帳の検証結果をステータス付近に小さく表示する。
    /// 対象フォルダや警告の詳細は設定タブで読める形にし、ここは短く保つ。
    /// </summary>
    private void RefreshToolsStatus()
    {
        var folders = _settings.ResolvedWorkFolders;
        var warningNote = folders.Warnings.Count == 0
            ? string.Empty
            : $"／フォルダ設定の警告 {folders.Warnings.Count} 件（設定タブ参照）";
        if (_toolSetup.LoadError is not null)
        {
            ToolsStatusText.Text =
                $"ツール: {_toolSetup.LoadError}（ツール無しで動作）{warningNote}";
        }
        else if (_toolSetup.ConfigPath is null)
        {
            ToolsStatusText.Text =
                $"ツール: tools.json が見つかりません（ツール無しで動作）{warningNote}";
        }
        else
        {
            var parts = _toolSetup.AllStatuses.Select(s => s.Status switch
            {
                ToolStatus.Ok => $"{s.ToolId} OK",
                ToolStatus.Missing => $"{s.ToolId} 未配置",
                ToolStatus.Error => $"{s.ToolId} エラー",
                _ => $"{s.ToolId} 未検証",
            });
            ToolsStatusText.Text = "ツール: " + string.Join(" / ", parts) + warningNote;
        }
        RefreshSettingsTab();
    }

    /// <summary>累計トークン消費をステータス付近に小さく表示する。</summary>
    private void UpdateTokenUsageDisplay()
    {
        UpdateTokenUsageDisplay(new TokenUsage(
            _state.TotalInputTokens, _state.TotalOutputTokens, _state.TotalTokens,
            _state.TotalCachedReadTokens, _state.TotalCacheWriteTokens));
    }

    private void UpdateTokenUsageDisplay(TokenUsage totals)
    {
        var frameworkNote = ActiveFw is { } framework
            ? $"／この枠組み 合計 {framework.TotalTokens:N0}"
            : string.Empty;
        TokenUsageText.Text =
            $"累計トークン: 入力 {totals.InputTokens:N0}（読 {totals.CachedReadTokens:N0}／書 {totals.CacheWriteTokens:N0}）" +
            $" / 出力 {totals.OutputTokens:N0} / 合計 {totals.TotalTokens:N0}{frameworkNote}";
    }

    // ===== ライブ更新（フェーズ・ステップ・トークンの途中経過） =====

    private void OnTokenUsageProgress(TokenUsageProgressInfo info)
    {
        // サイクル途中でも、API 呼び出しが終わるたびに累計表示を進める
        UpdateTokenUsageDisplay(info.TotalsToDate);
    }

    private void OnPhaseChanged(PhaseChangedInfo info)
    {
        if (info.CycleNumber > 0 && info.CycleNumber < _liveCycleNumber)
        {
            return; // 古いサイクルの遅延通知は無視する
        }
        if (info.Phase == CyclePhase.Assessing)
        {
            _liveCycleNumber = info.CycleNumber;
            _liveCycleStartedAt = DateTimeOffset.Now;
            _liveCycleActive = true;
            _liveStepCount = 0;
            _liveCompactionNote = null;
            _liveAttemptNumber = null;
            _liveGoalTitle = null;
            _liveReportNode = null;
            _liveAttemptNodes.Clear();
            _livePhaseRecords.Clear();
            _livePhaseNodesByAttempt.Clear();
            _livePhaseDisplayedCount = 0;
        }
        _livePhase = info.Phase;
        if (info.AttemptNumber is not null)
        {
            _liveAttemptNumber = info.AttemptNumber;
        }
        if (info.GoalTitle is not null)
        {
            _liveGoalTitle = info.GoalTitle;
        }
        if (info.Phase is CyclePhase.Completed or CyclePhase.WaitingForSupervisor)
        {
            _liveCycleActive = false;
        }
        if (info.Phase == CyclePhase.Executing && info.AttemptNumber is { } attempt)
        {
            EnsureLiveTreeNodes(attempt);
        }
        UpdateLiveStatusText();
    }

    private void OnLiveStepRecorded(StepRecordedInfo info)
    {
        if (!_liveCycleActive)
        {
            return; // 完了済みサイクルの遅延通知はツリーへ足さない
        }
        if (info.CycleNumber > 0 && _liveCycleNumber > 0 && info.CycleNumber != _liveCycleNumber)
        {
            return;
        }
        _liveStepCount++;
        var attemptNode = EnsureLiveTreeNodes(info.AttemptNumber);
        if (attemptNode is not null)
        {
            attemptNode.Items.Add(BuildStepNode(info.Step));
            attemptNode.Header = $"試行 {info.AttemptNumber}（実行中／ステップ {attemptNode.Items.Count} 件）";
            attemptNode.IsExpanded = true;
        }
        UpdateLiveStatusText();
    }

    /// <summary>
    /// フェーズが1件終わるたびに届く通知。記録を貯めておき、ライブの報告ノードが
    /// 用意できていればフェーズノードとして増分で足す。用意できていない間
    /// （短期ゴール決定前など）は記録だけ貯め、ノード作成時にまとめて流す。
    /// </summary>
    private void OnPhaseRecorded(PhaseRecordedInfo info)
    {
        if (info.CycleNumber > 0 && _liveCycleNumber > 0 && info.CycleNumber != _liveCycleNumber)
        {
            return; // 別サイクルの遅延通知は無視する
        }
        _livePhaseRecords.Add(info.Record);
        if (EnsureLiveReportNode() is not null)
        {
            FlushLivePhaseNodes();
        }
    }

    /// <summary>貯まっているフェーズ記録のうち、未表示分をライブの報告ノードへ足す。</summary>
    private void FlushLivePhaseNodes()
    {
        if (_liveReportNode is null)
        {
            return;
        }
        while (_livePhaseDisplayedCount < _livePhaseRecords.Count)
        {
            AddLivePhaseNode(_livePhaseRecords[_livePhaseDisplayedCount]);
            _livePhaseDisplayedCount++;
        }
    }

    /// <summary>
    /// フェーズノードをライブの報告ノードへ足す。実行フェーズの場合は、その試行の
    /// 試行ノードが既に報告ノード直下に作られていれば、フェーズノードの配下へ移す
    /// （ステップは実行中に届くため、フェーズ記録より先に試行ノードができる）。
    /// </summary>
    private void AddLivePhaseNode(PhaseRecord record)
    {
        if (_liveReportNode is null)
        {
            return;
        }
        var phaseNode = BuildPhaseNode(record);
        _liveReportNode.Items.Add(phaseNode);
        if (record.Kind == CyclePhaseKind.Executing && record.AttemptNumber is { } attemptNumber)
        {
            _livePhaseNodesByAttempt[attemptNumber] = phaseNode;
            if (_liveAttemptNodes.TryGetValue(attemptNumber, out var attemptNode)
                && attemptNode.Parent is System.Windows.Controls.TreeViewItem parentNode
                && parentNode != phaseNode)
            {
                parentNode.Items.Remove(attemptNode);
                phaseNode.Items.Add(attemptNode);
                phaseNode.IsExpanded = true;
            }
        }
    }

    /// <summary>
    /// ツリー上に「実行中」の報告ノードを用意して返す。実行中の短期ゴールがまだ
    /// ツリーに無い場合は、先にツリーを組み直してから探す。短期ゴールがまだ
    /// 決まっていないフェーズ（現状把握など）では null を返し、呼び出し側は
    /// 記録を貯めるだけにする。
    /// </summary>
    private System.Windows.Controls.TreeViewItem? EnsureLiveReportNode()
    {
        // ツリーが組み直されてライブノードが切り離されていたら、参照を捨てて作り直す
        if (_liveReportNode is not null && _liveReportNode.Parent is null)
        {
            _liveReportNode = null;
            _liveAttemptNodes.Clear();
            _livePhaseNodesByAttempt.Clear();
            _livePhaseDisplayedCount = 0;
        }
        if (_liveReportNode is not null)
        {
            return _liveReportNode;
        }
        var goalNode = FindLiveGoalNode();
        if (goalNode is null && _liveGoalTitle is not null)
        {
            RefreshGoalTree();
            goalNode = FindLiveGoalNode();
        }
        if (goalNode is null)
        {
            return null;
        }
        _liveReportNode = new System.Windows.Controls.TreeViewItem
        {
            Header = $"サイクル #{_liveCycleNumber}（実行中）",
            Tag = "実行中のサイクルです。完了すると正式な報告に置き換わります。",
            IsExpanded = true,
        };
        goalNode.Items.Add(_liveReportNode);
        goalNode.IsExpanded = true;
        FlushLivePhaseNodes();
        return _liveReportNode;
    }

    /// <summary>
    /// ツリー上に「実行中」の報告ノードと試行ノードを用意し、試行ノードを返す。
    /// 実行フェーズのフェーズノードが既にあれば、その配下に試行ノードを作る。
    /// </summary>
    private System.Windows.Controls.TreeViewItem? EnsureLiveTreeNodes(int attemptNumber)
    {
        var reportNode = EnsureLiveReportNode();
        if (reportNode is null)
        {
            return null;
        }
        FlushLivePhaseNodes();
        if (_liveAttemptNodes.TryGetValue(attemptNumber, out var existing))
        {
            return existing;
        }
        var parent = _livePhaseNodesByAttempt.TryGetValue(attemptNumber, out var phaseNode)
            ? phaseNode
            : reportNode;
        var attemptNode = new System.Windows.Controls.TreeViewItem
        {
            Header = $"試行 {attemptNumber}（実行中／ステップ 0 件）",
            Tag = "実行中の試行です。ツール呼び出しが記録されるたびにステップが増えていきます。",
            IsExpanded = true,
        };
        parent.Items.Add(attemptNode);
        parent.IsExpanded = true;
        _liveAttemptNodes[attemptNumber] = attemptNode;
        return attemptNode;
    }

    /// <summary>
    /// 実行中の短期ゴールのノードをツリーから探す。同名のゴールが複数ある場合は
    /// 最後に追加されたもの（＝今回の実行対象）を返す。
    /// </summary>
    private System.Windows.Controls.TreeViewItem? FindLiveGoalNode()
    {
        if (_liveGoalTitle is null || GoalTree.Items.Count == 0)
        {
            return null;
        }
        var frameworkNode = _activeFrameworkNode
                            ?? GoalTree.Items[0] as System.Windows.Controls.TreeViewItem;
        if (frameworkNode is null)
        {
            return null;
        }
        var prefix = $"短期ゴール: {_liveGoalTitle}";
        System.Windows.Controls.TreeViewItem? found = null;
        foreach (var child in frameworkNode.Items.OfType<System.Windows.Controls.TreeViewItem>())
        {
            if (child.Header is string header && header.StartsWith(prefix, StringComparison.Ordinal))
            {
                found = child;
            }
        }
        return found;
    }

    private void UpdateLiveStatusText()
    {
        if (_livePhase is null)
        {
            LiveStatusText.Text = "実行状況: -";
            return;
        }
        var stateLabel = _livePhase == CyclePhase.WaitingForSupervisor
            ? "確認待ち"
            : _liveCycleActive ? "実行中" : "終了";
        var elapsed = _liveCycleStartedAt is { } startedAt
            ? FormatElapsed(DateTimeOffset.Now - startedAt)
            : "--:--";
        var attempt = _liveAttemptNumber is { } n ? $" / 試行 {n} 回目" : string.Empty;
        var steps = _liveStepCount > 0 ? $" / ステップ {_liveStepCount} 件" : string.Empty;
        var compaction = _liveCompactionNote is not null ? $" / {_liveCompactionNote}" : string.Empty;
        LiveStatusText.Text =
            $"実行状況: {stateLabel} サイクル #{_liveCycleNumber} / フェーズ: {PhaseDisplayName(_livePhase.Value)}{attempt}{steps} / 経過 {elapsed}{compaction}";
    }

    /// <summary>
    /// 文脈圧縮が検出されたら、実行状況の行へ即座に反映する。ワーカーの場合は
    /// ステップ列へのマーカーが StepRecorded 経由で別途届く。確定した記録は
    /// 状態（CompactionEvents）に残り、サイクル完了後のツリー再構築で
    /// サイクルノード配下とルートの圧縮ノードに表示される。
    /// </summary>
    private void OnCompactionRecorded(CompactionEvent compactionEvent)
    {
        _liveCompactionNote =
            $"文脈圧縮（{GoalCycleEngine.CompactionRoleLabel(compactionEvent.Role)}）{compactionEvent.OccurredAt:HH:mm:ss}";
        if (_livePhase is not null)
        {
            UpdateLiveStatusText();
        }
        else
        {
            LiveStatusText.Text = $"実行状況: - / {_liveCompactionNote}";
        }
    }

    private static string PhaseDisplayName(CyclePhase phase) => phase switch
    {
        CyclePhase.Assessing => "現状把握",
        CyclePhase.Proposing => "短期ゴール提案",
        CyclePhase.Executing => "実行",
        CyclePhase.DirectionChecking => "方向確認",
        CyclePhase.Updating => "振り返り",
        CyclePhase.Completed => "完了",
        CyclePhase.Escalated => "エスカレーション",
        CyclePhase.WaitingForSupervisor => "確認待ち",
        _ => phase.ToString(),
    };

    private static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";


    // ===== 共有ナレッジ（Issue #25） =====

    /// <summary>ナレッジ分類リストの1行分（目次情報を持つ）。</summary>
    private sealed class KnowledgeListItem
    {
        public KnowledgeListItem(KnowledgeCategoryInfo info) => Info = info;
        public KnowledgeCategoryInfo Info { get; }
        public override string ToString() =>
            $"{Info.Title}（{Info.Id}）{Info.CharCount} 文字" +
            $"［配布先: {(Info.Roles.Count == 0 ? "なし" : string.Join("/", Info.Roles.Select(KnowledgeRoles.Label)))}］" +
            $"\n{Info.Summary}";
    }

    /// <summary>
    /// ナレッジタブの分類一覧を現在のフォルダの中身へ揃える（目次相当）。
    /// 人間が分類ファイルを直接編集した分も、再読み込みでここに反映される。
    /// </summary>
    private void RefreshKnowledgeList()
    {
        try
        {
            var selectedId = (KnowledgeList.SelectedItem as KnowledgeListItem)?.Info.Id;
            KnowledgeList.Items.Clear();
            foreach (var category in _knowledge.ListCategories())
            {
                var item = new KnowledgeListItem(category);
                KnowledgeList.Items.Add(item);
                if (category.Id == selectedId)
                {
                    KnowledgeList.SelectedItem = item;
                }
            }
            if (KnowledgeList.SelectedItem is null && KnowledgeList.Items.Count > 0)
            {
                KnowledgeList.SelectedIndex = 0;
            }
        }
        catch (Exception ex)
        {
            KnowledgeDetailText.Text = $"共有ナレッジの読み込みに失敗しました: {ex.Message}";
        }
    }

    private void KnowledgeList_SelectionChanged(
        object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (KnowledgeList.SelectedItem is KnowledgeListItem item)
        {
            try
            {
                KnowledgeDetailText.Text =
                    _knowledge.ReadCategoryFileText(item.Info.Id) ?? "（ファイルがありません）";
            }
            catch (Exception ex)
            {
                KnowledgeDetailText.Text = $"読み込みに失敗しました: {ex.Message}";
            }
        }
    }

    private void KnowledgeRefreshButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        RefreshKnowledgeList();
        StatusText.Text = "状態: 共有ナレッジを再読み込みしました";
    }

    /// <summary>ナレッジフォルダをエクスプローラーで開く（分類ファイルの直接編集用）。</summary>
    private void KnowledgeOpenFolderButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            _knowledge.EnsureInitialized();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _knowledge.RootDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: ナレッジフォルダを開けませんでした - {ex.Message}";
        }
    }

    /// <summary>
    /// 整理役を手動で起動する（重複統合・失効・分割・矛盾指摘）。
    /// 変更は更新履歴に残り、消費トークンは全体累計へ積まれる。
    /// </summary>
    private async void KnowledgeCurateButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_knowledgeCurating)
        {
            return;
        }
        _knowledgeCurating = true;
        KnowledgeCurateButton.IsEnabled = false;
        StatusText.Text = "状態: ナレッジ整理役を実行中…";
        try
        {
            var result = await _engine.CurateKnowledgeAsync();
            KnowledgeDetailText.Text = $"■ ナレッジ整理の結果\n{result.Summary}";
            StatusText.Text = "状態: ナレッジ整理が完了しました（変更は更新履歴 history.md に記録済み）";
            RefreshKnowledgeList();
            UpdateTokenUsageDisplay();
            await SaveStateAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: ナレッジ整理に失敗しました - {ex.Message}";
        }
        finally
        {
            _knowledgeCurating = false;
            KnowledgeCurateButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 役割へのナレッジ配布を「直近の配布」一覧の先頭へ積む（上限30件）。
    /// フェーズに属する配布はフェーズ記録にも残るが、窓口・整理役分はここでだけ見える。
    /// </summary>
    private void OnKnowledgeDistributed(KnowledgeDistributionInfo info)
    {
        var titles = info.CategoryTitles.Count == 0
            ? "（本文のある分類なし）"
            : string.Join("、", info.CategoryTitles);
        var unchanged = info.Unchanged ? "（変更なしの注記のみ）" : string.Empty;
        KnowledgeDistributionList.Items.Insert(0,
            $"{info.OccurredAt:HH:mm:ss} {KnowledgeRoles.Label(info.Role)} ← {titles}{unchanged}");
        while (KnowledgeDistributionList.Items.Count > 30)
        {
            KnowledgeDistributionList.Items.RemoveAt(KnowledgeDistributionList.Items.Count - 1);
        }
        // 書き込みで分類の中身が変わっている可能性があるため、一覧の文字数等を揃える
        RefreshKnowledgeList();
    }

    /// <summary>状態を保存する。失敗してもアプリは落とさず、ステータスに表示する。</summary>
    private async Task SaveStateAsync()
    {
        try
        {
            await _store.SaveAsync(_state);
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"状態: 状態の保存に失敗しました - {ex.Message}");
        }
    }

    private async void OnReportProduced(CycleReport report)
    {
        Dispatcher.Invoke(() =>
        {
            // 「実行中」ノードは正式な報告に置き換わるため、ライブ参照を落としてから組み直す
            _liveCycleActive = false;
            _liveReportNode = null;
            _liveAttemptNodes.Clear();
            _livePhaseRecords.Clear();
            _livePhaseNodesByAttempt.Clear();
            _livePhaseDisplayedCount = 0;
            // 報告リストはアクティブな枠組みのものだけを表示する。実行中に切り替えが
            // あった場合、旧枠組みの報告は一覧へ混ぜず、ツリーと一覧の再表示で反映する
            if (ActiveFw is { } framework && framework.Reports.Contains(report))
            {
                var item = new ReportListItem(report, () => FormatReportLine(report));
                ReportsList.Items.Insert(0, item);
                ReportsList.SelectedItem = item;
            }
            RefreshFrameworkCombo();
            RefreshGoalTree();
            RefreshScheduleViews();
            UpdateTokenUsageDisplay();
            UpdateTrayText();
            StatusText.Text = report.NeedsSupervisorAttention
                ? $"状態: 確認待ち - {report.EscalationReason}"
                : $"状態: サイクル {report.CycleNumber} 完了";
            if (report.NeedsSupervisorAttention)
            {
                _trayIcon.ShowBalloonTip(5000, "確認が必要です",
                    report.EscalationReason ?? "サイクル報告を確認してください。",
                    System.Windows.Forms.ToolTipIcon.Warning);
            }
        });
        // サイクル完了ごとに状態を保存する
        await SaveStateAsync();
    }

    // ===== 設定タブ =====

    /// <summary>設定タブの編集行1件（folders.json の生パス＋mode）。</summary>
    private sealed class FolderEditItem : INotifyPropertyChanged
    {
        private WorkFolderMode _mode;

        public FolderEditItem(string path, WorkFolderMode mode)
        {
            Path = path;
            _mode = mode;
        }

        public string Path { get; }

        public WorkFolderMode Mode
        {
            get => _mode;
            set
            {
                _mode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
            }
        }

        public string Display =>
            $"{Path}（{(Mode == WorkFolderMode.ReadWrite ? "読み書き" : "読み取りのみ")}）";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// 対象フォルダ編集の初期値。folders.json があればその生項目、
    /// 無ければ現在の作業ルート1件（保存すると folders.json 化される）。
    /// </summary>
    private void InitializeFolderEditor()
    {
        FolderEditList.ItemsSource = _folderEditItems;
        var folders = _settings.ResolvedWorkFolders;
        if (folders.SourcePath is { } sourcePath)
        {
            foreach (var entry in WorkFolders.LoadRawEntries(sourcePath))
            {
                _folderEditItems.Add(new FolderEditItem(entry.Path, entry.Mode));
            }
            FolderEditStatusText.Text = string.Equals(
                    sourcePath, WorkFolders.CanonicalPath, StringComparison.OrdinalIgnoreCase)
                ? $"保存先: {sourcePath}（exe と同じフォルダ）。保存しても反映は再起動後です。"
                : $"現在読んでいるのは {sourcePath} ですが、保存先は exe と同じフォルダの " +
                  $"{WorkFolders.CanonicalPath} です（保存後はそちらが優先され、" +
                  "旧ファイルは読まれなくなります）。反映は再起動後です。";
        }
        else
        {
            _folderEditItems.Add(new FolderEditItem(
                folders.Primary.Path, WorkFolderMode.ReadWrite));
            FolderEditStatusText.Text =
                "folders.json はまだありません。保存すると " +
                $"{WorkFolders.DefaultSavePath} に作成され、反映は再起動後です。";
        }
    }

    /// <summary>現在の設定表示を組み立て直す（キー類は伏せ字）。</summary>
    private void RefreshSettingsTab()
    {
        SettingsReportText.Text = SettingsReport.Build(
            _settings, _runnerName, ToolStatusLines());
    }

    private void SettingsRefreshButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        RefreshSettingsTab();
        StatusText.Text = "状態: 設定表示を再読み込みしました（設定ファイルの変更反映は再起動後）";
    }

    private void FolderBrowseButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "対象フォルダを選択",
        };
        if (dialog.ShowDialog(this) == true)
        {
            FolderPathBox.Text = dialog.FolderName;
        }
    }

    private void FolderAddButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var path = FolderPathBox.Text.Trim();
        if (path.Length == 0)
        {
            FolderEditStatusText.Text = "追加するフォルダのパスを入力してください。";
            return;
        }
        var mode = FolderModeCombo.SelectedItem is System.Windows.Controls.ComboBoxItem
            { Tag: "readwrite" }
            ? WorkFolderMode.ReadWrite
            : WorkFolderMode.ReadOnly;
        _folderEditItems.Add(new FolderEditItem(path, mode));
        FolderPathBox.Text = string.Empty;
        FolderEditStatusText.Text =
            "追加しました。保存するまでは folders.json に反映されません。";
    }

    private void FolderToggleModeButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (FolderEditList.SelectedItem is FolderEditItem item)
        {
            item.Mode = item.Mode == WorkFolderMode.ReadWrite
                ? WorkFolderMode.ReadOnly
                : WorkFolderMode.ReadWrite;
        }
    }

    private void FolderRemoveButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (FolderEditList.SelectedItem is FolderEditItem item)
        {
            _folderEditItems.Remove(item);
        }
    }

    /// <summary>
    /// 対象フォルダ一覧を folders.json へ保存する。保存先は常に exe と
    /// 同じフォルダ（既存ファイルが %AppData% 側にあってもこちらへ寄せる。
    /// 探索で exe 側が優先されるため、旧ファイルは残っても読まれない）。
    /// 存在確認の警告があれば確認を挟み、反映は再起動後である旨を表示する。
    /// </summary>
    private void FolderSaveButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var entries = _folderEditItems
            .Select(item => new WorkFolderEntry(item.Path, item.Mode))
            .ToList();
        var warnings = WorkFolders.ValidateEntries(entries);
        if (warnings.Count > 0)
        {
            var answer = System.Windows.MessageBox.Show(
                this,
                "次の警告があります。このまま保存しますか？\n\n" +
                string.Join("\n", warnings.Select(warning => $"- {warning}")),
                "folders.json の保存",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (answer != System.Windows.MessageBoxResult.Yes)
            {
                FolderEditStatusText.Text = "保存を取りやめました。";
                return;
            }
        }
        var savePath = WorkFolders.DefaultSavePath;
        try
        {
            WorkFolders.Save(savePath, entries);
            FolderEditStatusText.Text =
                $"保存しました: {savePath}。反映は再起動後です" +
                (warnings.Count > 0 ? $"（警告 {warnings.Count} 件あり）" : string.Empty);
            StatusText.Text = "状態: folders.json を保存しました（反映は再起動後）";
        }
        catch (Exception ex)
        {
            FolderEditStatusText.Text = $"保存に失敗しました: {ex.Message}";
        }
    }

    private void OpenDotEnvButton_Click(object sender, System.Windows.RoutedEventArgs e) =>
        OpenConfigFile(DotEnv.SourcePath, ".env");

    private void OpenFoldersJsonButton_Click(object sender, System.Windows.RoutedEventArgs e) =>
        OpenConfigFile(
            _settings.ResolvedWorkFolders.SourcePath ?? WorkFolders.FindExistingPath(),
            "folders.json");

    /// <summary>設定ファイルを既定のエディタで開く。無ければその旨を表示する。</summary>
    private void OpenConfigFile(string? path, string displayName)
    {
        if (path is null || !System.IO.File.Exists(path))
        {
            StatusText.Text =
                $"状態: {displayName} が見つかりません（探索順は exe と同じフォルダ → %AppData%\\WindowsAutonomousAgent\\）";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: {displayName} を開けませんでした - {ex.Message}";
        }
    }

    /// <summary>
    /// 最小化ボタンでトレイに格納する（ウィンドウを隠し、エンジンは継続）。
    /// 復帰はトレイアイコンのダブルクリック／メニューの「開く」から。
    /// </summary>
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (_exitRequested || WindowState != System.Windows.WindowState.Minimized)
        {
            return;
        }
        Hide();
        _trayIcon.ShowBalloonTip(3000, "Windows Autonomous Agent",
            "トレイに格納しました。処理は継続しています。",
            System.Windows.Forms.ToolTipIcon.Info);
    }

    /// <summary>
    /// 閉じるボタンは確認ダイアログを経て完全終了する。キャンセルしたら
    /// 何もしない。作業中でも終了でき、状態は保存されて再起動後に再開できる。
    /// </summary>
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        // 終了処理の最中は、保存とループ停止が終わるまでウィンドウを残す
        e.Cancel = true;
        if (_exitRequested)
        {
            return;
        }
        var workInProgress = ExitConfirmation.IsWorkInProgress(
            _engine.RunState, _liveCycleActive, _chatSending);
        var result = System.Windows.MessageBox.Show(
            this,
            ExitConfirmation.BuildMessage(workInProgress, ActiveFw?.Goal.Title),
            "終了の確認",
            System.Windows.MessageBoxButton.YesNo,
            System.Windows.MessageBoxImage.Question,
            System.Windows.MessageBoxResult.No);
        if (result == System.Windows.MessageBoxResult.Yes)
        {
            ExitApp();
        }
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = System.Windows.WindowState.Normal;
        Activate();
    }

    /// <summary>
    /// 完全終了（閉じるボタンの確認後と、トレイメニューの「終了」から）。
    /// 常駐ループを協調的に止め、状態を保存してから終了する。
    /// </summary>
    private async void ExitApp()
    {
        if (_exitRequested)
        {
            return;
        }
        _exitRequested = true;
        await _engine.StopLoopAsync();
        await SaveStateAsync();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        System.Windows.Application.Current.Shutdown();
    }
}
