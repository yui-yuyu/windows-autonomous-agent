using System.Text.Json.Nodes;
using Agent.Core.Engine.Transport;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;

namespace Agent.Core.Engine.Runners.Maf.Sessions;

/// <summary>ワーカーセッションの用意結果（プロンプトの形の区別用）。</summary>
internal enum WorkerSessionKind
{
    /// <summary>新規セッション（初回ターンのフルプロンプト）。</summary>
    New,
    /// <summary>同じ短期ゴールの継続（やり直し・申告への判断後）。</summary>
    SameGoal,
    /// <summary>前ゴールまでの文脈を引き継いだ次の短期ゴール（Issue #29）。</summary>
    NextGoal,
}

/// <summary>
/// セッション種別から呼び出し種別への対応（セッション側の関心事）。
/// ログ種別名などの観測用文字列は AgentCallKind 側の対応表が持つ。
/// </summary>
internal static class WorkerSessionKindExtensions
{
    internal static AgentCallKind ToAgentCallKind(this WorkerSessionKind kind) => kind switch
    {
        WorkerSessionKind.New => AgentCallKind.WorkerExecuteNew,
        WorkerSessionKind.SameGoal => AgentCallKind.WorkerExecuteSameGoal,
        _ => AgentCallKind.WorkerExecuteNextGoal,
    };
}

