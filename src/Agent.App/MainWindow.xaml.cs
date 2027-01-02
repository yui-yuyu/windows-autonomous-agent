using System.ComponentModel;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Runners.Dummy;
using Agent.Runners.Maf;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.State;
using Agent.Core.Tools;
using static Agent.App.ReportPresentation;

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
    private string? _stateLoadNotice;
    private bool _stateRestored;
    // 設定画面（別ウィンドウ。開いている間は1つだけ）
    private SettingsWindow? _settingsWindow;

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
        SetRequestControlsEnabled(false);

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
        // 途中経過の通知先（計測・usage・圧縮・ナレッジ配布・診断等）は
        // 組み立て側で生成してランナーへ注入し、購読もこちらで行う
        // （Issue #53 続き）。計測ログファイルへの追記もこの観測先が担う
        var observer = new RunnerEventHub(_settings.LogDirectory);
        var useMaf = _settings.HasModelConfiguration;
        RunnerSet runners = useMaf
            ? MafRunnerFactory.Create(
                _settings, observer, toolSetup: _toolSetup, knowledgeStore: _knowledge)
            : DummyRunnerFactory.Create(observer, _knowledge, _settings, _toolSetup);
        if (useMaf)
        {
            // 継続セッションの診断（復元失敗・保存失敗等）を画面にも出す
            observer.DiagnosticLog += message => Dispatcher.Invoke(
                () => StatusText.Text = $"状態: {message}");
        }
        _runnerName = useMaf
            ? _settings.ResolvedModelProvider == ModelProvider.MetaModelApi
                ? $"MAF（Meta Model API / {_settings.ResolvedMetaModel}）"
                : "MAF（Azure OpenAI）"
            : _settings.ModelConfigurationError is { } configurationError
                ? $"ダミー（設定エラー: {configurationError}）"
                : "ダミー";
        // 利用側へは役割別インターフェースだけを渡す（Issue #53）。
        // プランナー／ワーカーは枠組みごとのインスタンスのため、
        // エンジンとブリッジへはレジストリを渡し、対象枠組みのものを
        // 都度取得させる。検証者・整理役はそれぞれ直接渡し、
        // 途中経過イベントは観測先（RunnerEventHub）から購読する
        _engine = new GoalCycleEngine(
            frameworkRunners: runners.FrameworkRunners,
            verifier: runners.Verifier,
            curator: runners.Curator, runnerEvents: observer,
            _state, _settings.ResolvedMaxFeasibilityRounds,
            stagnationCycleLimit: _settings.ResolvedStagnationCycleLimit,
            frameworksRoot: _settings.ResolvedFrameworksRoot, canRun: () => _store.CanSave);
        // 窓口の枠組みツール（Phase C）: 状態への作用はブリッジ経由でエンジン／
        // 状態ストアを通す。窓口ランナーの生成時に作用先を渡し、窓口セッションの
        // 関数ツール（MAF）／ダミーのツール相当経路から使えるようにする
        var frontActions = new FrontDeskActionBridge(
            _engine, runners.FrameworkRunners, _settings.ResolvedWorkFolders.Summary);
        var frontDeskRunner = runners.CreateFrontDesk(frontActions);
        // 会話層（Phase C、汎用化は Issue #33）: 入口アダプタと作業層の仲介役。
        // 画面チャットは入口の1実装（デバッグ・観測用）として登録し、
        // 完了・確認待ち・エラー時の報告は依頼を受けた入口へ配達される
        // 受信箱・送信箱の状態遷移ごとに保存し、処理途中で落ちても
        // 未処理・未配達を再起動後に再開できるようにする（Issue #41）
        _frontDesk = new FrontDeskService(
            frontDeskRunner, _engine, frontActions, persistAsync: SaveStateAsync);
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
        observer.FrontDeskToolCalled += info => Dispatcher.BeginInvoke(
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
        menu.Items.Add("終了", null, (_, _) =>
        {
            if (_store.CanSave)
            {
                ExitApp();
            }
            else
            {
                Close(); // 保存保留時はトレイからも終了確認を通す
            }
        });
        StateChanged += Window_StateChanged;
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();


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

        var loaded = await _store.LoadAsync();
        CopyStateInto(_state, loaded.State);
        _stateRestored = loaded.Status == StateLoadStatus.Restored && loaded.State.Frameworks.Count > 0;
        _stateLoadNotice = loaded.Status switch
        {
            StateLoadStatus.ReadFailed => $"状態: 読み込みに失敗したため、新規状態で起動しました。保存を保留しています - {loaded.Error}",
            StateLoadStatus.Invalid or StateLoadStatus.Blank when loaded.BackupPath is null =>
                $"状態: 原本の保全に失敗したため、新規状態で起動し、保存を保留しています - {loaded.Error}",
            StateLoadStatus.Invalid => $"状態: 状態ファイルが不正なため、新規状態で起動しました。バックアップ: {loaded.BackupPath}",
            StateLoadStatus.Blank => $"状態: 状態ファイルが空白のため、新規状態で起動しました。バックアップ: {loaded.BackupPath}",
            _ => null,
        };
        StatusText.ToolTip = _stateLoadNotice;
        RefreshFromState();
        if (!_engine.CanRun)
        {
            SaveWarning.Text = SaveBlockedWarning;
            SaveWarning.Visibility = System.Windows.Visibility.Visible;
            RunStateText.Text = "稼働状態: 保存保留中";
            return;
        }
        SetRequestControlsEnabled(true);
        // 永続受信箱・送信箱の未処理・未配達を再開する（Issue #41）。
        // 画面表示を止めないため待たずに回し、返答・報告は
        // アダプタ投稿と ReportDelivered 経由で画面へ反映される
        _ = _frontDesk.ResumePendingAsync();
        // 常駐ループを開始する（Issue #31）。未完了ゴールがあれば自動で回り、
        // 無ければ待機するだけ。一時停止中だった場合は停止したままになる
        _engine.StartLoop();
        UpdateRunStateText();
    }

    private void SetRequestControlsEnabled(bool enabled)
    {
        ChatInputBox.IsEnabled = ChatSendButton.IsEnabled = enabled;
        GoalTitleBox.IsEnabled = AddGoalButton.IsEnabled = enabled;
        KnowledgeCurateButton.IsEnabled = enabled;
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
        target.InboxEvents.Clear();
        target.InboxEvents.AddRange(source.InboxEvents ?? new());
        target.OutboxMessages.Clear();
        target.OutboxMessages.AddRange(source.OutboxMessages ?? new());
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
            StatusText.Text = _stateLoadNotice ?? (_stateRestored
                    ? $"状態: 前回の状態を復元しました（枠組み {_state.Frameworks.Count} 件、アクティブな枠組みの完了サイクル {ActiveFw?.CycleCount ?? 0} 件、最終更新 {_state.LastUpdatedAt:yyyy/MM/dd HH:mm}）／ ランナー: {_runnerName}"
                    : $"状態: ゴール未登録（窓口チャットか「ゴール追加」で登録すると自動で作業が始まります）／ ランナー: {_runnerName}");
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
                ReportsList.Items.Insert(0, new ReportListItem(report, () => FormatReportLine(report, ActiveFw)));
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

        foreach (var shortGoal in framework.ShortTermGoals)
        {
            var goalNode = BuildShortTermGoalNode(shortGoal, roadmap);
            node.Items.Add(goalNode);
            foreach (var report in framework.Reports.Where(r => r.ShortTermGoalId == shortGoal.Id))
            {
                goalNode.Items.Add(CreateTreeItem(BuildReportNode(report, ActiveFw)));
            }
        }
        // 短期ゴール決定前の中止報告は枠組みの直下に表示する。
        foreach (var report in framework.Reports.Where(r => r.ShortTermGoalId is null))
        {
            node.Items.Add(CreateTreeItem(BuildReportNode(report, ActiveFw)));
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

    private static System.Windows.Controls.TreeViewItem CreateTreeItem(ReportNode node)
    {
        var item = new System.Windows.Controls.TreeViewItem
        {
            Header = node.Header,
            Tag = node.Detail,
        };
        foreach (var child in node.Children)
        {
            item.Items.Add(CreateTreeItem(child));
        }
        return item;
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
            : FormatReportDetail(report, ActiveFw);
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
        DetailText.Text = FormatReportDetail(report, ActiveFw);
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
            DetailText.Text = FormatReportDetail(selected, ActiveFw);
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
        if (!_engine.CanRun || text.Length == 0 || _chatSending)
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

    /// <summary>ツール配置状態の行（設定画面の表示用）。</summary>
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
    /// 対象フォルダや警告の詳細は設定画面で読める形にし、ここは短く保つ。
    /// </summary>
    private void RefreshToolsStatus()
    {
        var folders = _settings.ResolvedWorkFolders;
        var warningNote = folders.Warnings.Count == 0
            ? string.Empty
            : $"／フォルダ設定の警告 {folders.Warnings.Count} 件（設定画面参照）";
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
        _settingsWindow?.TryRefreshCurrentSettings();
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
        var usage = FormatTokens(totals.InputTokens, totals.OutputTokens, totals.TotalTokens,
            totals.CachedReadTokens, totals.CacheWriteTokens);
        TokenUsageText.Text = $"累計トークン: {usage}{frameworkNote}";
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
            attemptNode.Items.Add(CreateTreeItem(BuildStepNode(info.Step)));
            attemptNode.Header = LiveAttemptHeader(info.AttemptNumber, attemptNode.Items.Count);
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
        var phaseNode = CreateTreeItem(BuildPhaseNode(record));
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
        _liveReportNode = CreateTreeItem(BuildLiveReportNode(_liveCycleNumber));
        _liveReportNode.IsExpanded = true;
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
        var attemptNode = CreateTreeItem(BuildLiveAttemptNode(attemptNumber));
        attemptNode.IsExpanded = true;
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
    private bool RefreshKnowledgeList()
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
            return true;
        }
        catch (Exception ex)
        {
            KnowledgeDetailText.Text = $"共有ナレッジの読み込みに失敗しました: {ex.Message}";
            return false;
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
        StatusText.Text = "状態: " + KnowledgeReload.Execute(_knowledge, RefreshKnowledgeList);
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
    private async Task<StateSaveResult> SaveStateAsync()
    {
        try
        {
            return await _store.SaveAsync(_state);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"状態: 状態の保存に失敗しました - {ex.Message}");
            return StateSaveResult.Failed;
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
                var item = new ReportListItem(report, () => FormatReportLine(report, ActiveFw));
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

    // ===== 設定画面 =====

    /// <summary>
    /// 設定画面（別ウィンドウ）を開く。既に開いていれば前面に出す。
    /// カテゴリは現在の設定／対象フォルダ／人格（Issue #52）。
    /// </summary>
    private void OpenSettingsButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            if (_settingsWindow is not null)
            {
                _settingsWindow.Activate();
                return;
            }
            _settingsWindow = new SettingsWindow(
                _settings, _runnerName, ToolStatusLines,
                message => StatusText.Text = message)
            {
                Owner = this,
            };
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
            _settingsWindow.Show();
        }
        catch (Exception ex)
        {
            _settingsWindow = null;
            var logPath = DiagnosticLog.Write("設定画面の表示", ex, _settings.LogDirectory);
            var logNote = logPath is null
                ? "診断ログを保存できませんでした。"
                : $"診断ログ: {logPath}";
            StatusText.Text =
                $"状態: 設定画面を開けませんでした - {ex.GetBaseException().Message}（{logNote}）";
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

    private const string SaveBlockedWarning =
        "保存保留中のため、依頼受付と自律実行を停止しています。再起動すると新規変更は失われます。" +
        "状態ファイルの原本を保全し、読み取り権限と保存先を確認してから再起動して復元を再試行してください。";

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
            _store.CanSave
                ? ExitConfirmation.BuildMessage(workInProgress, ActiveFw?.Goal.Title)
                : SaveBlockedWarning + "\n\n終了しますか？",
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
