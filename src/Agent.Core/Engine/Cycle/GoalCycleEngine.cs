using System.Diagnostics;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;

namespace Agent.Core.Engine.Cycle;

/// <summary>ゴールサイクルのフェーズ（外側の状態遷移はコードで固定）。</summary>
public enum CyclePhase
{
    Assessing,
    Proposing,
    Executing,
    DirectionChecking,
    Updating,
    Completed,
    Escalated,
    /// <summary>確認型事項について上司役の応答を待っている（次サイクルへ進まない）。</summary>
    WaitingForSupervisor,
}

/// <summary>
/// 常駐ループの稼働状態（Issue #31）。開始ボタンは廃止し、ループはアプリ起動時から
/// エンジンが所有して回し続ける。未完了ゴールが無ければ待機するだけで LLM は
/// 呼ばれないため、この状態表示が「今なぜ動いていない／動いているか」の答えになる。
/// </summary>
public enum EngineRunState
{
    /// <summary>待機中（アクティブな未完了ゴールが無い／達成済み／アーカイブ済み）。</summary>
    Waiting,
    /// <summary>稼働中（サイクル実行中、または次サイクルへ進む途中）。</summary>
    Running,
    /// <summary>一時停止中（上司役の指示。状態に保存され再起動後も維持される）。</summary>
    Paused,
    /// <summary>確認待ち（上司役の応答があるまで次サイクルへ進まない）。</summary>
    WaitingForSupervisor,
    /// <summary>エラー停止（ループが例外で落ちた。窓口の再開指示で再起動する）。</summary>
    Error,
}

/// <summary>
/// ゴールサイクル: 現状把握 → 短期ゴール生成 → 実行 → 方向確認 → 振り返り・状態更新 → 継続判定。
/// 内側の実行だけを役割別ランナー（プランナー／ワーカー／検証者／整理役）に委ねる。
/// 検証者は方向確認専任（Issue #30）: ワーカーが短期ゴールを終えたら、目的・範囲から
/// 外れた作業をしていないかを粗い2値で確認する。合否の物差しとしての検証基準と
/// 検証不合格→改善リトライのループは廃止し、完了の判断はワーカーの自己確認と
/// プランナーのステップ評価で行う。品質確認は作業ステップ／スキルの中で行う。
/// 軽微な逸脱はプランナーへの結果報告に含め、次の短期ゴールで軌道修正する。
/// 重大な逸脱（目的と無関係な作業、非ゴール違反、インジェクションの疑い）は
/// プランナー判断を待たず、提案形式で確認待ちにする。
/// 確認型事項（重大な逸脱・ゴールの実現可能性の往復上限・長期ゴール変更提案など）が
/// 出たサイクルでは確認待ちで停止し、上司役の応答（承認／方向修正／やり直し／
/// ゴール更新）があるまで次へ進まない。
/// ロードマップ: 長期ゴールが有効でロードマップが無い場合はサイクル開始前に生成し、
/// 短期ゴールはロードマップのステップに紐づけて切り出す。振り返りではステップ状態を
/// 評価・更新し、全ステップ完了かつ完了条件を満たせば長期ゴールを達成（Achieved）と
/// して完了報告を出し、待機へ戻る（常駐ループは止まらない）。
/// プランナーへの申し送り: 提案にロードマップ改訂案が含まれていた場合は、軽微な改訂を
/// 理由つきで自律適用し（版と改訂記録を更新）、範囲を超える改訂は適用せず長期ゴール
/// 変更提案として確認待ちへ回す。サイクルの最後には結果をプランナーへ報告し、
/// 次の提案の前に文脈へ蓄積させる（Phase A）。
/// </summary>
public sealed class GoalCycleEngine
{
    // プランナー／ワーカーは枠組みごとのインスタンスのため、レジストリから
    // 対象枠組みのものを都度取得する（同じ枠組みでは同じ実体が返る）
    private readonly IFrameworkRunnerRegistry _frameworkRunners;
    private readonly IVerifierRunner _verifier;
    private readonly ICuratorRunner _curator;
    private readonly IRunnerEvents _runnerEvents;
    private readonly AgentState _state;
    private readonly int _maxFeasibilityRounds;
    private readonly int _stagnationCycleLimit;
    private readonly string _frameworksRoot;
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _instructionLock = new();

    // ライブ更新用の実行中コンテキスト（サイクルは同時に1つだけ走る前提）
    private int _activeCycleNumber;
    private int _activeAttemptNumber;
    private string? _activeGoalTitle;
    private TokenUsage _liveUsage = TokenUsage.Zero;

    // 窓口からの協調的キャンセル用: 実行中サイクルへのリンク CTS と中止理由、
    // 中止報告を組み立てるための実行中コンテキスト
    // 実行中サイクルが対象とする枠組み。切り替えが起きても、実行中サイクルの
    // 報告・進捗はこの枠組みへ帰属させる（切り替えは次サイクルから効く）。
    private GoalFramework? _cycleFramework;

    private CancellationTokenSource? _activeCycleCts;
    private string? _supervisorCancelReason;
    private DateTimeOffset _activeCycleStartedAt;
    private List<CycleAttempt> _activeAttempts = new();
    private TokenUsage _activeAttemptsUsage = TokenUsage.Zero;
    private List<PhaseRecord> _activePhases = new();

    // 実行中フェーズの役割へ渡された共有ナレッジ分類（フェーズ記録へ添付して消費する）。
    // 窓口・整理役への配布はフェーズに属さないため、ここには積まず画面へだけ流す。
    private readonly List<string> _phaseKnowledgeCategories = new();

    // 実行中フェーズの API 呼び出し計測（Issue #42）。ランナーの計測イベントで
    // 積み、フェーズ記録へ添付して消費する。窓口・整理役の呼び出しはフェーズに
    // 属さないため積まない（計測ログには残る）。
    private readonly List<ApiCallTiming> _phaseApiCalls = new();

    // 常駐ループ（Issue #31）: 所有は画面ではなくエンジン。アプリ起動時に
    // StartLoop で開始し、完全終了時に StopLoopAsync で協調的に止める。
    // トレイ格納中も生き続ける。例外で落ちたらエラー停止として記録し、
    // 窓口の resume_framework（Resume）で再起動できる。
    private readonly object _loopLock = new();
    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    // 定時実行の発火判定は、サイクル実行中でもキューへ溜められるよう
    // ループ本体とは別のタスクで定期的に回す（Issue #32）
    private Task? _scheduleCheckTask;
    private readonly object _scheduleLock = new();
    private EngineRunState _runState = EngineRunState.Waiting;
    private string? _loopError;

    public GoalCycleEngine(
        IFrameworkRunnerRegistry frameworkRunners, IVerifierRunner verifier,
        ICuratorRunner curator, IRunnerEvents runnerEvents,
        AgentState state, int maxFeasibilityRounds = 2,
        Func<DateTimeOffset>? clock = null, int stagnationCycleLimit = 5,
        string? frameworksRoot = null)
    {
        _frameworkRunners = frameworkRunners
            ?? throw new ArgumentNullException(nameof(frameworkRunners));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
        _curator = curator ?? throw new ArgumentNullException(nameof(curator));
        _runnerEvents = runnerEvents ?? throw new ArgumentNullException(nameof(runnerEvents));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _maxFeasibilityRounds = Math.Max(0, maxFeasibilityRounds);
        _stagnationCycleLimit = Math.Max(0, stagnationCycleLimit);
        // 枠組み専用フォルダの親（Issue #39）。未指定なら sessions／logs と
        // 同じ保存領域の既定を使う（アプリ側は設定の解決値を渡す）
        _frameworksRoot = string.IsNullOrWhiteSpace(frameworksRoot)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WindowsAutonomousAgent", "frameworks")
            : Path.GetFullPath(frameworksRoot);
        // 時刻判定は差し替え可能にする（定時実行の発火判定をテストで再現するため）
        _clock = clock ?? (() => DateTimeOffset.Now);

        // ランナーからの途中経過（ステップ記録・API 呼び出し完了）を、
        // サイクルの文脈を付けて画面向けイベントへ中継する
        _runnerEvents.StepRecorded += step => SafeInvoke(() =>
            StepRecorded?.Invoke(new StepRecordedInfo(
                _activeCycleNumber, Math.Max(1, _activeAttemptNumber), _activeGoalTitle, step)));
        _runnerEvents.ApiCallCompleted += usage =>
        {
            if (_activeCycleNumber <= 0)
            {
                return;
            }
            _liveUsage = _liveUsage.Add(usage).Normalized();
            EmitTokenProgress();
        };
        _runnerEvents.ApiCallMeasured += timing =>
        {
            if (_activeCycleNumber > 0
                && timing.Role is "プランナー" or "ワーカー" or "検証者")
            {
                lock (_phaseApiCalls)
                {
                    _phaseApiCalls.Add(timing);
                }
            }
        };
        _runnerEvents.CompactionDetected += OnRunnerCompactionDetected;
        _runnerEvents.KnowledgeDistributed += OnRunnerKnowledgeDistributed;
    }

    /// <summary>
    /// 役割への共有ナレッジ配布の記録と中継（Issue #25）。プランナー／ワーカー／
    /// 検証への配布は、実行中フェーズの記録へ「渡したナレッジ分類」として残す。
    /// 窓口（指示役兼任）・整理役への配布はフェーズに属さないため画面へだけ流す。
    /// </summary>
    private void OnRunnerKnowledgeDistributed(KnowledgeDistributionInfo info)
    {
        if (info.Role is KnowledgeRole.Planner or KnowledgeRole.Worker or KnowledgeRole.Verifier)
        {
            foreach (var title in info.CategoryTitles)
            {
                var entry = info.Unchanged ? $"{title}（変更なし）" : title;
                if (!_phaseKnowledgeCategories.Contains(entry))
                {
                    _phaseKnowledgeCategories.Add(entry);
                }
            }
        }
        SafeInvoke(() => KnowledgeDistributed?.Invoke(info));
    }

    /// <summary>
    /// ナレッジ整理役を起動する（画面からの手動トリガー。Issue #25）。
    /// 消費トークンは全体累計へ積む（枠組み横断の作業のため枠組み累計には積まない）。
    /// </summary>
    public async Task<KnowledgeCurationResult> CurateKnowledgeAsync(
        CancellationToken cancellationToken = default)
    {
        var result = await _curator.CurateKnowledgeAsync(cancellationToken);
        _state.AddUsage(result.Usage);
        Log?.Invoke($"ナレッジ整理が完了しました: {TruncateText(result.Summary, 200)}");
        return result;
    }

    /// <summary>状態に残す文脈圧縮の記録の上限（古いものから落とす）。</summary>
    private const int MaxCompactionEvents = 100;

    /// <summary>
    /// 継続セッションで文脈圧縮が発動したときの記録と中継。状態へ記録し
    /// （CompactionEvents、上限つき）、ワーカーの場合は実行中試行のステップ列へ
    /// マーカーとしてライブ表示にも流す。サイクル実行中でない場合（待機中の
    /// 窓口チャット等）はサイクル番号を 0 として記録する。
    /// </summary>
    private void OnRunnerCompactionDetected(CompactionDetectedInfo info)
    {
        var inCycle = _activeCycleNumber > 0
                      && Phase is not CyclePhase.Completed and not CyclePhase.WaitingForSupervisor;
        var compactionEvent = new CompactionEvent
        {
            Role = info.Role,
            CycleNumber = inCycle ? _activeCycleNumber : 0,
            AttemptNumber = info.Role == CompactionRole.Worker && inCycle
                ? Math.Max(1, _activeAttemptNumber)
                : null,
            OccurredAt = DateTimeOffset.Now,
            SummaryInputTokens = info.SummaryInputTokens,
            PostCompactionInputTokens = info.PostCompactionInputTokens,
        };
        // 記録先は対象の枠組み（実行中サイクルの枠組み、無ければアクティブな枠組み）。
        // 枠組みが1つも無い場合（ゴール未登録での窓口チャット等）は記録を残さない。
        var compactionFramework = _cycleFramework ?? _state.ActiveFramework;
        if (compactionFramework is not null)
        {
            compactionFramework.CompactionEvents.Add(compactionEvent);
            while (compactionFramework.CompactionEvents.Count > MaxCompactionEvents)
            {
                compactionFramework.CompactionEvents.RemoveAt(0);
            }
        }
        Log?.Invoke($"文脈圧縮が発生しました（{CompactionRoleLabel(info.Role)}）: " +
                    CompactionMarker.BuildSummary(
                        info.SummaryInputTokens, info.PostCompactionInputTokens));
        if (compactionEvent.Role == CompactionRole.Worker
            && compactionEvent.AttemptNumber is { } attemptNumber
            && Phase == CyclePhase.Executing)
        {
            // ライブ表示用に、実行中試行のステップ列へマーカーを流す
            // （確定した試行記録では、ランナーがステップ列の先頭にマーカーを置く）
            var marker = CompactionMarker.CreateStep(
                info.SummaryInputTokens, info.PostCompactionInputTokens);
            SafeInvoke(() => StepRecorded?.Invoke(new StepRecordedInfo(
                compactionEvent.CycleNumber, attemptNumber, _activeGoalTitle, marker)));
        }
        SafeInvoke(() => CompactionRecorded?.Invoke(compactionEvent));
    }

    /// <summary>圧縮が発生した役割の表示名。</summary>
    public static string CompactionRoleLabel(CompactionRole role) => role switch
    {
        CompactionRole.Planner => "プランナー",
        CompactionRole.Worker => "ワーカー",
        CompactionRole.FrontDesk => "窓口",
        _ => role.ToString(),
    };

    /// <summary>
    /// ゴールの実現可能性の申告→プランナー判断の往復上限（回数。Issue #27、#30 で再定義）。
    /// 上限まで往復しても申告が解消しない場合は確認待ち（提案形式）へ回す。
    /// </summary>
    public int MaxFeasibilityRounds => _maxFeasibilityRounds;

    /// <summary>
    /// 停滞検知の閾値（サイクル数。Issue #37）。ロードマップの完了ステップ数が
    /// 増えないままこの回数回ったら確認待ちへ回す。0 で無効。既定は5
    /// （.env／環境変数 AGENT_STAGNATION_CYCLE_LIMIT で変更可）。
    /// </summary>
    public int StagnationCycleLimit => _stagnationCycleLimit;

    /// <summary>アクティブな枠組み（無ければ null）。</summary>
    public GoalFramework? ActiveFramework => _state.ActiveFramework;

    /// <summary>
    /// 現在の作業対象の枠組み。サイクル実行中はそのサイクルの枠組み、
    /// それ以外はアクティブな枠組みを返す。どちらも無ければ例外にする
    /// （枠組みが無い状態でサイクル処理へ進まないためのガード）。
    /// </summary>
    private GoalFramework Fw => _cycleFramework ?? _state.ActiveFramework
        ?? throw new InvalidOperationException(
            "アクティブな枠組み（長期ゴール）がありません。先にゴールを登録してください。");

    /// <summary>現在の作業対象枠組みのプランナー（枠組みごとのインスタンス）。</summary>
    private IPlannerRunner Planner => _frameworkRunners.PlannerFor(Fw);

    /// <summary>現在の作業対象枠組みのワーカー（枠組みごとのインスタンス）。</summary>
    private IWorkerRunner Worker => _frameworkRunners.WorkerFor(Fw);

    /// <summary>サイクル消費を全体累計と枠組み累計の両方へ積む。</summary>
    private void AddUsageTotals(GoalFramework framework, TokenUsage usage)
    {
        _state.AddUsage(usage);
        framework.AddUsage(usage);
    }

    public AgentState State => _state;

    /// <summary>枠組み専用フォルダの親フォルダ（絶対パス。Issue #39）。</summary>
    public string FrameworksRoot => _frameworksRoot;
    public CyclePhase Phase { get; private set; } = CyclePhase.Assessing;

    /// <summary>
    /// 一時停止中かどうか。正本は状態ストア側（AgentState.IsPaused）で、
    /// 再起動後も停止したままになる。旧 state.json は稼働状態として読む。
    /// </summary>
    public bool IsPaused => _state.IsPaused;

    /// <summary>常駐ループの現在の稼働状態（画面・窓口スナップショット表示用）。</summary>
    public EngineRunState RunState => _runState;

    /// <summary>ループがエラー停止した場合の理由（それ以外は null）。</summary>
    public string? LoopError => _loopError;

    /// <summary>常駐ループが生きているか（エラー停止・終了処理後は false）。</summary>
    public bool IsLoopRunning
    {
        get
        {
            lock (_loopLock)
            {
                return _loopTask is { IsCompleted: false };
            }
        }
    }

    /// <summary>
    /// アクティブな枠組みが上司役の応答待ちかどうか。状態に保存されるため再起動後も
    /// 維持される。別の枠組みに残った確認待ちは、その枠組みへ戻るまで待機する。
    /// </summary>
    public bool IsAwaitingSupervisorResponse =>
        _state.ActiveFramework?.PendingAttentionCycleNumber is not null;

    /// <summary>アクティブな枠組みの確認待ち中の報告（なければ null）。</summary>
    public CycleReport? PendingAttentionReport =>
        _state.ActiveFramework?.PendingAttentionReport;

