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

namespace Agent.App;

/// <summary>起動ごとに一組の状態・ランナー・エンジン・窓口を所有する。</summary>
internal sealed class AppRuntime
{
    public AgentSettings Settings { get; } = new AgentSettingsLoader().Load();
    public AgentState State { get; } = new();
    private readonly AgentStateStore _store;
    public bool CanSave => _store.CanSave;
    public ToolSetup Tools { get; }
    public KnowledgeStore Knowledge { get; }
    public RunnerSelection Selection { get; }
    public RunnerEventHub Observer { get; }
    public GoalCycleEngine Engine { get; }
    public FrontDeskService FrontDesk { get; }

    public event Action? ChatPosted;
    public event Action<string>? SaveFailed;

    public AppRuntime()
    {
        _store = new AgentStateStore(Settings.StateFilePath);
        _saves = new StateSaveQueue(WriteStateAsync);
        // ツール台帳（tools.json）を読み込む。検証は OnLoaded で非同期に行い、
        // ランナーは実行時点の検証結果を参照する（検証OKなツールだけが渡る）
        Tools = ToolSetup.Load();
        // 共有ナレッジ（Issue #25）: 枠組み横断の知識ストア。ランナーと画面で
        // 同じ実体を共有し、配布・書き込み・整理・表示を一貫させる
        Knowledge = new KnowledgeStore(Settings.ResolvedKnowledgeRoot);
        Selection = RunnerSelection.From(Settings);
        Observer = new RunnerEventHub(Settings.LogDirectory);
        RunnerSet runners = Selection.UseMaf
            ? MafRunnerFactory.Create(
                Settings, Observer, toolSetup: Tools, knowledgeStore: Knowledge)
            : DummyRunnerFactory.Create(Observer, Knowledge, Settings, Tools);
        // プランナー／ワーカーは枠組みごとのインスタンスのため、
        // エンジンとブリッジへはレジストリを渡し、対象枠組みのものを
        // 都度取得させる。検証者・整理役はそれぞれ直接渡し、
        // 途中経過イベントは観測先（RunnerEventHub）から購読する
        Engine = new GoalCycleEngine(
            frameworkRunners: runners.FrameworkRunners,
            verifier: runners.Verifier,
            curator: runners.Curator, runnerEvents: Observer,
            State, Settings.ResolvedMaxFeasibilityRounds,
            stagnationCycleLimit: Settings.ResolvedStagnationCycleLimit,
            frameworksRoot: Settings.ResolvedFrameworksRoot, canRun: () => _store.CanSave);
        // 窓口の枠組みツール（Phase C）: 状態への作用はブリッジ経由でエンジン／
        // 状態ストアを通す。窓口ランナーの生成時に作用先を渡し、窓口セッションの
        // 関数ツール（MAF）／ダミーのツール相当経路から使えるようにする
        var frontActions = new FrontDeskActionBridge(
            Engine, runners.FrameworkRunners, Settings.ResolvedWorkFolders.Summary);
        var frontDeskRunner = runners.CreateFrontDesk(frontActions);
        // 会話層（Phase C、汎用化は Issue #33）: 入口アダプタと作業層の仲介役。
        // 画面チャットは入口の1実装（デバッグ・観測用）として登録し、
        // 完了・確認待ち・エラー時の報告は依頼を受けた入口へ配達される
        // 受信箱・送信箱の状態遷移ごとに保存し、処理途中で落ちても
        // 未処理・未配達を再起動後に再開できるようにする（Issue #41）
        FrontDesk = new FrontDeskService(
            frontDeskRunner, Engine, frontActions, persistAsync: SaveStateAsync);
        FrontDesk.RegisterAdapter(new ScreenConversationAdapter((_, _) => ChatPosted?.Invoke()));
    }

    public async Task<StateLoadResult> RestoreAsync()
    {
        var loaded = await _store.LoadAsync();
        // エンジンが保持するインスタンスを差し替えずに復元する。
        CopyStateInto(State, loaded.State);
        return loaded;
    }

    private readonly StateSaveQueue _saves;
    private TaskScheduler? _scheduler;
    private Task? _stop;
    private Task? _resume;
    private readonly CancellationTokenSource _startup = new();
    private Task? _validation;

    public Task ValidateToolsAsync() => _validation ??= Tools.ValidateAsync(_startup.Token);

    // 画面の初期表示と購読が済んでから、永続化の購読と常駐処理を開始する。
    public void Start()
    {
        if (!Engine.CanRun || _resume != null || _stop != null) return;
        if (SynchronizationContext.Current != null)
            _scheduler = TaskScheduler.FromCurrentSynchronizationContext();
        Engine.ReportProduced += SaveReport;
        Engine.ScheduleChanged += QueueSave;
        FrontDesk.ReportDelivered += SaveDelivery;
        _resume = FrontDesk.StartAsync();
        Engine.StartLoop();
    }

    public Task StopAsync() => _stop ??= StopCoreAsync();

    private async Task StopCoreAsync()
    {
        AppShutdown.Begin(Engine, Tools.Approvals);
        _startup.Cancel();
        if (_validation != null)
        {
            try { await _validation; }
            catch (OperationCanceledException) when (_startup.IsCancellationRequested) { }
        }
        _startup.Dispose();
        await FrontDesk.StopTurnsAsync();
        if (_resume != null)
        {
            try { await _resume; }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Engine.LogForDiagnostics(ex.Message); }
        }
        await Engine.StopLoopAsync();
        await FrontDesk.StopAsync();
        Engine.ReportProduced -= SaveReport;
        Engine.ScheduleChanged -= QueueSave;
        FrontDesk.ReportDelivered -= SaveDelivery;
        await _saves.FlushAndCloseAsync();
    }

    // サイクル完了は即時、予定変更・配達は従来どおり表示更新の後に保存する。
    private void SaveReport(CycleReport report) => _ = SaveStateAsync();
    private void SaveDelivery(DeliveredReport _) => QueueSave();

    private void QueueSave() => _ = _saves.SaveAsync(_scheduler);

    public Task<StateSaveResult> SaveStateAsync() => _saves.SaveAsync();

    private async Task<StateSaveResult> WriteStateAsync()
    {
        try
        {
            return await _store.SaveAsync(State);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SaveFailed?.Invoke(ex.Message);
            return StateSaveResult.Failed;
        }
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
}