/// <summary>
/// ワーカーの継続セッション管理（Issue #53 続き）。所有者は組み立て側
/// （レジストリ）で、WorkerRunner へ注入される。Runner は実行のたびに
/// リース（<see cref="AcquireAsync"/>）を借りて「用意して」と頼み、
/// 実行・結果解釈だけを行う（文面の組み立ては WorkerAgentFactory）。
/// 保存・復元・履歴保持の
/// 作り直し・無効化・破棄はここが担う。
///
/// セッションはこの枠組み＋長期ゴールの版に紐づけ、短期ゴールをまたいで
/// 文脈を維持する（同じゴールの再試行も、次のゴールも同じセッションで
/// 続ける。Issue #29）。保存ファイルは枠組みごとに分かれているため、
/// 別枠組みの文脈は混ざらない。作り直すのは長期ゴールの版上げ・
/// 枠組みアーカイブ・実行中止（メモリのみ無効化）のとき。
/// エージェント（指示＋ツール）はスキル構成ごとに作り、スキルが変わる
/// 場合は履歴を保持したまま作り直す。StepRecorder は試行ごとに
/// リセットして使う（ツールはレコーダへの参照を保持するため、
/// エージェント再作成でも同じレコーダを渡す）。
/// </summary>
internal sealed class WorkerSession : IWorkerSessionLifecycle
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly WorkerAgentFactory _agentFactory;
    private readonly string _sessionFilePath;

    internal string FrameworkId => _framework.Id;

    internal WorkerSession(
        MafAgentRuntime runtime, GoalFramework framework,
        WorkerAgentFactory agentFactory)
    {
        _runtime = runtime;
        _framework = framework;
        _agentFactory = agentFactory;
        _sessionFilePath = runtime.Settings.WorkerSessionFilePathFor(framework.Id);
    }

    private readonly SemaphoreSlim _lock = new(1, 1);
    private AIAgent? _agent;
    private AgentSession? _session;
    private int _goalVersion;
    // セッション内で最後に実行した短期ゴールの Id（同一ゴールの再試行か、
    // 次のゴールへの移行かをプロンプトの形で区別するために保持する）
    private string? _lastGoalId;
    // 現在のエージェント構成のスキル名（スキル変更の検知用）
    private string? _skillName;
    private StepRecorder? _recorder;
    private IReadOnlyList<string> _toolNotes = Array.Empty<string>();

    /// <summary>
    /// 継続セッションに対応する配布キー（枠組み＋長期ゴールの版）。
    /// 文脈は短期ゴールをまたいで維持されるため、ゴール単位では分けない
    /// （変更の無いナレッジをゴールごとに全文配り直さない。Issue #29）。
    /// </summary>
    internal string KnowledgeKey => $"worker:{FrameworkId}:{_framework.Goal.Version}";

    /// <summary>この枠組みの配布済み指紋だけを破棄する接頭辞。</summary>
    private string KnowledgeKeyPrefix => $"worker:{FrameworkId}:";

    /// <summary>
    /// 圧縮でナレッジ本文が失われた可能性があるため、配布済み指紋を
    /// 破棄して次回は全文を配り直す（実行側のコールバックから呼ばれる）。
    /// </summary>
    internal void ForgetKnowledgeDistribution() =>
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);

    /// <summary>
    /// セッションの排他リースを借りる。実行・保存・無効化はこのリースの
    /// 中で行い、破棄・中止時無効化（レジストリ経由）も同じロックで待つ。
    /// </summary>
    internal async Task<Lease> AcquireAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        return new Lease(this);
    }

    /// <summary>セッションの排他リース。Dispose でロックを返す。</summary>
    internal sealed class Lease : IDisposable
    {
        private readonly WorkerSession _owner;
        private bool _disposed;

        internal Lease(WorkerSession owner) => _owner = owner;

        /// <summary>用意済みエージェント（EnsureAsync の後に有効）。</summary>
        internal AIAgent Agent => _owner._agent!;

        /// <summary>用意済みセッション（EnsureAsync の後に有効）。</summary>
        internal AgentSession Session => _owner._session!;

        /// <summary>ステップレコーダー（EnsureAsync の後に有効）。</summary>
        internal StepRecorder Recorder => _owner._recorder!;

        /// <summary>ツールに関する注意書き（EnsureAsync の後に有効）。</summary>
        internal IReadOnlyList<string> ToolNotes => _owner._toolNotes;

        /// <summary>セッションを用意し、その種別を返す。</summary>
        internal Task<WorkerSessionKind> EnsureAsync(
            ShortTermGoal goal, CancellationToken cancellationToken) =>
            _owner.EnsureAsync(goal, cancellationToken);

        /// <summary>実行後のセッションを保存する。</summary>
        internal Task SaveAsync(CancellationToken cancellationToken) =>
            _owner.SaveAsync(cancellationToken);

        /// <summary>
        /// メモリ上だけ無効化する（中断・エラー時。保存ファイルは残し、
        /// 次回は最後に保存できた状態から復元する）。
        /// </summary>
        internal void Invalidate() => _owner.InvalidateLocked();

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _owner._lock.Release();
        }
    }

    /// <summary>
    /// 実行の中止時に、メモリ上だけ無効化する（Issue #29）。保存ファイルは
    /// 消さず、次回は最後に保存できた状態から復元する。レジストリ経由で
    /// 呼ばれる。
    /// </summary>
    public async Task InvalidateAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            InvalidateLocked();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// セッションを破棄する（メモリと保存ファイルの両方）。文脈は短期
    /// ゴールをまたいで維持されるため、ゴール完了や確認応答では呼ばれず、
    /// 枠組みのアーカイブ時にレジストリ経由で呼ばれる（Issue #29）。
    /// 実行中ならロックで待ち、終わってから破棄する。
    /// </summary>
    public async Task DiscardAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var ownedInMemory = _session is not null;
            InvalidateLocked();
            WorkerSessionFiles.Delete(
                _runtime.Settings, FrameworkId, ownedInMemory,
                _runtime.Observer.OnDiagnosticLog);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// この枠組みのワーカーセッションを用意し、その種別
    /// （新規／同一ゴール継続／次ゴール）を返す（Issue #29）。メモリ上に
    /// セッションがあればそれを使い、無ければエージェントを作って保存
    /// ファイルから復元し、復元できない場合は新規セッションを作る。
    /// スキル（ツール構成）が前回と変わる場合は、履歴を保持したままエージェント
    /// （指示＋ツール）だけを作り直す。
    /// </summary>
    internal async Task<WorkerSessionKind> EnsureAsync(
        ShortTermGoal goal, CancellationToken cancellationToken)
    {
        if (_session is not null && _agent is not null)
        {
            // 再開・版上げ（Issue #35）でも同じ枠組みの文脈を引き継ぐ。
            // 版が変わった場合は指示を更新するため履歴保持で作り直す
            var versionChanged = _goalVersion != _framework.Goal.Version;
            _goalVersion = _framework.Goal.Version;
            var kind = _lastGoalId == goal.Id && !versionChanged
                ? WorkerSessionKind.SameGoal
                : WorkerSessionKind.NextGoal;
            if ((versionChanged
                 || !string.Equals(_skillName, goal.SkillName, StringComparison.Ordinal))
                && !await RebuildAgentKeepingHistoryAsync(goal, cancellationToken))
            {
                // 履歴の引き継ぎに失敗した場合は新規セッションで続行する
                kind = WorkerSessionKind.New;
            }
            _lastGoalId = goal.Id;
            return kind;
        }
        // 初回／無効化後: エージェントを作り、保存ファイルから復元を試みる
        // （枠組み単位のファイルのため、この枠組みの保存分から再開し、
        // 別枠組みの文脈は混ざらない）
        var recorder = new StepRecorder();
        // 記録のたびにライブ更新イベントへ中継する（画面がサイクル完了を待たずに追えるように）
        recorder.StepRecorded = _runtime.Observer.OnStepRecorded;
        var (agent, toolNotes) = await _agentFactory.CreateAsync(goal, recorder, cancellationToken);
        _agent = agent;
        _recorder = recorder;
        _toolNotes = toolNotes;
        _goalVersion = _framework.Goal.Version;
        _skillName = goal.SkillName;
        var restored = await TryRestoreAsync(goal, cancellationToken);
        if (restored is null)
        {
            _session = await agent.CreateSessionAsync(cancellationToken);
            _lastGoalId = goal.Id;
            // 新規文脈には共有ナレッジを全文配り直す
            _runtime.ForgetKnowledgeDistribution(KnowledgeKey);
            return WorkerSessionKind.New;
        }
        _session = restored.Value.Session;
        var restoredKind = restored.Value.LastGoalId == goal.Id
            ? WorkerSessionKind.SameGoal
            : WorkerSessionKind.NextGoal;
        _lastGoalId = goal.Id;
        return restoredKind;
    }

    /// <summary>
    /// スキル（ツール構成）の変更に合わせて、履歴を保持したままワーカーの
    /// エージェント（指示＋ツール）を作り直す（Issue #29）。セッションは
    /// シリアライズ→新エージェントでデシリアライズして引き継ぐ（再起動時の
    /// 復元と同じ経路）。失敗した場合は新規セッションに切り替えて false を返す。

    private async Task<bool> RebuildAgentKeepingHistoryAsync(
        ShortTermGoal goal, CancellationToken cancellationToken)
    {
        try
        {
            var sessionJson = await _agent!.SerializeSessionAsync(
                _session!, null, cancellationToken);
            var (agent, toolNotes) = await _agentFactory.CreateAsync(
                goal, _recorder!, cancellationToken);
            var session = await agent.DeserializeSessionAsync(
                sessionJson, null, cancellationToken);
            _agent = agent;
            _session = session;
            _toolNotes = toolNotes;
            _skillName = goal.SkillName;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"スキル変更時にワーカー文脈を引き継げなかったため、新規セッションで続行します: {ex.Message}");
            var recorder = new StepRecorder();
            recorder.StepRecorded = _runtime.Observer.OnStepRecorded;
            var (agent, toolNotes) = await _agentFactory.CreateAsync(
                goal, recorder, cancellationToken);
            _agent = agent;
            _recorder = recorder;
            _toolNotes = toolNotes;
            _skillName = goal.SkillName;
            _session = await agent.CreateSessionAsync(cancellationToken);
            _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);
            return false;
        }
    }


    /// <summary>
    /// 保存ファイルからワーカーセッションを復元し、セッション内で最後に実行した
    /// 短期ゴールの Id と一緒に返す。ファイルが無い、紐づけ（枠組み＋長期ゴールの
    /// 版）が違う、壊れている場合は null を返し、呼び出し側が新規セッションで
    /// 続行する（落とさない）。
    /// 旧形式（短期ゴール Id 紐づけ、goalVersion 無し）は、枠組みが一致し、かつ
    /// 保存された短期ゴールが現在のゴールと一致する場合だけ引き継ぐ（版を確認
    /// できないため、別ゴールの旧文脈は引き継がない。Issue #29）。
    /// </summary>
    private async Task<(AgentSession Session, string? LastGoalId)?> TryRestoreAsync(
        ShortTermGoal goal, CancellationToken cancellationToken)
    {
        // 枠組み単位のファイルを優先し、無ければ旧形式の単一ファイルを見る
        // （単一ゴール時代のセッションを、移行先の枠組みへ引き継ぐため）
        foreach (var path in new[]
                 {
                     _sessionFilePath,
                     _runtime.Settings.WorkerSessionFilePath,
                 })
        {
            try
            {
                var wrapper = await AgentSessionFileStore.ReadWrapperAsync(
                    path, cancellationToken);
                if (wrapper is null)
                {
                    continue;
                }
                var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
                var savedGoalId = wrapper?["goalId"]?.GetValue<string>();
                var frameworkMatches = savedFrameworkId is null
                                       || savedFrameworkId == FrameworkId;
                if (!frameworkMatches)
                {
                    // 別の枠組みの文脈は引き継がない
                    continue;
                }
                if (wrapper?["goalVersion"] is JsonNode versionNode)
                {
                    if (versionNode.GetValue<int>() > _framework.Goal.Version)
                    {
                        // 保存分より古い版への巻き戻しは引き継がない。
                        // 版上げ（再開）では同じ枠組みの文脈を引き継ぐ（Issue #35）
                        continue;
                    }
                }
                else if (savedGoalId != goal.Id)
                {
                    // 旧形式で別ゴールの文脈は、版を確認できないため引き継がない
                    continue;
                }
                if (AgentSessionFileStore.SessionElement(wrapper) is not { } sessionJson)
                {
                    continue;
                }
                var session = await _agent!.DeserializeSessionAsync(
                    sessionJson, null, cancellationToken);
                return (session, savedGoalId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _runtime.Observer.OnDiagnosticLog(
                    $"ワーカーセッションを復元できなかったため、新規セッションで続行します: {ex.Message}");
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// ワーカーセッションをシリアライズしてファイルへ保存する（枠組み＋長期
    /// ゴールの版への紐づけ付き。goalId は最後に実行した短期ゴールの記録）。
    /// 保存に失敗しても処理は止めず、診断として通知する
    /// （文脈はプロセス内では継続する）。

    internal async Task SaveAsync(CancellationToken cancellationToken)
    {
        if (_agent is null || _session is null)
        {
            return;
        }
        try
        {
            var sessionJson = await _agent.SerializeSessionAsync(
                _session, null, cancellationToken);
            var path = _sessionFilePath;
            var wrapper = new JsonObject
            {
                ["frameworkId"] = FrameworkId,
                ["goalVersion"] = _goalVersion,
                ["goalId"] = _lastGoalId ?? string.Empty,
                ["skillName"] = _skillName,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            await AgentSessionFileStore.WriteWrapperAsync(
                path, wrapper, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"ワーカーセッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションをメモリ上だけ無効化する。保存ファイルは最後に成功した
    /// 状態のまま残るため、次回はそこから復元して再開できる。

    internal void InvalidateLocked()
    {
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);
        _agent = null;
        _session = null;
        _goalVersion = 0;
        _lastGoalId = null;
        _skillName = null;
        _recorder = null;
        _toolNotes = Array.Empty<string>();
    }

    /// <summary>
    /// 実行の中止時に、この枠組みのワーカーセッションをメモリ上だけ無効化する
    /// （Issue #29）。保存ファイルは消さず、次回は最後に保存できた状態から
    /// 復元する。
}