    /// <summary>フェーズ遷移や判断理由のログ（「相談しなかった理由」の記録先も兼ねる）。</summary>
    public event Action<string>? Log;
    /// <summary>フェーズが遷移するたびに発行する（画面のライブ更新用）。</summary>
    public event Action<PhaseChangedInfo>? PhaseChanged;
    /// <summary>Execute 中にステップが1件記録されるたびに発行する（画面のライブ更新用）。</summary>
    public event Action<StepRecordedInfo>? StepRecorded;
    /// <summary>フェーズ／作業が1件終わるたびに発行する（画面のライブ更新用）。</summary>
    public event Action<PhaseRecordedInfo>? PhaseRecorded;
    /// <summary>API 呼び出しが終わるたびに、見込み累計トークンで発行する（画面のライブ更新用）。</summary>
    public event Action<TokenUsageProgressInfo>? TokenUsageUpdated;
    /// <summary>サイクル完了ごとに報告を発行する。</summary>
    public event Action<CycleReport>? ReportProduced;
    /// <summary>確認型事項で確認待ちに入ったときに発行する（通知用）。</summary>
    public event Action<CycleReport>? AttentionRequired;
    /// <summary>上司役の応答が記録されたときに発行する。</summary>
    public event Action<CycleReport, SupervisorResponseRecord>? SupervisorResponded;
    /// <summary>文脈圧縮が検出され、状態へ記録されたときに発行する（画面のライブ更新用）。</summary>
    public event Action<CompactionEvent>? CompactionRecorded;
    /// <summary>枠組みの登録簿が変わったとき（追加・切り替え・アーカイブ）に発行する。</summary>
    public event Action? FrameworkChanged;
    /// <summary>役割へ共有ナレッジが配布されたときに発行する（画面の可視化用）。</summary>
    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;
    /// <summary>常駐ループの稼働状態が変わったときに発行する（画面の状態表示用）。</summary>
    public event Action<EngineRunState>? RunStateChanged;
    /// <summary>常駐ループが例外で停止したときに発行する（画面・トレイ通知用）。</summary>
    public event Action<string>? LoopFailed;
    /// <summary>スケジュール／実行キューが変わったときに発行する（画面の表示更新用）。</summary>
    public event Action? ScheduleChanged;

    /// <summary>エンジンの現在時刻（定時実行の発火判定に使う。テストでは差し替え可能）。</summary>
    public DateTimeOffset Now => _clock();

    /// <summary>
    /// 一時停止する。実行中のサイクルは最後まで回し、終わったところで止まる
    /// （即時の中止は CancelCurrentActivity の役割）。フラグは状態に残るため、
    /// 保存されれば再起動後も停止したままになる。
    /// </summary>
    public void Pause()
    {
        _state.IsPaused = true;
        _state.LastUpdatedAt = DateTimeOffset.Now;
        if (_runState != EngineRunState.Error)
        {
            SetRunState(EngineRunState.Paused);
        }
    }

    /// <summary>
    /// 再開する。一時停止を解くだけでなく、ループがエラー停止・未起動の場合は
    /// ループ自体を再起動する（窓口の resume_framework が復帰の口になる）。
    /// </summary>
    public void Resume()
    {
        _state.IsPaused = false;
        _state.LastUpdatedAt = DateTimeOffset.Now;
        StartLoop();
        // ループ側の状態更新（最大で待機間隔ぶん遅れる）を待たず、現在の条件から
        // 決まる状態を先に表示へ反映する
        SetRunState(ComputeRunState());
    }

    /// <summary>稼働状態を更新し、変わった場合だけイベントを発行する。</summary>
    private void SetRunState(EngineRunState state)
    {
        if (_runState == state)
        {
            return;
        }
        _runState = state;
        SafeInvoke(() => RunStateChanged?.Invoke(state));
    }

    /// <summary>現在の条件から決まる稼働状態（サイクル実行中かどうかは含めない）。</summary>
    private EngineRunState ComputeRunState()
    {
        if (_loopError is not null)
        {
            return EngineRunState.Error;
        }
        if (IsPaused)
        {
            return EngineRunState.Paused;
        }
        if (IsAwaitingSupervisorResponse)
        {
            return EngineRunState.WaitingForSupervisor;
        }
        return HasRunnableFramework() || _state.ScheduleQueue.Count > 0
            ? EngineRunState.Running
            : EngineRunState.Waiting;
    }

    /// <summary>
    /// アクティブな枠組みがサイクルを回せる状態かどうか。
    /// 定時実行の枠組みは、実行回が始まっている間だけ回せる（発火前・次回待ちは
    /// 手動で切り替えても回らず、発火を待つ）。
    /// </summary>
    private bool HasRunnableFramework()
    {
        var framework = _state.ActiveFramework;
        return framework is not null
               && framework.Status != GoalFrameworkStatus.Archived
               && framework.Status != GoalFrameworkStatus.Achieved
               && framework.Goal.Status != LongTermGoalStatus.Achieved
               && (framework.ScheduleId is null
                   || framework.CurrentScheduleRunNumber is not null);
    }

    /// <summary>
    /// 常駐ループを開始する（アプリ起動時に画面から呼ぶ。冪等）。
    /// 未完了ゴールが無ければ待機するだけで LLM は呼ばれないため、
    /// ゴール登録前でも回しっぱなしでよい。エラー停止後の再起動口も兼ねる。
    /// </summary>
    public void StartLoop()
    {
        lock (_loopLock)
        {
            if (_loopTask is { IsCompleted: false })
            {
                return;
            }
            _loopError = null;
            ReconcileScheduleInbox();
            _loopCts?.Dispose();
            _loopCts = new CancellationTokenSource();
            var token = _loopCts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(token));
            _scheduleCheckTask = Task.Run(() => RunScheduleCheckAsync(token));
        }
        SetRunState(ComputeRunState());
    }

    /// <summary>
    /// 定時実行キュー・実行中回と受信箱の記録を照合する（Issue #41）。
    /// 旧 state.json の実行待ちには受信イベントを補い、対応する実行待ちも
    /// 実行中の回も無い未処理・処理中イベントは失敗として記録する。
    /// 実行そのものは従来どおり実行キューが駆動する。
    /// </summary>
    private void ReconcileScheduleInbox()
    {
        lock (_scheduleLock)
        {
            MailboxState.EnsureLists(_state);
            foreach (var queued in _state.ScheduleQueue)
            {
                var schedule = _state.FindSchedule(queued.ScheduleId);
                var framework = _state.FindFramework(queued.FrameworkId);
                if (schedule is not null && framework is not null)
                {
                    MailboxState.EnqueueScheduleFired(
                        _state, schedule, framework,
                        queued.ScheduledFor, queued.EnqueuedAt);
                }
            }
            foreach (var item in _state.InboxEvents.Where(e =>
                         e.Kind == InboxEventKind.ScheduleFired
                         && e.Status is InboxEventStatus.Pending
                             or InboxEventStatus.Processing).ToList())
            {
                var queued = _state.ScheduleQueue.Any(q =>
                    q.ScheduleId == item.ScheduleId
                    && q.ScheduledFor == item.ScheduledFor);
                var framework = _state.FindFramework(item.FrameworkId);
                var running = framework is not null
                              && framework.ScheduleId == item.ScheduleId
                              && framework.CurrentScheduleRunScheduledFor
                                  == item.ScheduledFor;
                if (!queued && !running)
                {
                    item.Status = InboxEventStatus.Failed;
                    item.LastError =
                        "再起動時に実行待ちも実行中の回も確認できないため、実行しません。";
                    item.CompletedAt = DateTimeOffset.Now;
                    item.NextAttemptAt = null;
                }
                else if (running && item.Status == InboxEventStatus.Pending)
                {
                    item.Status = InboxEventStatus.Processing;
                }
            }
            MailboxState.Prune(_state);
        }
    }

    /// <summary>
    /// 定時実行の発火判定を定期的に回す（Issue #32）。サイクル実行中・一時停止中・
    /// 確認待ち中でも発火分を実行キューへ溜めるための、ループ本体とは別のタスク。
    /// 判定自体は LLM を呼ばないため、常時回しても消費は無い。
    /// </summary>
    private async Task RunScheduleCheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                CheckSchedules();
                await Task.Delay(500, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // アプリ完全終了による協調的キャンセルは正常系
        }
    }

    /// <summary>
    /// 常駐ループを協調的に止める（アプリ完全終了時）。実行中サイクルへも
    /// キャンセルが伝播し、ループが閉じるまで待つ。トレイ格納では呼ばない。
    /// </summary>
    public async Task StopLoopAsync()
    {
        Task? task;
        Task? scheduleCheckTask;
        CancellationTokenSource? cts;
        lock (_loopLock)
        {
            task = _loopTask;
            scheduleCheckTask = _scheduleCheckTask;
            cts = _loopCts;
        }
        if (task is null)
        {
            return;
        }
        cts?.Cancel();
        try
        {
            await task;
            if (scheduleCheckTask is not null)
            {
                await scheduleCheckTask;
            }
        }
        catch (OperationCanceledException)
        {
            // 終了処理としてのキャンセルは正常系
        }
        lock (_loopLock)
        {
            if (_loopTask == task)
            {
                _loopTask = null;
                _scheduleCheckTask = null;
                _loopCts?.Dispose();
                _loopCts = null;
            }
        }
        if (_runState != EngineRunState.Error)
        {
            SetRunState(IsPaused ? EngineRunState.Paused : EngineRunState.Waiting);
        }
    }

    /// <summary>サイクルが実行中かどうか（切り替え・アーカイブの中止判断用）。</summary>
    public bool IsCycleRunning => _activeCycleCts is not null;

    /// <summary>診断メッセージを Log イベントへ流す（FrontDeskService 等の周辺コンポーネント用）。</summary>
    public void LogForDiagnostics(string message) => Log?.Invoke(message);

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    private static void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch
        {
            // ライブ更新の通知失敗でサイクルを止めない
        }
    }

    /// <summary>フェーズを遷移させ、ライブ更新イベントを発行する。</summary>
    private void SetPhase(CyclePhase phase, int? attemptNumber = null)
    {
        Phase = phase;
        SafeInvoke(() => PhaseChanged?.Invoke(new PhaseChangedInfo(
            _activeCycleNumber, phase, attemptNumber, _activeGoalTitle)));
    }

    /// <summary>現在の見込み累計（状態の累計＋今サイクルの消費途中分）を発行する。</summary>
    private void EmitTokenProgress()
    {
        var totals = new TokenUsage(
            _state.TotalInputTokens, _state.TotalOutputTokens, _state.TotalTokens,
            _state.TotalCachedReadTokens, _state.TotalCacheWriteTokens)
            .Add(_liveUsage).Normalized();
        SafeInvoke(() => TokenUsageUpdated?.Invoke(
            new TokenUsageProgressInfo(_activeCycleNumber, totals)));
    }

    /// <summary>フェーズ計測の開始（開始時刻とストップウォッチの組）。</summary>
    private static (DateTimeOffset StartedAt, Stopwatch Watch) BeginPhaseTiming() =>
        (DateTimeOffset.Now, Stopwatch.StartNew());

    /// <summary>
    /// フェーズ／作業1件の記録を作って報告用のリストへ積み、ライブ更新イベントを発行する。
    /// 記録のトークンは、ランナー呼び出しが返した usage をそのまま使う（エンジン側で
    /// 作り直さない）。フェーズ記録の合計がサイクル合計と一致するよう、各呼び出しは
    /// 必ず1件の記録に対応させる。
    /// </summary>
    private void RecordPhase(
        List<PhaseRecord> phases,
        CyclePhaseKind kind,
        string name,
        string role,
        int? attemptNumber,
        (DateTimeOffset StartedAt, Stopwatch Watch) timing,
        TokenUsage usage,
        string summary,
        double toolMilliseconds = 0)
    {
        timing.Watch.Stop();
        var normalized = usage.Normalized();
        var record = new PhaseRecord
        {
            Kind = kind,
            Name = name,
            Role = role,
            StartedAt = timing.StartedAt,
            DurationMilliseconds = timing.Watch.Elapsed.TotalMilliseconds,
            AttemptNumber = attemptNumber,
            Summary = summary,
            // このフェーズの役割へ渡した共有ナレッジ分類を添付して消費する
            KnowledgeCategories = new List<string>(_phaseKnowledgeCategories),
            // このフェーズ中の API 呼び出し計測を添付して消費する（Issue #42）
            ApiCalls = ConsumePhaseApiCalls(),
            ToolMilliseconds = toolMilliseconds,
            InputTokens = normalized.InputTokens,
            OutputTokens = normalized.OutputTokens,
            TotalTokens = normalized.TotalTokens,
            CachedReadTokens = normalized.CachedReadTokens,
            CacheWriteTokens = normalized.CacheWriteTokens,
        };
        record.LlmWaitMilliseconds = record.ApiCalls.Sum(c => c.DurationMilliseconds);
        phases.Add(record);
        _phaseKnowledgeCategories.Clear();
        SafeInvoke(() => PhaseRecorded?.Invoke(new PhaseRecordedInfo(_activeCycleNumber, record)));
    }

    /// <summary>積み上がった API 呼び出し計測を取り出して空にする（フェーズ記録への添付用）。</summary>
    private List<ApiCallTiming> ConsumePhaseApiCalls()
    {
        lock (_phaseApiCalls)
        {
            var calls = new List<ApiCallTiming>(_phaseApiCalls);
            _phaseApiCalls.Clear();
            return calls;
        }
    }

    /// <summary>方向確認フェーズの要約（軌道上／逸脱の重大度と理由）。</summary>
    private static string BuildDirectionPhaseSummary(DirectionCheckResult direction) =>
        direction.OnTrack
            ? "軌道上（目的・範囲からの逸脱なし）"
            : $"{DirectionText.SeverityLabel(direction.Severity)}: {TruncateText(direction.DriftReason, 140)}";

    /// <summary>フェーズ要約向けにテキストを短く丸める。</summary>
    private static string TruncateText(string text, int maxLength)
    {
        var singleLine = text.ReplaceLineEndings(" ").Trim();
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }

    /// <summary>
    /// 1サイクルを実行し、サイクル報告を返す。確認待ち中は実行できない。
    /// 窓口からの協調的キャンセル（CancelCurrentActivity）を受けた場合は例外ではなく、
    /// 中止の理由と介入の記録を残した報告を返す。外側からのキャンセル（アプリ停止）は
    /// 従来どおり OperationCanceledException として伝播する。
    /// </summary>
    public async Task<CycleReport> RunOneCycleAsync(CancellationToken cancellationToken = default)
    {
        using var cycleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _activeCycleCts = cycleCts;
        try
        {
            return await RunOneCycleCoreAsync(cycleCts.Token);
        }
        catch (OperationCanceledException) when (
            _supervisorCancelReason is not null && !cancellationToken.IsCancellationRequested)
        {
            var report = BuildSupervisorCancelledReport(_supervisorCancelReason);
            if (_cycleFramework is not null)
            {
                // 中止時はワーカーセッションをメモリ上だけ無効化し、次回は最後に
                // 保存できた状態から復元する（中断ターンの履歴を引き継がない。
                // Issue #29。保存ファイルは消さない。セッション管理は
                // レジストリが所有するため、無効化もレジストリ経由で届ける）
                await _frameworkRunners.InvalidateWorkerSessionAsync(
                    _cycleFramework.Id, CancellationToken.None);
            }
            return report;
        }
        finally
        {
            _activeCycleCts = null;
            _supervisorCancelReason = null;
            _cycleFramework = null;
        }
    }

    private async Task<CycleReport> RunOneCycleCoreAsync(CancellationToken cancellationToken)
    {
        // このサイクルの対象枠組みを捕捉する。途中で切り替えが起きても、
        // このサイクルの報告・進捗は捕捉した枠組みへ帰属する。
        var framework = _state.ActiveFramework
            ?? throw new InvalidOperationException(
                "アクティブな枠組み（長期ゴール）がありません。先にゴールを登録してください。");
        if (framework.Status == GoalFrameworkStatus.Archived)
        {
            throw new InvalidOperationException(
                $"枠組み『{framework.Goal.Title}』はアーカイブ済みのため、サイクルは実行しません。");
        }
        if (framework.Goal.Status == LongTermGoalStatus.Achieved
            || framework.Status == GoalFrameworkStatus.Achieved)
        {
            throw new InvalidOperationException("長期ゴールは達成済みです。これ以上サイクルは実行しません。");
        }
        if (framework.Status != GoalFrameworkStatus.Active)
        {
            // 下書き・休止中の枠組みがアクティブに指定されている場合（移行直後など）は
            // 作業対象として有効化してから回す
            ActivateFramework(framework);
        }
        _cycleFramework = framework;
        if (IsAwaitingSupervisorResponse)
        {
            throw new InvalidOperationException(
                $"サイクル {framework.PendingAttentionCycleNumber} の報告が確認待ちです。上司役の応答があるまで次サイクルへ進めません。");
        }

        var startedAt = DateTimeOffset.Now;
        var cycleNumber = Fw.CycleCount + 1;

        // ライブ更新用の文脈をこのサイクルに切り替える
        _activeCycleNumber = cycleNumber;
        _activeAttemptNumber = 0;
        _activeGoalTitle = null;
        _liveUsage = TokenUsage.Zero;
        _activeCycleStartedAt = startedAt;
        _activeAttempts = new List<CycleAttempt>();
        _activeAttemptsUsage = TokenUsage.Zero;
        var phases = new List<PhaseRecord>();
        _activePhases = phases;
        ConsumePhaseApiCalls();

        // 1. 現状把握
        var assessingTiming = BeginPhaseTiming();
        SetPhase(CyclePhase.Assessing);
        Log?.Invoke($"[cycle {cycleNumber}] 現状把握: 長期ゴール v{Fw.Goal.Version} " +
                    $"『{Fw.Goal.Title}』 / バックログ {Fw.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");
        RecordPhase(phases, CyclePhaseKind.Assessing, "現状把握", "エンジン", null,
            assessingTiming, TokenUsage.Zero,
            $"長期ゴール v{Fw.Goal.Version}『{Fw.Goal.Title}』／" +
            $"未完了バックログ {Fw.Backlog.Count(i => i.Status == BacklogItemStatus.Pending)} 件");

        // 1.5 ロードマップの用意: 長期ゴールが有効でロードマップが無い（または陳腐化した）
        // 場合は、短期ゴールを切り出す前に生成する。既存の進行中ゴールでも、ここで
        // 初めて生成される（旧 state.json からの移行もこの経路で吸収する）。
        var roadmapUsage = await EnsureRoadmapAsync(cycleNumber, phases, cancellationToken);
        // 停滞検知（Issue #37）の基準: このサイクル開始時点の完了ステップ数。
        // 評価後に増えていなければ「進んでいないサイクル」として数える
        var completedStepsBefore = Fw.Roadmap?.CompletedCount;

        ShortTermGoal goal;
        ProposalsResult? proposalsResult = null;
        // ロードマップ改訂の処理結果（報告へ残すメモと、確認待ちへ回す却下テキスト）
        string? roadmapRevisionNote = null;
        string? blockedRevisionText = null;

        if (Fw.PendingRetryGoalId is { } retryGoalId)
        {
            // やり直し: 提案をやり直さず、同じ短期ゴールを再実行する
            goal = Fw.ShortTermGoals.FirstOrDefault(g => g.Id == retryGoalId)
                   ?? throw new InvalidOperationException("やり直し対象の短期ゴールが見つかりません。");
            Fw.PendingRetryGoalId = null;
            goal.Status = ShortTermGoalStatus.Running;
            _activeGoalTitle = goal.Title;
            goal.StartedAt = DateTimeOffset.Now;
            goal.CompletedAt = null;
            goal.ResultSummary = string.Empty;
            goal.Evidence = new List<string>();
            MarkStepInProgress(goal);
            Log?.Invoke($"[cycle {cycleNumber}] やり直し: 短期ゴール『{goal.Title}』を再実行");
            RecordPhase(phases, CyclePhaseKind.Proposing, "提案", "プランナー", null,
                BeginPhaseTiming(), TokenUsage.Zero,
                $"やり直しのため提案を省略し、短期ゴール『{goal.Title}』を再実行");
        }
        else
        {
            // 2. 短期ゴール生成（候補→優先順位付け、落選はバックログへ）
            SetPhase(CyclePhase.Proposing);
            var proposingTiming = BeginPhaseTiming();
            proposalsResult = await Planner.ProposeShortTermGoalsAsync(cancellationToken);
            var proposals = proposalsResult.Proposals;
            if (proposals.Count == 0)
            {
                throw new InvalidOperationException("短期ゴール候補が生成されませんでした。");
            }

            // ロードマップ改訂案の処理: 軽微な改訂は理由つきで自律適用し、版と改訂記録を
            // 更新する。自動適用の範囲を超える改訂（完了済みステップの変更、進行中ステップの
            // 完了条件の変更、長期ゴールの完了条件の変更など）は適用せず、長期ゴール変更
            // 提案として確認待ちへ回す。
            if (proposalsResult.RoadmapRevision is { Revisions.Count: > 0 } revision
                && Fw.Roadmap is { } currentRoadmap)
            {
                if (IsMinorRevision(currentRoadmap, revision, out var blockedReason))
                {
                    roadmapRevisionNote = ApplyRoadmapRevision(
                        currentRoadmap, revision, cycleNumber);
                }
                else
                {
                    blockedRevisionText =
                        $"ロードマップの見直し提案がありましたが、自動適用の範囲を超えるため確認が必要です。" +
                        $"理由: {revision.Reason} / 適用できない理由: {blockedReason} / " +
                        $"内容: {SummarizeRevision(currentRoadmap, revision)}";
                    Log?.Invoke($"[cycle {cycleNumber}] ロードマップ改訂案を適用せず確認待ちへ回します: {blockedReason}");
                }
            }

            var chosen = proposals[0];
            foreach (var rest in proposals.Skip(1))
            {
                Fw.Backlog.Add(new BacklogItem
                {
                    Title = rest.Title,
                    Reason = $"落選候補として保持: {rest.Rationale}",
                    Priority = 100 + Fw.Backlog.Count,
                });
            }

            // ロードマップがある場合は、候補が示したステップリンクを検証し、
            // 無ければ現在のステップへ紐づける。
            goal = new ShortTermGoal
            {
                Title = chosen.Title,
                Rationale = chosen.Rationale,
                ExpectedArtifact = chosen.ExpectedArtifact,
                BudgetSteps = chosen.BudgetSteps,
                SkillName = chosen.SkillName,
                RoadmapStepId = ResolveStepLink(chosen.RoadmapStepId),
                Status = ShortTermGoalStatus.Running,
                StartedAt = DateTimeOffset.Now,
            };
            Fw.ShortTermGoals.Add(goal);
            _activeGoalTitle = goal.Title;
            MarkStepInProgress(goal);
            Log?.Invoke($"[cycle {cycleNumber}] 短期ゴール決定: 『{goal.Title}』" +
                        (goal.RoadmapStepId is not null
                            ? $" / ロードマップ: ステップ『{ResolveStepTitle(goal.RoadmapStepId)}』を前進させる"
                            : string.Empty));
            var proposingSummary =
                $"候補 {proposals.Count} 件から『{chosen.Title}』を採用";
            if (roadmapRevisionNote is not null)
            {
                proposingSummary += $"／{TruncateText(roadmapRevisionNote, 120)}";
            }
            else if (blockedRevisionText is not null)
            {
                proposingSummary += "／ロードマップ改訂案は自動適用せず確認待ちへ回した";
            }
            RecordPhase(phases, CyclePhaseKind.Proposing, "提案", "プランナー", null,
                proposingTiming, proposalsResult.Usage, proposingSummary);
        }

        // 3. 実行 → 4. 方向確認（Issue #30）
        // 検証者は完了判定をせず、作業が目的・範囲から外れていないかだけを粗い2値で
        // 確認する。検証不合格→改善リトライのループは無く、実行は1回だけ。
        // ゴールの実現可能性の申告（Issue #27、#30 で再定義）: 実行冒頭でワーカーが
        // 「与えられたツールではゴール自体を実現できない」と申告した場合は、作業に
        // 入る前にプランナーが判断する（ゴール修正／スキル変更／却下）。ゴール修正は
        // 作業開始前の是正として記録し、作業途中の緩和には使わない。往復には上限が
        // あり、上限まで解消しない場合は実行へ進まず確認待ち（提案形式）へ回す。
        // 実行自体の例外は従来どおり呼び出し側へ伝播させる。
        var attempts = new List<CycleAttempt>();
        _activeAttempts = attempts;
        var attemptsUsage = TokenUsage.Zero;
        var feasibilityRecords = new List<CriteriaFeasibilityRecord>();
        var feasibilityRounds = 0;
        var feasibilityExhausted = false;
        string? feasibilityDirective = null;
        ExecutionResult execution;
        _activeAttemptNumber = 1;

        // 実行。実現可能性の申告が出たらプランナーの判断を挟んで実行し直す
        // （申告ターンは試行として数えない）。
        while (true)
        {
            SetPhase(CyclePhase.Executing, 1);
            var executingTiming = BeginPhaseTiming();
            execution = await Worker.ExecuteAsync(
                goal, feasibilityDirective, cancellationToken);
            feasibilityDirective = null;
            var declarations = FilterFeasibilityDeclarations(execution.GoalInfeasibility);
            if (declarations.Count == 0)
            {
                RecordPhase(phases, CyclePhaseKind.Executing, "実行", "ワーカー", 1,
                    executingTiming, execution.Usage,
                    $"ステップ {execution.Steps?.Count ?? 0} 件／{TruncateText(execution.Summary, 140)}",
                    execution.Steps?.Sum(step => step.DurationMilliseconds) ?? 0);
                break;
            }

            feasibilityRounds++;
            attemptsUsage = attemptsUsage.Add(execution.Usage);
            _activeAttemptsUsage = attemptsUsage;
            Log?.Invoke($"[cycle {cycleNumber}] ゴールの実現可能性の申告（{feasibilityRounds} 回目）: " +
                        string.Join(" / ", declarations.Select(
                            d => $"「{TruncateText(d.Criterion, 60)}」: {TruncateText(d.Reason, 80)}")));
            RecordPhase(phases, CyclePhaseKind.FeasibilityCheck, "ゴールの実現可能性確認", "ワーカー",
                1, executingTiming, execution.Usage,
                $"実現可能性の申告 {declarations.Count} 件: " +
                string.Join(" / ", declarations.Select(d => $"「{TruncateText(d.Criterion, 60)}」")),
                execution.Steps?.Sum(step => step.DurationMilliseconds) ?? 0);

            var artifactBefore = goal.ExpectedArtifact;
            var skillBefore = goal.SkillName;
            if (feasibilityRounds > _maxFeasibilityRounds)
            {
                // 往復上限: 判断を重ねず、確認待ち（提案形式）へ回す
                feasibilityExhausted = true;
                var exhaustedRecord = new CriteriaFeasibilityRecord
                {
                    Round = feasibilityRounds,
                    Declarations = declarations,
                    Decision = CriteriaFeasibilityDecision.Escalated,
                    DecisionReason =
                        $"申告→判断の往復上限（{_maxFeasibilityRounds} 回）に達したため、" +
                        "判断を重ねず確認待ち（提案形式）へ回しました。",
                    CriteriaBefore = new List<string> { artifactBefore },
                    CriteriaAfter = new List<string> { artifactBefore },
                    SkillBefore = skillBefore,
                    SkillAfter = skillBefore,
                };
                feasibilityRecords.Add(exhaustedRecord);
                goal.FeasibilityRecords.Add(exhaustedRecord);
                Log?.Invoke($"[cycle {cycleNumber}] 実現可能性の往復上限に達したため確認待ちへ回します。");
                break;
            }

            var judgingTiming = BeginPhaseTiming();
            var judgment = await Planner.JudgeGoalFeasibilityAsync(
                goal, declarations, cancellationToken);
            attemptsUsage = attemptsUsage.Add(judgment.Usage);
            _activeAttemptsUsage = attemptsUsage;

            // 判断の適用。成立しない判断（空の修正後ゴール、変更になっていない
            // スキル変更）は却下として扱い、理由を記録に残す
            // （自己申告の鵜呑みも、空の是正もしない）。
            var decision = judgment.Decision;
            var decisionReason = judgment.Reason;
            var revisedArtifact = judgment.RevisedExpectedArtifact?.Trim();
            if (decision == CriteriaFeasibilityDecision.RevisedCriteria
                && string.IsNullOrWhiteSpace(revisedArtifact))
            {
                decision = CriteriaFeasibilityDecision.Rejected;
                decisionReason += "（修正後の期待成果物が空だったため、エンジン側で却下として扱いました）";
            }
            if (decision == CriteriaFeasibilityDecision.ChangedSkill
                && string.Equals(judgment.NewSkillName, goal.SkillName,
                    StringComparison.OrdinalIgnoreCase))
            {
                decision = CriteriaFeasibilityDecision.Rejected;
                decisionReason += "（変更後のスキルが現在と同じだったため、エンジン側で却下として扱いました）";
            }

            switch (decision)
            {
                case CriteriaFeasibilityDecision.RevisedCriteria:
                    goal.ExpectedArtifact = revisedArtifact!;
                    if (!string.IsNullOrWhiteSpace(judgment.RevisedRationale))
                    {
                        goal.Rationale = judgment.RevisedRationale.Trim();
                    }
                    feasibilityDirective =
                        "ゴールの実現可能性の申告を受け、プランナーが作業開始前の是正として" +
                        $"ゴールを修正しました。理由: {decisionReason}\n" +
                        $"修正後の期待する成果物: {goal.ExpectedArtifact}\n" +
                        $"狙い: {goal.Rationale}\n" +
                        "この修正後のゴールで実行してください。";
                    break;
                case CriteriaFeasibilityDecision.ChangedSkill:
                    goal.SkillName = judgment.NewSkillName;
                    feasibilityDirective =
                        "ゴールの実現可能性の申告を受け、プランナーがスキル（使えるツール）を" +
                        $"変更しました。変更後のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}。" +
                        $"理由: {decisionReason}\nゴールは変更されていません。この構成で実行してください。";
                    break;
                default:
                    feasibilityDirective =
                        "ゴールの実現可能性の申告は、プランナーの判断で退けられました。" +
                        $"理由: {decisionReason}\nゴールとスキルは変更されていません。" +
                        "与えられたツールの範囲で工夫して、そのまま実行してください。";
                    break;
            }
            // ゴール修正・スキル変更でもワーカー文脈は破棄しない（Issue #29）。
            // 判断の指示（修正後のゴール・変更後のスキル）は次の実行プロンプトで
            // 明示され、スキル変更時は実行側が履歴を保持したままエージェント
            // （指示＋ツール）だけを作り直す

            var record = new CriteriaFeasibilityRecord
            {
                Round = feasibilityRounds,
                Declarations = declarations,
                Decision = decision,
                DecisionReason = decisionReason,
                CriteriaBefore = new List<string> { artifactBefore },
                CriteriaAfter = new List<string> { goal.ExpectedArtifact },
                SkillBefore = skillBefore,
                SkillAfter = goal.SkillName,
            };
            feasibilityRecords.Add(record);
            goal.FeasibilityRecords.Add(record);
            Log?.Invoke($"[cycle {cycleNumber}] 実現可能性の判断: {FeasibilityDecisionLabel(decision)}" +
                        $" - {TruncateText(decisionReason, 120)}");
            RecordPhase(phases, CyclePhaseKind.FeasibilityCheck, "ゴールの実現可能性確認", "プランナー",
                1, judgingTiming, judgment.Usage,
                $"{FeasibilityDecisionLabel(decision)}: {TruncateText(decisionReason, 140)}");
            // 判断を添えて実行し直す
        }

        // 方向確認。実現可能性が往復上限まで解消しなかった場合は実行自体が
        // 行われていないため、方向確認も行わない。
        DirectionCheckResult? direction = null;
        if (!feasibilityExhausted)
        {
            SetPhase(CyclePhase.DirectionChecking, 1);
            var directionTiming = BeginPhaseTiming();
            direction = await _verifier.CheckDirectionAsync(Fw, goal, execution, cancellationToken);
            RecordPhase(phases, CyclePhaseKind.DirectionCheck, "方向確認", "検証者", 1,
                directionTiming, direction.Usage, BuildDirectionPhaseSummary(direction));
            Log?.Invoke($"[cycle {cycleNumber}] 方向確認: " +
                        $"{(direction.OnTrack ? "軌道上" : DirectionText.SeverityLabel(direction.Severity))}" +
                        $" - {direction.Notes}");
        }

        var directionRecord = direction is null
            ? null
            : new DirectionCheckRecord
            {
                OnTrack = direction.OnTrack,
                Severity = direction.OnTrack ? DriftSeverity.None : direction.Severity,
                DriftReason = direction.DriftReason,
                Evidence = direction.Evidence,
                Notes = direction.Notes,
                CheckedAt = DateTimeOffset.Now,
            };
        // 往復上限で終わった場合、最後の execution は申告ターンであり、その使用量は
        // 申告フェーズとして既に計上済み。二重計上しないよう試行分には含めない
        // （フェーズ合計＝サイクル合計を保つ）
        var attemptUsage = (feasibilityExhausted ? TokenUsage.Zero : execution.Usage)
            .Add(direction?.Usage ?? TokenUsage.Zero).Normalized();
        attemptsUsage = attemptsUsage.Add(attemptUsage);
        _activeAttemptsUsage = attemptsUsage;
        attempts.Add(new CycleAttempt
        {
            AttemptNumber = 1,
            ExecutionSummary = execution.Summary,
            Evidence = execution.Evidence.ToList(),
            Steps = execution.Steps?.ToList() ?? new List<AttemptStep>(),
            DirectionCheck = directionRecord,
            InputTokens = attemptUsage.InputTokens,
            OutputTokens = attemptUsage.OutputTokens,
            TotalTokens = attemptUsage.TotalTokens,
            CachedReadTokens = attemptUsage.CachedReadTokens,
            CacheWriteTokens = attemptUsage.CacheWriteTokens,
        });

        goal.ResultSummary = execution.Summary;
        goal.Evidence = execution.Evidence.ToList();
        // 完了の判断はワーカーの自己確認とプランナーのステップ評価で行う。
        // 重大な逸脱・実行失敗・実現可能性の往復上限は確認待ち（Escalated）にする。
        var majorDrift = direction is { OnTrack: false, Severity: DriftSeverity.Major };
        goal.Status = feasibilityExhausted || majorDrift || !execution.Succeeded
            ? ShortTermGoalStatus.Escalated
            : ShortTermGoalStatus.Completed;
        goal.CompletedAt = DateTimeOffset.Now;

        // ワーカー文脈は短期ゴールをまたいで維持する（Issue #29）。方向確認の結果や
        // 確認待ちの有無にかかわらずセッションは破棄せず、次の短期ゴール
        // （またはやり直し）へ引き継ぐ。作り直しは長期ゴールの版上げ
        // （紐づけ不一致）・枠組みアーカイブ・実行中止のときだけ

        // 5. 振り返りと状態更新
        SetPhase(CyclePhase.Updating);
        Fw.CycleCount = cycleNumber;
        _state.LastUpdatedAt = DateTimeOffset.Now;

        // トークン消費: サイクル合計（提案＋実行・方向確認＋ロードマップ生成）を
        // 報告へ、累計を状態へ積む。ロードマップ評価の分は評価後に加算し直すため、
        // 状態への累計反映とログ出力は報告の確定後（評価の後）に行う。
        var cycleUsage = (proposalsResult?.Usage ?? TokenUsage.Zero)
            .Add(attemptsUsage).Add(roadmapUsage).Normalized();

        // 確認型事項の判定: ゴールの実現可能性が往復上限まで解消しない場合、
        // 重大な逸脱が検知された場合、実行自体が完了しなかった場合、または
        // 長期ゴールの変更提案がある場合は上司役の確認が要る。確認事項は
        // 「方針を教えて」ではなく、経過・残る論点・推奨案を添えた提案形式で出す。
        // 軽微な逸脱は確認待ちにせず、プランナーへの結果報告に含めて次の
        // 短期ゴールで軌道修正する。
        var escalationReasons = new List<string>();
        if (feasibilityExhausted)
        {
            escalationReasons.Add(BuildFeasibilityEscalation(feasibilityRecords));
        }
        else if (majorDrift)
        {
            escalationReasons.Add(BuildMajorDriftEscalation(goal, execution, direction!));
        }
        else if (!execution.Succeeded)
        {
            escalationReasons.Add(BuildExecutionFailureEscalation(goal, execution, direction));
        }
        // 適用できなかったロードマップ改訂案は、長期ゴール変更提案として確認待ちへ回す
        var goalChangeProposal = proposalsResult?.LongTermGoalChangeProposal ?? blockedRevisionText;
        if (goalChangeProposal is not null)
        {
            escalationReasons.Add("長期ゴールの変更提案があります。承認の可否を確認してください。");
        }
        string? escalation = escalationReasons.Count > 0 ? string.Join(" ", escalationReasons) : null;
        var minorDrift = direction is { OnTrack: false, Severity: DriftSeverity.Minor };
        string? noEscalationReason = escalation is null
            ? (minorDrift
                ? "方向確認で軽微な逸脱が検知されたが、プランナーへ報告して次の短期ゴールで軌道修正するため自己完結で進行。"
                : "方向確認で軌道上と判定され、不可逆操作も無かったため自己完結で進行。") +
              (feasibilityRecords.Count > 0
                  ? $"実現可能性の申告 {feasibilityRecords.Count} 件は作業開始前にプランナーが判断して解消した。"
                  : string.Empty)
            : null;

        var report = new CycleReport
        {
            CycleNumber = cycleNumber,
            StartedAt = startedAt,
            FinishedAt = DateTimeOffset.Now,
            ShortTermGoalTitle = goal.Title,
            ShortTermGoalId = goal.Id,
            Outcome = goal.Status,
            CompletedSummary = execution.Summary,
            VerificationEvidence = goal.Evidence.ToList(),
            DirectionCheck = directionRecord,
            Attempts = attempts,
            CriteriaFeasibilityRecords = feasibilityRecords,
            Phases = phases,
            ProgressNote = $"長期ゴール『{Fw.Goal.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。",
            RoadmapStepId = goal.RoadmapStepId,
            RoadmapStepTitle = ResolveStepTitle(goal.RoadmapStepId),
            // 定時実行のサイクルには実行回と発火時刻を刻む（Issue #32）
            ScheduleRunNumber = Fw.CurrentScheduleRunNumber,
            ScheduleScheduledFor = Fw.CurrentScheduleRunScheduledFor,
            NextProposal = Fw.Backlog
                .Where(i => i.Status == BacklogItemStatus.Pending)
                .OrderBy(i => i.Priority)
                .Select(i => i.Title)
                .FirstOrDefault() ?? "（バックログ空。次サイクルで新規生成）",
            LongTermGoalChangeProposal = goalChangeProposal,
            ProposedGoalTitle = proposalsResult?.ProposedGoalTitle,
            ProposedGoalDescription = proposalsResult?.ProposedGoalDescription,
            EscalationReason = escalation,
            NoEscalationReason = noEscalationReason,
            InputTokens = cycleUsage.InputTokens,
            OutputTokens = cycleUsage.OutputTokens,
            TotalTokens = cycleUsage.TotalTokens,
            CachedReadTokens = cycleUsage.CachedReadTokens,
            CacheWriteTokens = cycleUsage.CacheWriteTokens,
        };
        Fw.Reports.Add(report);

        // ロードマップ評価: ステップ状態の更新と長期ゴールの達成判定。
        // 確認待ちに入るサイクルでは行わない（上司役の判断でゴール自体が変わりうるため、
        // 評価は次サイクル以降に持ち越す）。評価に失敗してもサイクルは止めず、
        // ステップ状態を据え置いて次サイクルで再評価する。
        if (Fw.Roadmap is { } roadmap)
        {
            if (escalation is not null)
            {
                report.RoadmapNote =
                    $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                    "（確認待ちのためステップ評価は次サイクル以降に持ち越し）";
                RecordPhase(phases, CyclePhaseKind.RoadmapEvaluation, "ロードマップ評価", "プランナー", null,
                    BeginPhaseTiming(), TokenUsage.Zero,
                    "確認待ちのためステップ評価は次サイクル以降に持ち越し");
            }
            else
            {
                var evaluationTiming = BeginPhaseTiming();
                RoadmapEvaluationResult? evaluation = null;
                var evaluationFailed = false;
                try
                {
                    evaluation = await Planner.EvaluateRoadmapAsync(report, cancellationToken);
                    cycleUsage = cycleUsage.Add(evaluation.Usage).Normalized();
                    ApplyRoadmapEvaluation(roadmap, evaluation, report, cycleNumber);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    evaluationFailed = true;
                    Log?.Invoke($"[cycle {cycleNumber}] ロードマップ評価に失敗しました" +
                                $"（ステップ状態は据え置き、次サイクルで再評価します）: {ex.Message}");
                    report.RoadmapNote =
                        $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                        "（このサイクルの評価に失敗したため状態は据え置き）";
                }
                var evaluationSummary = evaluationFailed
                    ? "評価に失敗したためステップ状態は据え置き（次サイクルで再評価）"
                    : $"ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (report.LongTermGoalAchieved ? "／長期ゴールを達成と判定" : string.Empty) +
                      (evaluation is not null && !string.IsNullOrWhiteSpace(evaluation.RevisionNote)
                          ? "／ロードマップ改訂の申し送りあり（教訓に記録）"
                          : string.Empty);
                RecordPhase(phases, CyclePhaseKind.RoadmapEvaluation, "ロードマップ評価", "プランナー", null,
                    evaluationTiming, evaluation?.Usage ?? TokenUsage.Zero, evaluationSummary);
            }
            // 進捗メモにもロードマップの現在地を残す（評価の成否にかかわらず）
            report.ProgressNote =
                (report.ScheduleRunNumber is { } runNumber
                    ? $"定時実行 第{runNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）: "
                    : string.Empty) +
                $"長期ゴール『{Fw.Goal.Title}』へ1サイクル前進（通算 {cycleNumber} サイクル）。" +
                $"ロードマップはステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了。" +
                (report.LongTermGoalAchieved
                    ? Fw.ScheduleId is not null
                        ? "今回分を達成し、次回待ちへ戻ります。"
                        : "長期ゴールを達成しました。"
                    : string.Empty);
            // 評価で増えたトークンを報告へ反映する
            report.InputTokens = cycleUsage.InputTokens;
            report.OutputTokens = cycleUsage.OutputTokens;
            report.TotalTokens = cycleUsage.TotalTokens;
            report.CachedReadTokens = cycleUsage.CachedReadTokens;
            report.CacheWriteTokens = cycleUsage.CacheWriteTokens;
        }

        // 自律適用したロードマップ改訂があれば、報告のロードマップ欄へ併記する
        if (roadmapRevisionNote is not null)
        {
            report.RoadmapNote = report.RoadmapNote is null
                ? roadmapRevisionNote
                : roadmapRevisionNote + "\n" + report.RoadmapNote;
        }

        // 停滞検知（Issue #37）: 検知はプランナー任せにせずコード側で決定的に行う。
        // ロードマップ評価で完了ステップ数が増えた（または達成した）サイクルでは
        // カウンタをリセットし、増えなかったサイクルでは数える。ロードマップ改訂で
        // ステップが変わっても、完了数が増えていなければリセットしない
        // （改訂で検知を逃れられないようにするため）。確認待ちに入るサイクルは
        // 評価を持ち越すため数えず、既に止まっているので検知もしない。
        // 閾値に達したら、無限ループを止めて確認待ちへ回し、配達で伝える。
        if (escalation is null && Fw.Roadmap is { } roadmapNow
            && completedStepsBefore is { } completedBefore)
        {
            if (report.LongTermGoalAchieved
                || roadmapNow.CompletedCount > completedBefore)
            {
                Fw.CyclesWithoutStepProgress = 0;
            }
            else
            {
                Fw.CyclesWithoutStepProgress++;
                if (_stagnationCycleLimit > 0
                    && Fw.CyclesWithoutStepProgress >= _stagnationCycleLimit)
                {
                    var currentStep = roadmapNow.CurrentStep;
                    report.StagnationDetected = true;
                    escalation =
                        $"停滞を検知しました。ロードマップのステップ" +
                        (currentStep is not null
                            ? $"『{currentStep.Title}』"
                            : string.Empty) +
                        $"で、完了ステップ数が増えないまま {Fw.CyclesWithoutStepProgress} サイクル回っています" +
                        $"（ステップ {roadmapNow.CompletedCount}/{roadmapNow.Steps.Count} 完了）。" +
                        "このままでは同じ作業を繰り返すおそれがあるため、確認待ちにしました。" +
                        "方向修正（進め方の指示）／やり直し／ゴール更新のいずれかで応答してください。" +
                        "ゴールやステップの完了条件が、与えられた手段では満たせない形になっていないかも" +
                        "あわせて確認してください（例:「伝える」こと自体は配達の仕組みが担うため、" +
                        "伝える内容を用意した時点で完了とする形が適切です）。";
                    report.EscalationReason = escalation;
                    report.NoEscalationReason = null;
                    Log?.Invoke($"[cycle {cycleNumber}] 停滞検知: 完了ステップ数が増えないまま " +
                                $"{Fw.CyclesWithoutStepProgress} サイクル回ったため確認待ちへ回します。");
                }
            }
        }

        // サイクル結果をプランナーへ報告し、次の提案の前に文脈へ蓄積させる（Phase A）。
        // 報告に失敗してもサイクルは止めない（事実は状態側にも残っている）。
        var feedTiming = BeginPhaseTiming();
        var feedUsage = TokenUsage.Zero;
        var feedFailed = false;
        try
        {
            feedUsage = await Planner.ReportCycleResultAsync(report, cancellationToken);
            if (feedUsage.TotalTokens > 0 || feedUsage.InputTokens > 0 || feedUsage.OutputTokens > 0)
            {
                cycleUsage = cycleUsage.Add(feedUsage).Normalized();
                report.InputTokens = cycleUsage.InputTokens;
                report.OutputTokens = cycleUsage.OutputTokens;
                report.TotalTokens = cycleUsage.TotalTokens;
                report.CachedReadTokens = cycleUsage.CachedReadTokens;
                report.CacheWriteTokens = cycleUsage.CacheWriteTokens;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            feedFailed = true;
            Log?.Invoke($"[cycle {cycleNumber}] プランナーへのサイクル結果報告に失敗しました" +
                        $"（この回の文脈蓄積はスキップします）: {ex.Message}");
        }
        RecordPhase(phases, CyclePhaseKind.CycleResultReport, "プランナーへの結果報告", "プランナー", null,
            feedTiming, feedUsage,
            feedFailed
                ? "プランナーへの報告に失敗（この回の文脈蓄積はスキップ）"
                : "サイクル結果をプランナーへ報告し、次の提案の文脈へ蓄積");

        // トークン消費の累計を状態へ反映する（ロードマップ評価分を含む最終値で。
        // 全体累計と、この枠組みの累計の両方へ積む）
        AddUsageTotals(Fw, cycleUsage);
        Log?.Invoke($"[cycle {cycleNumber}] トークン消費: 入力 {cycleUsage.InputTokens}" +
                    $"（読 {cycleUsage.CachedReadTokens}／書 {cycleUsage.CacheWriteTokens}） / " +
                    $"出力 {cycleUsage.OutputTokens} / 合計 {cycleUsage.TotalTokens}" +
                    $"（累計 {_state.TotalTokens}）");

        // 状態へ累計を反映したので、途中経過の見込みは確定値に一致させる
        _liveUsage = TokenUsage.Zero;
        EmitTokenProgress();

        if (escalation is not null)
        {
            // 確認待ちに入る。応答があるまで次サイクルへ進まない（状態に保存され、再起動後も維持される）
            Fw.PendingAttentionCycleNumber = cycleNumber;
            SetPhase(CyclePhase.WaitingForSupervisor);
            Log?.Invoke($"[cycle {cycleNumber}] 確認待ち: {escalation}");
        }
        else
        {
            SetPhase(CyclePhase.Completed);
        }
        ReportProduced?.Invoke(report);
        if (escalation is not null)
        {
            AttentionRequired?.Invoke(report);
        }
        _activeCycleNumber = 0;
        _activeAttemptNumber = 0;
        _activeGoalTitle = null;
        return report;
    }

    /// <summary>
    /// 長期ゴールが有効でロードマップが無い（またはゴール／版がずれて陳腐化した）場合に
    /// ロードマップを生成して状態へ保存し、消費トークンを返す。
    /// 既存の進行中ゴール（旧 state.json）でも、サイクル開始前のこの経路で初めて生成される。
    /// 生成に失敗してもサイクル自体は止めず、次サイクルで再試行する。
    /// </summary>
    private async Task<TokenUsage> EnsureRoadmapAsync(
        int cycleNumber, List<PhaseRecord> phases, CancellationToken cancellationToken)
    {
        var goal = Fw.Goal;
        if (goal.Status != LongTermGoalStatus.Active)
        {
            return TokenUsage.Zero;
        }
        var roadmap = Fw.Roadmap;
        if (roadmap is not null && roadmap.GoalId == goal.Id && roadmap.GoalVersion == goal.Version)
        {
            return TokenUsage.Zero;
        }
        var timing = BeginPhaseTiming();
        try
        {
            var created = await Planner.CreateRoadmapAsync(cancellationToken);
            // 生成結果の紐づけはエンジン側でも保証する（ランナーの返し間違いに引きずられない）
            created.Roadmap.GoalId = goal.Id;
            created.Roadmap.GoalVersion = goal.Version;
            // 定時実行ではロードマップを実行回ごとに作り直すため、版を実行回に揃える
            if (Fw.CurrentScheduleRunNumber is { } runNumber)
            {
                created.Roadmap.Version = runNumber;
            }
            Fw.Roadmap = created.Roadmap;
            // ロードマップを作り直した（新規・版上げ・定時実行の新しい実行回）場合は
            // 停滞カウンタも仕切り直す（Issue #37）
            Fw.CyclesWithoutStepProgress = 0;
            if (created.GoalCompletionCriteria.Count > 0)
            {
                goal.CompletionCriteria = created.GoalCompletionCriteria.ToList();
            }
            Log?.Invoke($"[cycle {cycleNumber}] ロードマップ生成: ステップ {created.Roadmap.Steps.Count} 件" +
                        $"（現在のステップ: {created.Roadmap.CurrentStep?.Title ?? "（なし）"}）");
            RecordPhase(phases, CyclePhaseKind.RoadmapCreation, "ロードマップ生成", "プランナー", null,
                timing, created.Usage,
                $"ステップ {created.Roadmap.Steps.Count} 件を生成" +
                $"（現在のステップ: {created.Roadmap.CurrentStep?.Title ?? "（なし）"}）");
            return created.Usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log?.Invoke($"[cycle {cycleNumber}] ロードマップ生成に失敗しました（次サイクルで再試行します）: {ex.Message}");
            RecordPhase(phases, CyclePhaseKind.RoadmapCreation, "ロードマップ生成", "プランナー", null,
                timing, TokenUsage.Zero,
                "ロードマップ生成に失敗（次サイクルで再試行）");
            return TokenUsage.Zero;
        }
    }

    /// <summary>
    /// 候補が示したステップリンクを検証して確定する。リンクが無い／対象ステップが
    /// 見つからない／既に完了している場合は、現在のステップ（最も手前の未完了）へ倒す。
    /// </summary>
    private string? ResolveStepLink(string? proposedStepId)
    {
        var roadmap = Fw.Roadmap;
        if (roadmap is null)
        {
            return null;
        }
        var proposed = proposedStepId is not null
            ? roadmap.Steps.FirstOrDefault(s => s.Id == proposedStepId)
            : null;
        var step = proposed is { Status: not RoadmapStepStatus.Completed }
            ? proposed
            : roadmap.CurrentStep;
        return step?.Id;
    }

    /// <summary>短期ゴールが紐づくステップを、未着手なら進行中にする。</summary>
    private void MarkStepInProgress(ShortTermGoal goal)
    {
        if (goal.RoadmapStepId is null || Fw.Roadmap is null)
        {
            return;
        }
        var step = Fw.Roadmap.Steps.FirstOrDefault(s => s.Id == goal.RoadmapStepId);
        if (step is { Status: RoadmapStepStatus.NotStarted })
        {
            step.Status = RoadmapStepStatus.InProgress;
            Fw.Roadmap.UpdatedAt = DateTimeOffset.Now;
        }
    }

    /// <summary>ステップ Id からタイトルを引く（表示用）。</summary>
    private string? ResolveStepTitle(string? stepId) =>
        stepId is null || Fw.Roadmap is null
            ? null
            : Fw.Roadmap.Steps.FirstOrDefault(s => s.Id == stepId)?.Title;

    /// <summary>
    /// ロードマップ評価を状態と報告へ反映する。ステップ状態の更新、報告への進捗メモ、
    /// 改訂の申し送り（教訓への記録。自動では組み替えない）、達成判定を行う。
    /// 達成は「評価が達成と言い、かつ全ステップ完了」の両方が揃った場合のみ遷移させる。
    /// </summary>
    private void ApplyRoadmapEvaluation(
        Roadmap roadmap, RoadmapEvaluationResult evaluation, CycleReport report, int cycleNumber)
    {
        foreach (var stepEval in evaluation.StepEvaluations)
        {
            var step = roadmap.Steps.FirstOrDefault(s => s.Id == stepEval.StepId);
            if (step is null)
            {
                continue;
            }
            if (step.Status != stepEval.Status)
            {
                Log?.Invoke($"[cycle {cycleNumber}] ロードマップ: ステップ{step.Order}『{step.Title}』" +
                            $" {step.Status} → {stepEval.Status}（{stepEval.Rationale}）");
                step.Status = stepEval.Status;
            }
            step.EvaluatedAt = DateTimeOffset.Now;
            step.EvaluationNote = stepEval.Rationale;
        }
        roadmap.UpdatedAt = DateTimeOffset.Now;
        // プランナーの窓口への申し送り（Issue #36）を報告へ保存する。
        // 空の場合は null のままにし、窓口表示では作業概要で代用する。
        report.FrontDeskHandover = string.IsNullOrWhiteSpace(evaluation.FrontDeskHandover)
            ? null
            : evaluation.FrontDeskHandover.Trim();

        var achievedNow = evaluation.LongTermGoalAchieved
                          && roadmap.AllStepsCompleted
                          && Fw.Goal is { Status: LongTermGoalStatus.Active };
        if (achievedNow)
        {
            Fw.Goal.Status = LongTermGoalStatus.Achieved;
            Fw.Goal.UpdatedAt = DateTimeOffset.Now;
            Fw.Status = GoalFrameworkStatus.Achieved;
            Fw.UpdatedAt = DateTimeOffset.Now;
            report.LongTermGoalAchieved = true;
            if (Fw.ScheduleId is not null && Fw.CurrentScheduleRunNumber is { } runNumber)
            {
                // 定時実行: 今回分が達成したら次回待ちへ戻る。次回発火までは
                // 待機して LLM を呼ばず、発火で新しい実行回が始まる（Issue #32）
                Fw.LastScheduleRunCompletedAt = DateTimeOffset.Now;
                if (Fw.CurrentScheduleRunScheduledFor is { } scheduledFor)
                {
                    MailboxState.MarkScheduleCompleted(
                        _state, Fw.ScheduleId, scheduledFor);
                }
                Fw.CurrentScheduleRunNumber = null;
                Fw.CurrentScheduleRunScheduledFor = null;
                var schedule = _state.FindSchedule(Fw.ScheduleId);
                var nextNote = schedule is { Enabled: true }
                               && ScheduleCalculator.NextFireAt(schedule, _clock()) is { } next
                    ? $"次回は {next:yyyy/MM/dd HH:mm} に発火します。"
                    : "有効な次回発火はありません。";
                Log?.Invoke($"[cycle {cycleNumber}] 定時実行 第{runNumber}回『{Fw.Goal.Title}』が" +
                            $"今回分を達成し、次回待ちへ戻ります。{nextNote}");
            }
            else
            {
                Log?.Invoke($"[cycle {cycleNumber}] 長期ゴール『{Fw.Goal.Title}』を達成しました。" +
                            "全ステップ完了かつ完了条件を満たしたため、完了報告を出して待機へ戻ります。");
            }
        }

        var noteLines = new List<string>
        {
            $"ロードマップ v{roadmap.Version}: ステップ {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
            (roadmap.CurrentStep is { } current
                ? $"（現在のステップ: ステップ{current.Order}『{current.Title}』）"
                : "（全ステップ完了）"),
        };
        if (!string.IsNullOrWhiteSpace(evaluation.Notes))
        {
            noteLines.Add($"評価: {evaluation.Notes}");
        }
        if (achievedNow)
        {
            noteLines.Add($"長期ゴール『{Fw.Goal.Title}』の完了条件を満たし、達成と判定しました。");
        }
        if (!string.IsNullOrWhiteSpace(evaluation.RevisionNote))
        {
            // ロードマップの大幅な組み替えは自動実行せず、申し送りとして教訓に残す
            Fw.Lessons.Add($"[ロードマップ改訂の申し送り サイクル {cycleNumber}] {evaluation.RevisionNote}");
            noteLines.Add($"改訂の申し送り: {evaluation.RevisionNote}（教訓に記録。自動では組み替えません）");
        }
        report.RoadmapNote = string.Join("\n", noteLines);
    }

    /// <summary>
    /// ロードマップ改訂案が「軽微な改訂」として自律適用できるかを分類する。
    /// 軽微な改訂 = 未着手ステップの完了条件の具体化、未完了ステップの分割、
    /// ステップの追加、完了済みステップの位置を変えない範囲での順序変更。
    /// 進行中ステップの完了条件の変更は、作業の途中で物差しを変えないため軽微には
    /// 含めない（作業が始まった対象の物差しは途中で変えない原則）。
    /// 完了済みステップの変更、長期ゴールの完了条件の変更、参照が解決できない変更が
    /// 1件でも含まれる場合は全体を適用せず、blockedReason に理由を返す。
    /// </summary>
    private static bool IsMinorRevision(
        Roadmap roadmap, RoadmapRevisionProposal revision, out string blockedReason)
    {
        foreach (var item in revision.Revisions)
        {
            switch (item.Kind)
            {
                case RoadmapRevisionKind.RefineCriteria:
                {
                    var step = FindStep(roadmap, item.StepId);
                    if (step is null)
                    {
                        blockedReason = "完了条件の具体化の対象ステップが見つかりません。";
                        return false;
                    }
                    if (step.Status == RoadmapStepStatus.Completed)
                    {
                        blockedReason = $"完了済みステップ『{step.Title}』の完了条件は変更できません。";
                        return false;
                    }
                    if (step.Status == RoadmapStepStatus.InProgress)
                    {
                        // 作業が始まった対象の物差しは、作業の途中で変えない。
                        // 進行中ステップの完了条件の変更は自動適用せず、確認待ちへ回す
                        // （未着手ステップへの具体化は従来どおり自動適用でよい）。
                        blockedReason = $"進行中ステップ『{step.Title}』の完了条件は、作業の途中で物差しを変えないため自動適用できません。";
                        return false;
                    }
                    if (item.CompletionCriteria is null || item.CompletionCriteria.Count == 0)
                    {
                        blockedReason = "完了条件の具体化に新しい完了条件が含まれていません。";
                        return false;
                    }
                    break;
                }
                case RoadmapRevisionKind.SplitStep:
                {
                    var step = FindStep(roadmap, item.StepId);
                    if (step is null)
                    {
                        blockedReason = "分割の対象ステップが見つかりません。";
                        return false;
                    }
                    if (step.Status == RoadmapStepStatus.Completed)
                    {
                        blockedReason = $"完了済みステップ『{step.Title}』は分割できません。";
                        return false;
                    }
                    if (item.NewSteps is null || item.NewSteps.Count == 0
                        || item.NewSteps.Any(s => string.IsNullOrWhiteSpace(s.Title)))
                    {
                        blockedReason = "分割先のステップが正しく含まれていません。";
                        return false;
                    }
                    break;
                }
                case RoadmapRevisionKind.AddStep:
                {
                    if (item.StepId is not null && FindStep(roadmap, item.StepId) is null)
                    {
                        blockedReason = "ステップ追加の挿入位置が見つかりません。";
                        return false;
                    }
                    if (item.NewSteps is null || item.NewSteps.Count == 0
                        || item.NewSteps.Any(s => string.IsNullOrWhiteSpace(s.Title)))
                    {
                        blockedReason = "追加するステップが正しく含まれていません。";
                        return false;
                    }
                    break;
                }
                case RoadmapRevisionKind.ReorderSteps:
                {
                    if (item.StepOrder is null
                        || item.StepOrder.Count != roadmap.Steps.Count
                        || item.StepOrder.Distinct().Count() != roadmap.Steps.Count
                        || roadmap.Steps.Any(s => !item.StepOrder.Contains(s.Id)))
                    {
                        blockedReason = "順序変更のステップ並びが現在のロードマップと一致しません。";
                        return false;
                    }
                    // 完了済みステップは同じ位置にいなければならない（履歴を動かさない）
                    var ordered = roadmap.Steps.OrderBy(s => s.Order).ToList();
                    for (var i = 0; i < ordered.Count; i++)
                    {
                        if (ordered[i].Status == RoadmapStepStatus.Completed
                            && item.StepOrder[i] != ordered[i].Id)
                        {
                            blockedReason = $"完了済みステップ『{ordered[i].Title}』の位置は変更できません。";
                            return false;
                        }
                    }
                    break;
                }
                case RoadmapRevisionKind.ChangeCompletedStep:
                    blockedReason = "完了済みステップの変更が含まれています。";
                    return false;
                case RoadmapRevisionKind.ChangeGoalCriteria:
                    blockedReason = "長期ゴールの完了条件の変更が含まれています。";
                    return false;
                default:
                    blockedReason = $"未知の改訂種別（{item.Kind}）が含まれています。";
                    return false;
            }
        }
        blockedReason = string.Empty;
        return revision.Revisions.Count > 0;
    }

    private static RoadmapStep? FindStep(Roadmap roadmap, string? stepId) =>
        stepId is null ? null : roadmap.Steps.FirstOrDefault(s => s.Id == stepId);

    /// <summary>
    /// 軽微なロードマップ改訂を適用する。ステップの変更・順序の振り直し・版の更新を行い、
    /// 改訂記録（ロードマップ本体・教訓）へ残して、報告へ載せるメモを返す。
    /// IsMinorRevision で軽微と分類された改訂だけがここへ来る前提。
    /// </summary>
    private string ApplyRoadmapRevision(
        Roadmap roadmap, RoadmapRevisionProposal revision, int cycleNumber)
    {
        var summaryLines = new List<string>();
        foreach (var item in revision.Revisions)
        {
            switch (item.Kind)
            {
                case RoadmapRevisionKind.RefineCriteria:
                {
                    var step = FindStep(roadmap, item.StepId)!;
                    step.CompletionCriteria = item.CompletionCriteria!
                        .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
                    summaryLines.Add($"ステップ{step.Order}『{step.Title}』の完了条件を具体化");
                    break;
                }
                case RoadmapRevisionKind.SplitStep:
                {
                    var step = FindStep(roadmap, item.StepId)!;
                    var index = roadmap.Steps.IndexOf(step);
                    var drafts = item.NewSteps!;
                    roadmap.Steps.RemoveAt(index);
                    for (var i = drafts.Count - 1; i >= 0; i--)
                    {
                        roadmap.Steps.Insert(index, new RoadmapStep
                        {
                            Title = drafts[i].Title.Trim(),
                            CompletionCriteria = drafts[i].CompletionCriteria
                                .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
                            // 先頭の分割先だけ元の状態（進行中など）を引き継ぐ
                            Status = i == 0 ? step.Status : RoadmapStepStatus.NotStarted,
                        });
                    }
                    summaryLines.Add(
                        $"ステップ{step.Order}『{step.Title}』を {drafts.Count} 件へ分割" +
                        $"（{string.Join("／", drafts.Select(d => d.Title.Trim()))}）");
                    break;
                }
                case RoadmapRevisionKind.AddStep:
                {
                    var drafts = item.NewSteps!;
                    var insertAt = item.StepId is null
                        ? roadmap.Steps.Count
                        : roadmap.Steps.IndexOf(FindStep(roadmap, item.StepId)!) + 1;
                    for (var i = drafts.Count - 1; i >= 0; i--)
                    {
                        roadmap.Steps.Insert(insertAt, new RoadmapStep
                        {
                            Title = drafts[i].Title.Trim(),
                            CompletionCriteria = drafts[i].CompletionCriteria
                                .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
                        });
                    }
                    summaryLines.Add(
                        $"ステップを追加（{string.Join("／", drafts.Select(d => d.Title.Trim()))}）");
                    break;
                }
                case RoadmapRevisionKind.ReorderSteps:
                {
                    var byId = roadmap.Steps.ToDictionary(s => s.Id);
                    roadmap.Steps = item.StepOrder!.Select(id => byId[id]).ToList();
                    summaryLines.Add("未着手ステップの順序を変更");
                    break;
                }
            }
        }
        // 順序を振り直し、版と改訂記録を更新する
        for (var i = 0; i < roadmap.Steps.Count; i++)
        {
            roadmap.Steps[i].Order = i + 1;
        }
        roadmap.Version++;
        roadmap.UpdatedAt = DateTimeOffset.Now;
        var summary = string.Join("／", summaryLines);
        roadmap.Revisions.Add(new RoadmapRevisionRecord
        {
            AppliedAt = DateTimeOffset.Now,
            Reason = revision.Reason,
            Summary = summary,
            RoadmapVersion = roadmap.Version,
        });
        Fw.Lessons.Add(
            $"[ロードマップ改訂 サイクル {cycleNumber}] 理由: {revision.Reason} / 変更: {summary}");
        Log?.Invoke($"[cycle {cycleNumber}] ロードマップ改訂を自律適用しました" +
                    $"（v{roadmap.Version}）: {summary}（理由: {revision.Reason}）");
        return $"ロードマップ改訂を適用しました（v{roadmap.Version}）: {summary}（理由: {revision.Reason}）";
    }

    /// <summary>適用できなかった改訂案を、確認事項向けに短く要約する。</summary>
    private static string SummarizeRevision(Roadmap roadmap, RoadmapRevisionProposal revision) =>
        string.Join("／", revision.Revisions.Select(item =>
        {
            var target = FindStep(roadmap, item.StepId);
            var targetText = target is not null ? $"『{target.Title}』" : string.Empty;
            return item.Kind switch
            {
                RoadmapRevisionKind.RefineCriteria => $"完了条件の具体化{targetText}",
                RoadmapRevisionKind.SplitStep => $"ステップ分割{targetText}",
                RoadmapRevisionKind.AddStep => "ステップ追加",
                RoadmapRevisionKind.ReorderSteps => "ステップ順序変更",
                RoadmapRevisionKind.ChangeCompletedStep => $"完了済みステップの変更{targetText}",
                RoadmapRevisionKind.ChangeGoalCriteria => "長期ゴールの完了条件の変更",
                _ => item.Kind.ToString(),
            };
        }));

    /// <summary>
    /// ワーカーの実現可能性の申告を整える（Issue #27、#30 で再定義）。
    /// 空の申告と重複を取り除き、理由が空の申告は落とす（根拠の無い申告で
    /// ゴールを緩める口にしないため）。
    /// </summary>
    private static List<CriteriaInfeasibilityDeclaration> FilterFeasibilityDeclarations(
        IReadOnlyList<CriteriaInfeasibilityDeclaration>? declarations)
    {
        var filtered = new List<CriteriaInfeasibilityDeclaration>();
        if (declarations is null)
        {
            return filtered;
        }
        foreach (var declaration in declarations)
        {
            var target = declaration.Criterion?.Trim() ?? string.Empty;
            var reason = declaration.Reason?.Trim() ?? string.Empty;
            if (target.Length == 0 || reason.Length == 0
                || filtered.Any(d => d.Criterion == target))
            {
                continue;
            }
            filtered.Add(new CriteriaInfeasibilityDeclaration
            {
                Criterion = target,
                Reason = reason,
            });
        }
        return filtered;
    }

    /// <summary>実現可能性の判断の表示名。</summary>
    public static string FeasibilityDecisionLabel(CriteriaFeasibilityDecision decision) => decision switch
    {
        CriteriaFeasibilityDecision.RevisedCriteria => "ゴールを修正",
        CriteriaFeasibilityDecision.ChangedSkill => "スキル（ツール）を変更",
        CriteriaFeasibilityDecision.Rejected => "申告を却下",
        CriteriaFeasibilityDecision.Escalated => "往復上限のため確認待ちへ",
        _ => decision.ToString(),
    };

    /// <summary>
    /// 実現可能性の往復上限で確認待ちにする際の、提案形式の確認事項を組み立てる。
    /// 申告と判断の経過・残る論点・推奨案の形にする。
    /// </summary>
    private static string BuildFeasibilityEscalation(
        IReadOnlyList<CriteriaFeasibilityRecord> records)
    {
        var lines = new List<string>
        {
            "ゴールの実現可能性について、ワーカーの申告とプランナーの判断が往復上限まで" +
            "解消しなかったため、実行を行わず確認に回します。",
            "【申告と判断の経過】",
        };
        foreach (var record in records)
        {
            lines.Add($"- {record.Round}回目: {FeasibilityDecisionLabel(record.Decision)}" +
                      $"（{TruncateForEscalation(record.DecisionReason)}）");
            lines.AddRange(record.Declarations.Select(d =>
                $"  - 申告: 「{TruncateForEscalation(d.Criterion)}」: {TruncateForEscalation(d.Reason)}"));
        }
        lines.Add("【残る論点】");
        lines.Add("現在のゴール（期待する成果物）とスキル（使えるツール）の組み合わせでは、" +
                  "ワーカーが実現できないと申告し続けています。ゴールの置き方か、" +
                  "使えるツールの範囲か、どちらを動かすかの判断が必要です。");
        lines.Add("【推奨案】");
        lines.Add("方向修正でゴールの見直し方針や使うツールの指定を伝えるか、ゴール自体の" +
                  "見直し（ゴール更新）を検討してください。そのまま実行させる場合は承認で応答してください。");
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 重大な逸脱で確認待ちにする際の、提案形式の確認事項を組み立てる（Issue #30）。
    /// 逸脱の理由と根拠・残る論点・推奨案の形にする。検証者の指摘はワーカーへ
    /// 直接作業指示として渡さず、軌道修正は上司役の応答を受けたプランナーが担う。
    /// </summary>
    private static string BuildMajorDriftEscalation(
        ShortTermGoal goal, ExecutionResult execution, DirectionCheckResult direction)
    {
        var lines = new List<string>
        {
            "方向確認で重大な逸脱が検知されたため、プランナーの軌道修正を待たず確認に回します。",
            "【逸脱の内容】",
            $"- 短期ゴール: {goal.Title}（狙い: {TruncateForEscalation(goal.Rationale)}）",
            $"- 作業概要: {TruncateForEscalation(execution.Summary)}",
            $"- 逸脱の理由: {TruncateForEscalation(direction.DriftReason)}",
            $"- 根拠: {TruncateForEscalation(direction.Evidence)}",
            "【残る論点】",
            "作業が目的・範囲から大きく外れています。このまま進めると成果物が目的に" +
            "沿わないものになるため、軌道修正の方針（作業のやり直し範囲、ゴールの" +
            "置き直し、非ゴールの再確認など）の判断が必要です。",
            "【推奨案】",
            "方向修正で軌道修正の方針を伝えて次サイクルでプランナーに立て直させるか、" +
            "やり直しで同じ短期ゴールを再実行してください。逸脱が誤検知でこのまま" +
            "進めてよい場合は承認で応答してください。",
        };
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 実行自体が完了しなかった場合の、提案形式の確認事項を組み立てる。
    /// </summary>
    private static string BuildExecutionFailureEscalation(
        ShortTermGoal goal, ExecutionResult execution, DirectionCheckResult? direction)
    {
        var lines = new List<string>
        {
            "短期ゴールの実行が完了しなかったため、確認に回します。",
            "【経過】",
            $"- 短期ゴール: {goal.Title}（狙い: {TruncateForEscalation(goal.Rationale)}）",
            $"- 実行概要: {TruncateForEscalation(execution.Summary)}",
        };
        if (direction is not null)
        {
            lines.Add($"- 方向確認: {(direction.OnTrack ? "軌道上" : DirectionText.SeverityLabel(direction.Severity))}" +
                      $"（{TruncateForEscalation(direction.Notes)}）");
        }
        lines.Add("【残る論点】");
        lines.Add("作業が途中で止まっています。同じゴールをやり直すか、ゴールの置き方や" +
                  "使うツールを変えるかの判断が必要です。");
        lines.Add("【推奨案】");
        lines.Add("やり直しで同じ短期ゴールを再実行するか、方向修正で進め方の指示を" +
                  "伝えてください。このまま次へ進めてよい場合は承認で応答してください。");
        return string.Join("\n", lines);
    }

    /// <summary>確認事項の経過欄向けに、1項目を短く丸める（全文は報告側に残る）。</summary>
    private static string TruncateForEscalation(string text) =>
        text.Length <= 120 ? text : text[..120] + "…";

    /// <summary>状態に保持する介入履歴の上限件数（古いものから落とす）。</summary>
    public const int MaxInterventions = 100;

    /// <summary>
    /// 上司の介入を状態ストアへ記録する（窓口のツール呼び出しから呼ばれる）。
    /// 報告・ゴールツリーで「上司の介入」として見えるようにするための履歴で、
    /// 窓口セッションを初期化しても失われない。
    /// </summary>
    public SupervisorIntervention RecordIntervention(SupervisorInterventionKind kind, string detail)
        => RecordIntervention(_state.ActiveFramework, kind, detail);

    /// <summary>
    /// 上司の介入を指定した枠組みへ記録する（ゴール追加・切り替え・アーカイブなど、
    /// 対象の枠組みが決まっている場合）。枠組みが無い場合は記録だけ作って返す。
    /// </summary>
    public SupervisorIntervention RecordIntervention(
        GoalFramework? framework, SupervisorInterventionKind kind, string detail)
    {
        var record = new SupervisorIntervention
        {
            Kind = kind,
            Detail = detail.Trim(),
            OccurredAt = DateTimeOffset.Now,
        };
        lock (_instructionLock)
        {
            if (framework is not null)
            {
                framework.Interventions.Add(record);
                while (framework.Interventions.Count > MaxInterventions)
                {
                    framework.Interventions.RemoveAt(0);
                }
                framework.UpdatedAt = DateTimeOffset.Now;
            }
            _state.LastUpdatedAt = DateTimeOffset.Now;
        }
        Log?.Invoke($"上司の介入を記録しました（{kind}）: {record.Detail}");
        return record;
    }

    /// <summary>
    /// 実行中のサイクル／短期ゴールを協調的に中止する（窓口の cancel_current_activity 用）。
    /// 実行中のサイクルがあれば中止理由を残してキャンセルし true を返す。
    /// 中止されたサイクルは例外ではなく、中止と介入を記録した報告として返る。
    /// 実行中でなければ何もせず false を返す。
    /// </summary>
    public bool CancelCurrentActivity(string reason)
    {
        var cts = _activeCycleCts;
        if (cts is null || cts.IsCancellationRequested)
        {
            return false;
        }
        _supervisorCancelReason = string.IsNullOrWhiteSpace(reason)
            ? "上司指示による中止"
            : reason.Trim();
        Log?.Invoke($"上司の介入により実行中のサイクル #{_activeCycleNumber} を中止します: {_supervisorCancelReason}");
        cts.Cancel();
        return true;
    }

    /// <summary>上司の介入で中止されたサイクルの報告を組み立て、状態へ反映する。</summary>
    private CycleReport BuildSupervisorCancelledReport(string reason)
    {
        var cycleNumber = Math.Max(1, _activeCycleNumber);
        var goal = Fw.ShortTermGoals.LastOrDefault(g =>
            g.Status is ShortTermGoalStatus.Running or ShortTermGoalStatus.Running
                or ShortTermGoalStatus.Proposed);
        if (goal is not null)
        {
            goal.Status = ShortTermGoalStatus.Cancelled;
            goal.CompletedAt = DateTimeOffset.Now;
            goal.ResultSummary = $"上司の介入により中止: {reason}";
        }

        var usage = _activeAttemptsUsage.Normalized();
        var report = new CycleReport
        {
            CycleNumber = cycleNumber,
            StartedAt = _activeCycleStartedAt == default ? DateTimeOffset.Now : _activeCycleStartedAt,
            FinishedAt = DateTimeOffset.Now,
            ShortTermGoalTitle = goal?.Title ?? _activeGoalTitle ?? "（短期ゴール決定前）",
            ShortTermGoalId = goal?.Id,
            Outcome = ShortTermGoalStatus.Cancelled,
            CompletedSummary = "上司の介入により、このサイクルは中止されました。",
            DirectionCheck = null,
            Attempts = new List<CycleAttempt>(_activeAttempts),
            Phases = new List<PhaseRecord>(_activePhases),
            ProgressNote = "上司の介入で中止しました。次サイクルで改めて計画します。",
            ScheduleRunNumber = Fw.CurrentScheduleRunNumber,
            ScheduleScheduledFor = Fw.CurrentScheduleRunScheduledFor,
            InterventionNote = $"上司の介入により中止: {reason}",
            InputTokens = usage.InputTokens,
            OutputTokens = usage.OutputTokens,
            TotalTokens = usage.TotalTokens,
            CachedReadTokens = usage.CachedReadTokens,
            CacheWriteTokens = usage.CacheWriteTokens,
        };

        Fw.Reports.Add(report);
        Fw.CycleCount = cycleNumber;
        AddUsageTotals(Fw, usage);
        _state.LastUpdatedAt = DateTimeOffset.Now;
        SetPhase(CyclePhase.Completed);
        Log?.Invoke($"[cycle {cycleNumber}] 上司の介入により中止されました: {reason}");
        SafeInvoke(() => ReportProduced?.Invoke(report));
        return report;
    }

    /// <summary>状態に保持する上司指示の上限件数（古いものから落とす）。</summary>
    public const int MaxSupervisorInstructions = 50;

    /// <summary>
    /// 上司役の自由文の指示を状態ストアへ記録する（窓口チャット経由）。
    /// 決定事項は文脈だけでなく状態に残すという §13 の原則に基づく。
    /// 記録した指示はプランナーが提案時に参照する（継続セッションへの投入は
    /// 窓口ツールブリッジがランナー経由で行う）。
    /// </summary>
    public SupervisorInstruction RecordSupervisorInstruction(string text, string source)
    {
        var framework = _state.ActiveFramework
            ?? throw new InvalidOperationException(
                "指示を受け付けるアクティブな枠組み（長期ゴール）がありません。先にゴールを登録してください。");
        var instruction = new SupervisorInstruction
        {
            Text = text.Trim(),
            RecordedAt = DateTimeOffset.Now,
            Source = source,
        };
        lock (_instructionLock)
        {
            framework.SupervisorInstructions.Add(instruction);
            while (framework.SupervisorInstructions.Count > MaxSupervisorInstructions)
            {
                framework.SupervisorInstructions.RemoveAt(0);
            }
            framework.UpdatedAt = DateTimeOffset.Now;
            _state.LastUpdatedAt = DateTimeOffset.Now;
        }
        Log?.Invoke($"上司役の指示を記録しました（{source}）: {instruction.Text}");
        return instruction;
    }

    /// <summary>
    /// 確認待ちの報告へ上司役の応答を記録し、確認待ちを解除する。
    /// やり直しの場合は次サイクルで同じ短期ゴールが再実行される。ゴール更新は変更提案を採用して長期ゴールを新版にする。
    /// </summary>
    public Task RespondToSupervisorAsync(SupervisorResponseKind kind, string? note = null)
    {
        var report = PendingAttentionReport
                     ?? throw new InvalidOperationException("確認待ちの報告がありません。");
        var trimmedNote = note?.Trim() ?? string.Empty;

        if (kind == SupervisorResponseKind.UpdateGoal)
        {
            // 変更提案の無い報告ではゴール更新できない（画面側でもボタンを無効化する前提）
            if (report.LongTermGoalChangeProposal is null && report.ProposedGoalTitle is null)
            {
                throw new InvalidOperationException("この報告には長期ゴールの変更提案が無いため、ゴール更新はできません。");
            }
        }
        if (kind == SupervisorResponseKind.Retry && report.ShortTermGoalId is null &&
            !Fw.ShortTermGoals.Any(g => g.Title == report.ShortTermGoalTitle))
        {
            throw new InvalidOperationException("やり直し対象の短期ゴールが見つかりません。");
        }

        var record = new SupervisorResponseRecord
        {
            Kind = kind,
            Note = trimmedNote,
            RespondedAt = DateTimeOffset.Now,
            RespondedBy = "上司役",
        };
        report.SupervisorResponses.Add(record);

        switch (kind)
        {
            case SupervisorResponseKind.Approve:
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: 承認。そのまま続行します。");
                break;
            case SupervisorResponseKind.Redirect:
                if (trimmedNote.Length > 0)
                {
                    Fw.Lessons.Add($"[方向修正 サイクル {report.CycleNumber}] {trimmedNote}");
                }
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: 方向修正。メモを教訓に残して続行します。");
                break;
            case SupervisorResponseKind.Retry:
                var retryGoal = report.ShortTermGoalId is not null
                    ? Fw.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
                    : Fw.ShortTermGoals.LastOrDefault(g => g.Title == report.ShortTermGoalTitle);
                Fw.PendingRetryGoalId = retryGoal!.Id;
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: やり直し。次サイクルで『{retryGoal.Title}』を再実行します。");
                break;
            case SupervisorResponseKind.UpdateGoal:
                var goal = Fw.Goal;
                var fromVersion = goal.Version;
                if (!string.IsNullOrWhiteSpace(report.ProposedGoalTitle))
                {
                    goal.Title = report.ProposedGoalTitle;
                }
                if (report.ProposedGoalDescription is not null)
                {
                    goal.Description = report.ProposedGoalDescription;
                }
                goal.Version = fromVersion + 1;
                goal.UpdatedAt = DateTimeOffset.Now;
                goal.ChangeHistory.Add(new GoalChangeRecord
                {
                    ChangedAt = DateTimeOffset.Now,
                    FromVersion = fromVersion,
                    ToVersion = goal.Version,
                    Reason = report.LongTermGoalChangeProposal ?? trimmedNote,
                    ApprovedBy = record.RespondedBy,
                });
                // ゴールが変わったため、旧ゴールのロードマップと完了条件は破棄し、
                // 次サイクル開始時に新しいゴールで作り直す。
                Fw.Roadmap = null;
                goal.CompletionCriteria = new List<string>();
                Log?.Invoke($"[cycle {report.CycleNumber}] 上司役の応答: ゴール更新。長期ゴールを v{fromVersion} → v{goal.Version} にしました（ロードマップは作り直します）。");
                break;
        }

        // 停滞検知で止まっていた場合は、上司役の応答を仕切り直しとして
        // カウンタをリセットする（再開後に新しい猶予サイクルを与える。Issue #37）
        if (report.StagnationDetected)
        {
            Fw.CyclesWithoutStepProgress = 0;
        }
        Fw.PendingAttentionCycleNumber = null;
        _state.LastUpdatedAt = DateTimeOffset.Now;
        if (Phase == CyclePhase.WaitingForSupervisor)
        {
            _activeCycleNumber = report.CycleNumber;
            SetPhase(CyclePhase.Completed);
            _activeCycleNumber = 0;
        }
        SupervisorResponded?.Invoke(report, record);
        // ワーカー文脈は短期ゴールをまたいで維持するため、確認応答でゴールが
        // 閉じてもセッションは破棄しない（Issue #29）。ゴール更新で長期ゴールの
        // 版が上がった場合は、次回実行時に紐づけ（枠組み＋版）不一致として
        // 作り直される
        return Task.CompletedTask;
    }


    // ------------------------------------------------------------------
    // 枠組みの登録簿操作（一般化）
    // 長期ゴール1つに枠組み1つ。エンジンがサイクルを回すのはアクティブな
    // 枠組み1つだけで、切り替えると今の枠組みは進捗ごと保存されて寝て、
    // 別の枠組みが起きる。窓口ツールと画面はこの操作群を通して作用する。
    // ------------------------------------------------------------------

    /// <summary>
    /// 新しい長期ゴールの枠組みを登録簿へ追加する。作業中の枠組みが無ければ
    /// （達成済み・アーカイブ済みだけがアクティブに残っている場合を含む）
    /// 追加した枠組みをアクティブにして開始し、作業中があれば下書きとして積む
    /// （開始は switch_goal / 画面の切り替えで行う）。目的は窓口の深掘りで
    /// 聞き取った内容を渡す（未指定なら空で登録する）。
    /// </summary>
    public GoalFramework AddFramework(
        string title, string? description, GoalPurpose? purpose,
        ConversationOrigin? origin = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("長期ゴールのタイトルが空です。", nameof(title));
        }
        var framework = GoalFramework.Create(
            title, description ?? string.Empty, purpose ?? new GoalPurpose());
        // 出所（作った入口・相手）を記録し、完了等の報告をその入口へ返す（Issue #33）
        framework.Origin = origin?.Clone();
        // 枠組み専用の作業フォルダを割り当てる（Issue #35。実フォルダは
        // ランナーが初回実行時に作る）
        FrameworkWorkspace.EnsureFolderName(framework);
        var activate = CanActivateNewFramework();
        _state.Frameworks.Add(framework);
        if (activate)
        {
            ActivateFramework(framework);
        }
        RecordIntervention(framework, SupervisorInterventionKind.GoalAdded,
            $"新しい長期ゴールを登録しました: 『{framework.Goal.Title}』" +
            (activate ? "（アクティブにして開始）" : "（下書きとして登録。切り替えで開始）"));
        _state.LastUpdatedAt = DateTimeOffset.Now;
        FrameworkChanged?.Invoke();
        return framework;
    }

    /// <summary>
    /// 既存の枠組みを再開・版上げする（窓口の reopen_goal 用。Issue #35）。
    /// 同じ対象の続き・追加調査は、新しい枠組みを作らず同じ枠組みで長期ゴールを
    /// v+1 にし、目的・文脈（セッション）・成果物・作業フォルダを引き継いで
    /// ロードマップだけ作り直す。達成済み・アーカイブ済みでも再開できる。
    /// 定時実行の枠組みは実行回管理と競合するため対象外。
    /// 再開した枠組みをアクティブにする（実行中の別枠組みがあれば中止して切り替える）。
    /// </summary>
    public async Task<GoalFramework> ReopenFrameworkAsync(
        string frameworkIdOrTitle, string? newTitle, string? newDescription,
        string? reason, GoalPurpose? purposeUpdate,
        ConversationOrigin? origin = null,
        CancellationToken cancellationToken = default)
    {
        var target = FindFramework(frameworkIdOrTitle)
            ?? throw new InvalidOperationException(
                $"枠組みが見つかりません: {frameworkIdOrTitle}");
        if (target.ScheduleId is not null)
        {
            throw new InvalidOperationException(
                $"枠組み『{target.Goal.Title}』は定時実行のため再開・版上げできません。" +
                "内容を変えたい場合はスケジュールを取り消してから通常ゴールとして登録してください。");
        }
        if (IsCycleRunning && _cycleFramework?.Id == target.Id)
        {
            throw new InvalidOperationException(
                $"枠組み『{target.Goal.Title}』は現在実行中のため、再開・版上げはできません。" +
                "追加の指示は inject_directive で差し込んでください。");
        }
        var goal = target.Goal;
        var fromVersion = goal.Version;
        if (!string.IsNullOrWhiteSpace(newTitle))
        {
            goal.Title = newTitle.Trim();
        }
        if (!string.IsNullOrWhiteSpace(newDescription))
        {
            goal.Description = newDescription.Trim();
        }
        goal.Version = fromVersion + 1;
        goal.Status = LongTermGoalStatus.Active;
        goal.UpdatedAt = DateTimeOffset.Now;
        goal.ChangeHistory.Add(new GoalChangeRecord
        {
            ChangedAt = DateTimeOffset.Now,
            FromVersion = fromVersion,
            ToVersion = goal.Version,
            Reason = string.IsNullOrWhiteSpace(reason)
                ? "追加の依頼による再開・版上げ"
                : reason.Trim(),
            ApprovedBy = "上司役",
        });
        // ロードマップと完了条件は作り直す。目的・報告・教訓・作業フォルダ・
        // セッション文脈は引き継ぐ（セッションは版が上がっても同じ枠組み分を
        // 復元する。Issue #35）
        target.Roadmap = null;
        goal.CompletionCriteria = new List<string>();
        target.PendingAttentionCycleNumber = null;
        target.PendingRetryGoalId = null;
        if (purposeUpdate is not null)
        {
            target.Purpose.MergeFrom(purposeUpdate);
        }
        if (origin is not null)
        {
            target.Origin = origin.Clone();
        }
        FrameworkWorkspace.EnsureFolderName(target);
        target.Status = GoalFrameworkStatus.Suspended;
        RecordIntervention(target, SupervisorInterventionKind.GoalReopened,
            $"枠組み『{goal.Title}』を再開し、長期ゴールを v{fromVersion} → v{goal.Version} にしました" +
            (string.IsNullOrWhiteSpace(reason) ? "。" : $"（理由: {reason.Trim()}）。"));
        _state.LastUpdatedAt = DateTimeOffset.Now;
        // アクティブ化（実行中の別枠組みがあれば中止して切り替える。
        // 既にアクティブな枠組みの再開は切り替えが早期リターンするため直接起こす）
        if (_state.ActiveFrameworkId == target.Id)
        {
            ActivateFramework(target);
        }
        else
        {
            await SwitchFrameworkAsync(target.Id, cancellationToken);
        }
        FrameworkChanged?.Invoke();
        return target;
    }

    /// <summary>
    /// 親枠組みから派生した新しい枠組みを登録する（窓口の derive_goal 用。Issue #35）。
    /// 目的は別だが素材が共通する依頼向けで、親の直近報告要約と成果物の所在を
    /// 文脈へ入れ、親の作業フォルダを読み取り専用で見れるようにする。
    /// 作業中の枠組みが無ければ（達成済み・アーカイブ済みだけが残っている
    /// 場合を含む）派生先が動き出し、作業中があれば下書きとして積まれる。
    /// </summary>
    public GoalFramework DeriveFramework(
        string parentFrameworkIdOrTitle, string title, string? description,
        GoalPurpose? purpose, ConversationOrigin? origin = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("長期ゴールのタイトルが空です。", nameof(title));
        }
        var parent = FindFramework(parentFrameworkIdOrTitle)
            ?? throw new InvalidOperationException(
                $"派生元の枠組みが見つかりません: {parentFrameworkIdOrTitle}");
        FrameworkWorkspace.EnsureFolderName(parent);
        // 目的が渡されなければ親の目的を引き継ぐ（素材共通の派生では
        // 受け手・成功の定義などが近いことが多いため。後から更新できる）
        var effectivePurpose = purpose is { IsEmpty: false }
            ? purpose
            : ClonePurpose(parent.Purpose);
        var framework = GoalFramework.Create(
            title, description ?? string.Empty, effectivePurpose);
        framework.Origin = origin?.Clone();
        framework.ParentFrameworkId = parent.Id;
        framework.ParentWorkFolderName = parent.WorkFolderName;
        framework.ParentContextSummary = BuildParentContextSummary(parent);
        // 枠組みメモは親の直近分を引き継ぐ（素材共通の派生で記録を活かす。Issue #44）
        framework.Notes = parent.Notes.TakeLast(50)
            .Select(n => new FrameworkNote
            {
                RecordedAt = n.RecordedAt,
                Author = n.Author,
                Text = n.Text,
            })
            .ToList();
        FrameworkWorkspace.EnsureFolderName(framework);
        var activate = CanActivateNewFramework();
        _state.Frameworks.Add(framework);
        if (activate)
        {
            ActivateFramework(framework);
        }
        RecordIntervention(framework, SupervisorInterventionKind.GoalDerived,
            $"枠組み『{parent.Goal.Title}』から派生して『{framework.Goal.Title}』を登録しました" +
            (activate ? "（アクティブにして開始）。" : "（下書きとして登録。切り替えで開始）。"));
        RecordIntervention(parent, SupervisorInterventionKind.GoalDerived,
            $"この枠組みから『{framework.Goal.Title}』が派生しました。");
        _state.LastUpdatedAt = DateTimeOffset.Now;
        FrameworkChanged?.Invoke();
        return framework;
    }

    private static GoalPurpose ClonePurpose(GoalPurpose source) => new()
    {
        Why = source.Why,
        Background = source.Background,
        Audience = source.Audience,
        SuccessDefinition = source.SuccessDefinition,
        NonGoals = new List<string>(source.NonGoals),
        ArtifactFileRequired = source.ArtifactFileRequired,
    };

    /// <summary>派生時点の親の要約（直近報告・成果物の所在・作業フォルダ）。</summary>
    private string BuildParentContextSummary(GoalFramework parent)
    {
        var lines = new List<string>
        {
            $"派生元: 『{parent.Goal.Title}』（v{parent.Goal.Version}／" +
            $"作業フォルダ: {FrameworkWorkspace.FolderPath(_frameworksRoot, parent)}／読み取り専用で参照可）",
        };
        var lastReport = parent.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        if (lastReport is not null)
        {
            lines.Add($"派生元の直近報告（サイクル #{lastReport.CycleNumber}" +
                      $"『{lastReport.ShortTermGoalTitle}』）: {lastReport.CompletedSummary}");
            var evidence = lastReport.VerificationEvidence
                .Where(e => !string.IsNullOrWhiteSpace(e)).Take(5).ToList();
            if (evidence.Count > 0)
            {
                lines.Add($"派生元の成果物の所在・証拠: {string.Join("／", evidence)}");
            }
        }
        if (parent.Lessons.Count > 0)
        {
            lines.Add($"派生元の教訓（直近）: {string.Join("／", parent.Lessons.TakeLast(3))}");
        }
        var parentNotes = FrameworkNotes.RecentLines(parent, 5);
        if (parentNotes.Count > 0)
        {
            lines.Add($"派生元の枠組みメモ（直近）: {string.Join("／", parentNotes)}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 既存の枠組みの目的を部分更新する（窓口の update_goal_purpose 用）。
    /// 対象は Id／タイトル指定、未指定ならアクティブな枠組み。値のある項目だけを
    /// 上書きし、既存の記録は消さない。移行直後や画面から追加した枠組みのように
    /// 目的が空の枠組みへ、後から深掘りした内容を記録するための口。
    /// 更新は介入履歴に残し、次回以降の提案・実行・検証の文脈へ目的が反映される。
    /// 実際に変わった項目のラベル一覧を返す（対象が無ければ例外）。
    /// </summary>
    public (GoalFramework Framework, List<string> ChangedLabels) UpdateFrameworkPurpose(
        string? frameworkIdOrTitle, GoalPurpose purpose)
    {
        var target = string.IsNullOrWhiteSpace(frameworkIdOrTitle)
            ? _state.ActiveFramework
            : FindFramework(frameworkIdOrTitle);
        if (target is null)
        {
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(frameworkIdOrTitle)
                ? "アクティブな枠組み（長期ゴール）が無いため、目的を記録できません。先に add_goal でゴールを登録してください。"
                : $"枠組みが見つかりません: {frameworkIdOrTitle}");
        }
        var changed = target.Purpose.MergeFrom(purpose ?? new GoalPurpose());
        if (changed.Count > 0)
        {
            target.UpdatedAt = DateTimeOffset.Now;
            RecordIntervention(target, SupervisorInterventionKind.GoalPurposeUpdated,
                $"枠組み『{target.Goal.Title}』の目的を更新しました（{string.Join("／", changed)}）。");
            _state.LastUpdatedAt = DateTimeOffset.Now;
            FrameworkChanged?.Invoke();
        }
        return (target, changed);
    }

    /// <summary>
    /// アクティブな枠組みを切り替える。実行中のサイクルがあれば、まず現在の活動を
    /// 中止（介入として記録）し、サイクルが閉じるのを待ってから切り替える。
    /// 今の枠組みは進捗ごと保存されて休止し、切り替え先が起きる。確認待ちは
    /// 枠組みごとに残り、戻ってきたときにそのまま応答できる。
    /// </summary>
    public async Task<GoalFramework> SwitchFrameworkAsync(
        string frameworkIdOrTitle, CancellationToken cancellationToken = default)
    {
        var target = FindFramework(frameworkIdOrTitle)
            ?? throw new InvalidOperationException(
                $"枠組みが見つかりません: {frameworkIdOrTitle}");
        if (target.Status == GoalFrameworkStatus.Archived)
        {
            throw new InvalidOperationException(
                $"枠組み『{target.Goal.Title}』はアーカイブ済みのため、切り替えられません。");
        }
        var previous = _state.ActiveFramework;
        if (previous is not null && previous.Id == target.Id)
        {
            return target;
        }

        if (IsCycleRunning)
        {
            // 実行中の切り替え: 現在の活動を中止してから切り替える。
            // 中止されたサイクルは介入記録つきの報告として旧枠組みに残る。
            CancelCurrentActivity(
                $"枠組みの切り替え（『{target.Goal.Title}』へ）のため、現在の活動を中止します");
            await WaitForCycleIdleAsync(cancellationToken);
        }

        if (previous is not null && previous.Status == GoalFrameworkStatus.Active)
        {
            previous.Status = GoalFrameworkStatus.Suspended;
            if (previous.Goal.Status == LongTermGoalStatus.Active)
            {
                previous.Goal.Status = LongTermGoalStatus.Suspended;
                previous.Goal.UpdatedAt = DateTimeOffset.Now;
            }
            previous.UpdatedAt = DateTimeOffset.Now;
        }
        ActivateFramework(target);
        var detail = previous is null
            ? $"アクティブな枠組みを『{target.Goal.Title}』にしました。"
            : $"アクティブな枠組みを『{previous.Goal.Title}』から『{target.Goal.Title}』へ切り替えました。";
        RecordIntervention(target, SupervisorInterventionKind.GoalSwitched, detail);
        if (previous is not null)
        {
            RecordIntervention(previous, SupervisorInterventionKind.GoalSwitched, detail);
        }
        _state.LastUpdatedAt = DateTimeOffset.Now;
        FrameworkChanged?.Invoke();
        return target;
    }

    /// <summary>
    /// 枠組みをアーカイブする（達成／中止した枠組みの整理）。記録は残るが、
    /// 一覧の通常表示と切り替え先からは外れる。アクティブな枠組みを
    /// アーカイブした場合は、実行中なら中止してから閉じ、アクティブ無しになる
    /// （次の枠組みは switch_goal / 画面で選ぶ）。
    /// </summary>
    public async Task<GoalFramework> ArchiveFrameworkAsync(
        string frameworkIdOrTitle, CancellationToken cancellationToken = default)
    {
        var target = FindFramework(frameworkIdOrTitle)
            ?? throw new InvalidOperationException(
                $"枠組みが見つかりません: {frameworkIdOrTitle}");
        if (target.Status == GoalFrameworkStatus.Archived)
        {
            return target;
        }
        var wasActive = _state.ActiveFrameworkId == target.Id;
        if (wasActive && IsCycleRunning)
        {
            CancelCurrentActivity(
                $"枠組み『{target.Goal.Title}』のアーカイブのため、現在の活動を中止します");
            await WaitForCycleIdleAsync(cancellationToken);
        }
        target.Status = GoalFrameworkStatus.Archived;
        if (target.Goal.Status == LongTermGoalStatus.Active)
        {
            target.Goal.Status = LongTermGoalStatus.Suspended;
            target.Goal.UpdatedAt = DateTimeOffset.Now;
        }
        // 定時実行の枠組みをアーカイブしたら、スケジュールも止めて
        // 実行待ち分を取り除く（記録は残る）
        if (target.ScheduleId is { } scheduleId
            && _state.FindSchedule(scheduleId) is { } schedule)
        {
            schedule.Enabled = false;
            schedule.CancelledAt ??= _clock();
            _state.ScheduleQueue.RemoveAll(q => q.ScheduleId == scheduleId);
            MailboxState.MarkScheduleFailed(
                _state, scheduleId, null, "枠組みのアーカイブにより実行しません。");
            target.CurrentScheduleRunNumber = null;
            target.CurrentScheduleRunScheduledFor = null;
        }
        target.UpdatedAt = DateTimeOffset.Now;
        if (wasActive)
        {
            _state.ActiveFrameworkId = null;
        }
        RecordIntervention(target, SupervisorInterventionKind.GoalArchived,
            $"枠組み『{target.Goal.Title}』をアーカイブしました。");
        _state.LastUpdatedAt = DateTimeOffset.Now;
        // アーカイブした枠組みのプランナー／ワーカーをレジストリから外し、
        // ワーカー文脈（メモリと保存ファイル）は破棄する（Issue #29）。
        // 切り替えの場合は枠組み単位の保存ファイルに残し、戻ってきたときに
        // その枠組みの文脈から再開する（別枠組みへは混ざらない）
        await _frameworkRunners.DiscardFrameworkAsync(target, cancellationToken);
        FrameworkChanged?.Invoke();
        return target;
    }

    /// <summary>Id の完全一致、次にタイトルの完全一致で枠組みを探す（無ければ null）。</summary>
    public GoalFramework? FindFramework(string? frameworkIdOrTitle)
    {
        if (string.IsNullOrWhiteSpace(frameworkIdOrTitle))
        {
            return null;
        }
        var key = frameworkIdOrTitle.Trim();
        return _state.Frameworks.FirstOrDefault(f => f.Id == key)
               ?? _state.Frameworks.FirstOrDefault(f => f.Goal.Title == key);
    }

    /// <summary>
    /// 新規・派生枠組みをそのまま開始してよいか。アクティブな枠組みが無い場合に
    /// 加え、達成済み・アーカイブ済みだけがアクティブに残っている場合も開始する
    /// （達成後もアクティブポインタは残るため、null 判定だけだと新規依頼が
    /// 下書きになって切り替え指示なしに始まらない）。作業中（未完了）の
    /// 枠組みがある場合は従来どおり下書きとして積む。
    /// </summary>
    private bool CanActivateNewFramework()
    {
        var active = _state.ActiveFramework;
        return active is null
               || active.Status is GoalFrameworkStatus.Achieved or GoalFrameworkStatus.Archived
               || active.Goal.Status == LongTermGoalStatus.Achieved;
    }

    /// <summary>枠組みをアクティブにする（状態と長期ゴール側の状態を揃える）。</summary>
    private void ActivateFramework(GoalFramework framework)
    {
        _state.ActiveFrameworkId = framework.Id;
        if (framework.Status is GoalFrameworkStatus.Draft or GoalFrameworkStatus.Suspended)
        {
            framework.Status = GoalFrameworkStatus.Active;
        }
        if (framework.Goal.Status is LongTermGoalStatus.Draft or LongTermGoalStatus.Suspended)
        {
            framework.Goal.Status = LongTermGoalStatus.Active;
            framework.Goal.UpdatedAt = DateTimeOffset.Now;
        }
        framework.UpdatedAt = DateTimeOffset.Now;
    }

    /// <summary>実行中サイクルが閉じるまで待つ（切り替え・アーカイブの前処理）。</summary>
    private async Task WaitForCycleIdleAsync(CancellationToken cancellationToken)
    {
        while (IsCycleRunning)
        {
            await Task.Delay(50, cancellationToken);
        }
    }

    // ------------------------------------------------------------------
    // 定時実行（スケジュール実行、Issue #32）
    // スケジュール1つに枠組み1つ。常駐ループが時刻を見て発火分を実行キューへ
    // 入れ、作業中・一時停止中・確認待ち中は順番待ちする（並列実行はしない）。
    // 実行回ごとにロードマップを作り直し、今回分が達成したら次回待ちへ戻る。
    // ------------------------------------------------------------------

    /// <summary>
    /// 定時実行スケジュールを登録する。枠組みを1つ作るが、発火時刻までは
    /// 開始しない（アクティブ化もしない）。目的は窓口の深掘りで聞き取った
    /// 内容を渡し、毎回の実行で共通に使う。
    /// </summary>
    public (GoalSchedule Schedule, GoalFramework Framework) AddSchedule(
        string title, string? description, GoalPurpose? purpose,
        ScheduleRecurrence recurrence, IReadOnlyList<DayOfWeek> daysOfWeek,
        string timeOfDay, DateTimeOffset? onceAt,
        ConversationOrigin? origin = null)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("長期ゴールのタイトルが空です。", nameof(title));
        }
        if (onceAt is null && daysOfWeek.Count == 0)
        {
            throw new ArgumentException("発火する曜日が指定されていません。", nameof(daysOfWeek));
        }
        if (onceAt is null && ScheduleCalculator.ParseTimeOfDay(timeOfDay) is null)
        {
            throw new ArgumentException(
                $"発火時刻を解釈できません: {timeOfDay}（\"HH:mm\" 形式で指定してください）",
                nameof(timeOfDay));
        }
        // 定期実行は回ごとの記録を残す意味があるため、明示が無ければ
        // 成果物ファイル要りが既定（Issue #48）。不要と明示されれば従う
        var effectivePurpose = purpose ?? new GoalPurpose();
        effectivePurpose.ArtifactFileRequired ??= true;
        var framework = GoalFramework.Create(
            title, description ?? string.Empty, effectivePurpose);
        var schedule = new GoalSchedule
        {
            FrameworkId = framework.Id,
            Recurrence = recurrence,
            DaysOfWeek = daysOfWeek.Distinct().ToList(),
            TimeOfDay = onceAt is { } at
                ? at.ToString("HH:mm")
                : ScheduleCalculator.ParseTimeOfDay(timeOfDay)!.Value.ToString("HH:mm"),
            OnceAt = onceAt,
            Enabled = true,
            CreatedAt = _clock(),
        };
        framework.ScheduleId = schedule.Id;
        FrameworkWorkspace.EnsureFolderName(framework);
        // 出所（作った入口・相手）を記録し、実行回の報告をその入口へ返す（Issue #33）
        framework.Origin = origin?.Clone();
        _state.Frameworks.Add(framework);
        _state.Schedules.Add(schedule);
        RecordIntervention(framework, SupervisorInterventionKind.ScheduleAdded,
            $"定時実行を登録しました: {ScheduleCalculator.Describe(schedule)}『{framework.Goal.Title}』");
        _state.LastUpdatedAt = _clock();
        FrameworkChanged?.Invoke();
        SafeInvoke(() => ScheduleChanged?.Invoke());
        return (schedule, framework);
    }

    /// <summary>
    /// スケジュールを取り消す（スケジュール Id／枠組み Id／長期ゴールタイトルで指定）。
    /// 以後の発火を止め、実行待ち分も取り除く。実行中の回はそのまま続く。
    /// 枠組みと記録は残る。
    /// </summary>
    public (GoalSchedule Schedule, GoalFramework? Framework) CancelSchedule(
        string scheduleIdOrFrameworkIdOrTitle)
    {
        var schedule = FindSchedule(scheduleIdOrFrameworkIdOrTitle)
                       ?? throw new InvalidOperationException(
                           $"スケジュールが見つかりません: {scheduleIdOrFrameworkIdOrTitle}");
        var framework = _state.FindFramework(schedule.FrameworkId);
        var queued = _state.ScheduleQueue
            .Where(q => q.ScheduleId == schedule.Id).ToList();
        var removed = _state.ScheduleQueue.RemoveAll(q => q.ScheduleId == schedule.Id);
        foreach (var item in queued)
        {
            MailboxState.MarkScheduleFailed(
                _state, schedule.Id, item.ScheduledFor,
                "スケジュール取消により実行しません。");
        }
        schedule.Enabled = false;
        schedule.CancelledAt = _clock();
        RecordIntervention(framework, SupervisorInterventionKind.ScheduleCancelled,
            $"定時実行を取り消しました: {ScheduleCalculator.Describe(schedule)}" +
            $"『{framework?.Goal.Title ?? schedule.FrameworkId}』" +
            (removed > 0 ? $"（実行待ち {removed} 件も取り除きました）" : string.Empty));
        _state.LastUpdatedAt = _clock();
        FrameworkChanged?.Invoke();
        SafeInvoke(() => ScheduleChanged?.Invoke());
        return (schedule, framework);
    }

    /// <summary>スケジュール Id／枠組み Id／長期ゴールタイトルでスケジュールを探す。</summary>
    public GoalSchedule? FindSchedule(string? scheduleIdOrFrameworkIdOrTitle)
    {
        if (string.IsNullOrWhiteSpace(scheduleIdOrFrameworkIdOrTitle))
        {
            return null;
        }
        var key = scheduleIdOrFrameworkIdOrTitle.Trim();
        return _state.Schedules.FirstOrDefault(s => s.Id == key)
               ?? _state.Schedules.FirstOrDefault(s => s.FrameworkId == key)
               ?? _state.Schedules.FirstOrDefault(s =>
                   _state.FindFramework(s.FrameworkId)?.Goal.Title == key);
    }

    /// <summary>
    /// 発火時刻を過ぎたスケジュールを実行キューへ入れる（常駐ループが毎回呼ぶ）。
    /// 寝過ごしは直近1回分だけ入れる。同じスケジュールの実行待ちが既にあれば
    /// 集約して二重に入れない。一時停止中・確認待ち中・作業中でもキューへは
    /// 入り、条件が解けたときに順番に実行される。
    /// </summary>
    public void CheckSchedules()
    {
        lock (_scheduleLock)
        {
            var now = _clock();
            var changed = false;
            foreach (var schedule in _state.Schedules.Where(s => s.Enabled).ToList())
            {
                var due = ScheduleCalculator.DueOccurrence(schedule, now);
                if (due is null)
                {
                    continue;
                }
                schedule.LastFiredScheduledFor = due;
                schedule.LastFiredAt = now;
                changed = true;
                var framework = _state.FindFramework(schedule.FrameworkId);
                if (framework is null || framework.Status == GoalFrameworkStatus.Archived)
                {
                    schedule.Enabled = false;
                    if (framework is not null)
                    {
                        MailboxState.EnqueueScheduleFired(
                            _state, schedule, framework, due.Value, now);
                        MailboxState.MarkScheduleFailed(
                            _state, schedule.Id, due.Value,
                            "枠組みがアーカイブ済みのため実行しません。");
                    }
                    else
                    {
                        MailboxState.EnqueueInbox(_state, new InboxEvent
                        {
                            Kind = InboxEventKind.ScheduleFired,
                            Text = $"定時実行の発火（予定 {due.Value:yyyy/MM/dd HH:mm}）",
                            ReferenceId = schedule.Id,
                            FrameworkId = schedule.FrameworkId,
                            ScheduleId = schedule.Id,
                            ScheduledFor = due.Value,
                            ReceivedAt = now,
                            Status = InboxEventStatus.Failed,
                            LastError = "枠組みが無いため実行しません。",
                            CompletedAt = now,
                            DedupKey = MailboxState.ScheduleDedupKey(
                                schedule.Id, due.Value),
                        });
                    }
                    Log?.Invoke($"定時実行『{framework?.Goal.Title ?? schedule.FrameworkId}』は" +
                                "枠組みが無い／アーカイブ済みのため、スケジュールを無効化しました。");
                    continue;
                }
                if (_state.ScheduleQueue.Any(q => q.ScheduleId == schedule.Id))
                {
                    var aggregated = MailboxState.EnqueueScheduleFired(
                        _state, schedule, framework, due.Value, now);
                    aggregated.Status = InboxEventStatus.Completed;
                    aggregated.CompletedAt = now;
                    aggregated.LastError = "既存の実行待ちへ集約しました。";
                    MailboxState.Prune(_state);
                    Log?.Invoke($"定時実行『{framework.Goal.Title}』が発火しましたが、" +
                                "実行待ちが既にあるため1件に集約しました。");
                    continue;
                }
                _state.ScheduleQueue.Add(new ScheduledRunQueueItem
                {
                    ScheduleId = schedule.Id,
                    FrameworkId = framework.Id,
                    ScheduledFor = due.Value,
                    EnqueuedAt = now,
                });
                MailboxState.EnqueueScheduleFired(
                    _state, schedule, framework, due.Value, now);
                Log?.Invoke($"定時実行『{framework.Goal.Title}』が発火し、実行キューへ入りました" +
                            $"（予定 {due:yyyy/MM/dd HH:mm}／キュー {_state.ScheduleQueue.Count} 件）。");
            }
            if (changed)
            {
                _state.LastUpdatedAt = now;
                SafeInvoke(() => ScheduleChanged?.Invoke());
            }
        }
    }

    /// <summary>
    /// 実行キューの先頭を取り出して実行回を開始する。開始できたら true。
    /// 無効化されたスケジュールやアーカイブ済み枠組みの分は捨てて次を見る。
    /// </summary>
    private bool TryStartNextQueuedRun()
    {
        lock (_scheduleLock)
        {
            while (_state.ScheduleQueue.Count > 0)
            {
                var item = _state.ScheduleQueue[0];
                var schedule = _state.FindSchedule(item.ScheduleId);
                var framework = _state.FindFramework(item.FrameworkId);
                _state.ScheduleQueue.RemoveAt(0);
                if (schedule is null || framework is null
                    || framework.Status == GoalFrameworkStatus.Archived
                    || (!schedule.Enabled && schedule.CancelledAt is not null))
                {
                    MailboxState.MarkScheduleFailed(
                        _state, item.ScheduleId, item.ScheduledFor,
                        "スケジュール取消／枠組み不在のため実行しません。");
                    Log?.Invoke($"実行キューの定時実行（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm}）は" +
                                "スケジュール取消／枠組み不在のため実行しません。");
                    SafeInvoke(() => ScheduleChanged?.Invoke());
                    continue;
                }
                StartScheduledRun(schedule, framework, item);
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 定時実行の新しい実行回を開始する。実行回を数え上げ、ロードマップを
    /// 作り直せる状態（前回の達成を解く）にして枠組みをアクティブにする。
    /// ワーカー／プランナーの文脈は枠組み単位で維持されるため、回をまたいで
    /// 引き継がれる。一回限りは実行開始で無効化する。
    /// </summary>
    private void StartScheduledRun(
        GoalSchedule schedule, GoalFramework framework, ScheduledRunQueueItem item)
    {
        var previous = _state.ActiveFramework;
        if (previous is not null && previous.Id != framework.Id
            && previous.Status == GoalFrameworkStatus.Active)
        {
            previous.Status = GoalFrameworkStatus.Suspended;
            if (previous.Goal.Status == LongTermGoalStatus.Active)
            {
                previous.Goal.Status = LongTermGoalStatus.Suspended;
                previous.Goal.UpdatedAt = DateTimeOffset.Now;
            }
            previous.UpdatedAt = DateTimeOffset.Now;
        }

        MailboxState.MarkScheduleStarted(
            _state, schedule.Id, item.ScheduledFor);
        framework.ScheduleRunCount++;
        framework.CurrentScheduleRunNumber = framework.ScheduleRunCount;
        framework.CurrentScheduleRunScheduledFor = item.ScheduledFor;
        framework.Roadmap = null;
        framework.PendingRetryGoalId = null;
        // 前回の落選候補は今回の計画へ持ち込まない
        framework.Backlog.RemoveAll(b => b.Status == BacklogItemStatus.Pending);
        framework.Goal.Status = LongTermGoalStatus.Active;
        framework.Goal.UpdatedAt = DateTimeOffset.Now;
        framework.Status = GoalFrameworkStatus.Active;
        framework.UpdatedAt = DateTimeOffset.Now;
        _state.ActiveFrameworkId = framework.Id;
        if (schedule.Recurrence == ScheduleRecurrence.Once)
        {
            schedule.Enabled = false;
        }
        _state.LastUpdatedAt = _clock();
        Log?.Invoke($"定時実行 第{framework.CurrentScheduleRunNumber}回『{framework.Goal.Title}』を" +
                    $"開始します（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm}）。" +
                    "ロードマップは今回分として作り直します。");
        FrameworkChanged?.Invoke();
        SafeInvoke(() => ScheduleChanged?.Invoke());
    }

    /// <summary>
    /// 常駐ループ本体（Issue #31、定時実行は #32）。アプリ起動時から回り続け、
    /// 未完了ゴールがあればサイクルを回し、無ければ待機するだけ（LLM は呼ばない）。
    /// 定時実行は毎回時刻を見て発火分を実行キューへ入れ、作業中・一時停止中・
    /// 確認待ち中は順番待ちさせる（並列実行はしない）。現在の枠組みが回せない
    /// 状態（達成・次回待ち・アクティブ無し）になったらキューの先頭を開始する。
    /// 例外で落ちた場合はエラー停止として記録し、Resume（窓口の再開指示）で
    /// 再起動するまで止まったままにする（無限リトライでトークンを燃やさない）。
    /// </summary>
    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        var announcedWaiting = false;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // 定時実行の発火判定は、一時停止・確認待ち・作業中でも行い、
                // 発火分はキューに溜める（再開・応答・作業完了後に順番に実行）
                CheckSchedules();

                if (IsPaused)
                {
                    SetRunState(EngineRunState.Paused);
                    await Task.Delay(500, cancellationToken);
                    continue;
                }

                if (IsAwaitingSupervisorResponse)
                {
                    // 確認待ち: 応答があるまで次サイクルへ進まない
                    SetRunState(EngineRunState.WaitingForSupervisor);
                    await Task.Delay(500, cancellationToken);
                    continue;
                }

                if (!HasRunnableFramework() && !TryStartNextQueuedRun())
                {
                    var framework = _state.ActiveFramework;
                    if (!announcedWaiting)
                    {
                        Log?.Invoke(framework is null
                            ? "アクティブな枠組みが無いため、ゴールの登録を待機します。"
                            : framework.ScheduleId is not null
                                ? $"定時実行『{framework.Goal.Title}』は次回発火を待機します。"
                                : $"枠組み『{framework.Goal.Title}』は{(framework.Status == GoalFrameworkStatus.Archived ? "アーカイブ済み" : "達成済み")}のため、切り替えを待機します。");
                        announcedWaiting = true;
                    }
                    SetRunState(EngineRunState.Waiting);
                    await Task.Delay(500, cancellationToken);
                    continue;
                }
                announcedWaiting = false;

                SetRunState(EngineRunState.Running);
                await RunOneCycleAsync(cancellationToken);

                // 暴走防止に短い待機を挟む（待機中はLLMを回さない設計）
                await Task.Delay(1000, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // アプリ完全終了（StopLoopAsync）による協調的キャンセルは正常系
        }
        catch (Exception ex)
        {
            _loopError = ex.Message;
            SetRunState(EngineRunState.Error);
            Log?.Invoke($"エラーで停止しました: {ex.Message}" +
                        "（窓口で再開を指示するとループを再起動します）");
            SafeInvoke(() => LoopFailed?.Invoke(ex.Message));
        }
    }
}
