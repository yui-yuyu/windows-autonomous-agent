using System.Text.Json.Nodes;
using Agent.Core.Engine.Transport;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;

namespace Agent.Core.Engine.Runners.Maf.Sessions;

/// <summary>ワーカーセッションの読み込み結果（プロンプトの形の区別用）。</summary>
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
/// ワーカーのセッション履歴の保存・復元（Issue #53 続き）。所有者は
/// 組み立て側（レジストリ）で、WorkerRunner へ注入される。
///
/// エージェントは常駐させず、実行ごとに組み立てる（指示文・ツール・
/// スキルはその時点の材料で）。残るのはセッション履歴だけで、実行前に
/// 保存ファイルから読み込み、実行後に保存する。メモリ上にエージェントや
/// セッションを保持し続けないため、中止・エラー時は保存しないことで
/// 最後に保存できた状態が残る（無効化という操作は無い）。
/// 枠組み単位の直列化はこのクラスのロックが担い、実行区間
/// （読み込み→実行→保存）を <see cref="RunSerializedAsync{T}"/> で囲む。
///
/// セッションはこの枠組み＋長期ゴールの版に紐づけ、短期ゴールをまたいで
/// 文脈を維持する（同じゴールの再試行も、次のゴールも同じ履歴で続ける。
/// Issue #29）。保存ファイルは枠組みごとに分かれているため、別枠組みの
/// 文脈は混ざらない。破棄（ファイル削除）は枠組みアーカイブ時だけ。
/// </summary>
internal sealed class WorkerSession : IWorkerSessionLifecycle
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;
    private readonly WorkerAgentFactory _agentFactory;
    private readonly string _sessionFilePath;
    private readonly SemaphoreSlim _lock = new(1, 1);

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
    /// 中止・エラーで履歴を保存しなかった場合も、次回に全文を配るため呼ぶ。
    /// </summary>
    internal void ForgetKnowledgeDistribution() =>
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);

    /// <summary>
    /// 実行区間（読み込み→実行→保存）を枠組み単位で直列化する。
    /// 破棄も同じロックで待つため、実行中を横から消せない。
    /// </summary>
    internal async Task<T> RunSerializedAsync<T>(
        Func<Task<T>> action, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 1回の実行分として組み立てたエージェントと、読み込んだセッション履歴。
    /// 実行が終われば捨てる（保持し続けない）。GoalVersion は読み込み時点の
    /// 長期ゴールの版で、保存時の紐づけに使う。
    /// </summary>
    internal sealed record PreparedSession(
        AIAgent Agent,
        AgentSession Session,
        WorkerSessionKind Kind,
        StepRecorder Recorder,
        IReadOnlyList<string> ToolNotes,
        int GoalVersion);

    /// <summary>
    /// セッションを破棄する（保存ファイルの削除）。文脈は短期ゴールを
    /// またいで維持されるため、ゴール完了や確認応答では呼ばれず、枠組みの
    /// アーカイブ時にレジストリ経由で呼ばれる（Issue #29）。
    /// 実行中ならロックで待ち、終わってから破棄する。
    /// </summary>
    public async Task DiscardAsync(CancellationToken cancellationToken = default)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            ForgetKnowledgeDistribution();
            WorkerSessionFiles.Delete(
                _runtime.Settings, FrameworkId,
                _runtime.Observer.OnDiagnosticLog);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// 実行ごとにエージェントを組み立て、保存ファイルからセッション履歴を
    /// 読み込んで、その種別（新規／同一ゴール継続／次ゴール）と一緒に返す
    /// （Issue #29）。復元できない場合は新規セッションを作る。スキル・版の
    /// 変更は、毎回その時点の材料で組み立てるため作り直し判定は要らない。
    /// 版が上がった場合は、同じ短期ゴールでも次ゴール扱いにする
    /// （目的・指示が変わっているため。従来の版上げ時の扱いと同じ）。
    /// </summary>
    internal async Task<PreparedSession> LoadAsync(
        ShortTermGoal goal, CancellationToken cancellationToken)
    {
        var recorder = new StepRecorder();
        // 記録のたびにライブ更新イベントへ中継する（画面がサイクル完了を待たずに追えるように）
        recorder.StepRecorded = _runtime.Observer.OnStepRecorded;
        var (agent, toolNotes) = await _agentFactory.CreateAsync(goal, recorder, cancellationToken);
        var goalVersion = _framework.Goal.Version;
        var restored = await TryRestoreAsync(agent, goal, cancellationToken);
        if (restored is null)
        {
            var session = await agent.CreateSessionAsync(cancellationToken);
            // 新規文脈には共有ナレッジを全文配り直す
            _runtime.ForgetKnowledgeDistribution(KnowledgeKey);
            return new PreparedSession(
                agent, session, WorkerSessionKind.New, recorder, toolNotes, goalVersion);
        }
        var kind = restored.Value.LastGoalId == goal.Id
                   && (restored.Value.SavedGoalVersion is null
                       || restored.Value.SavedGoalVersion == goalVersion)
            ? WorkerSessionKind.SameGoal
            : WorkerSessionKind.NextGoal;
        return new PreparedSession(
            agent, restored.Value.Session, kind, recorder, toolNotes, goalVersion);
    }

    /// <summary>
    /// 保存ファイルからワーカーセッションを復元し、セッション内で最後に実行した
    /// 短期ゴールの Id と保存時のゴール版と一緒に返す。ファイルが無い、紐づけ
    /// （枠組み＋長期ゴールの版）が違う、壊れている場合は null を返し、
    /// 呼び出し側が新規セッションで続行する（落とさない）。
    /// 旧形式（短期ゴール Id 紐づけ、goalVersion 無し）は、枠組みが一致し、かつ
    /// 保存された短期ゴールが現在のゴールと一致する場合だけ引き継ぐ（版を確認
    /// できないため、別ゴールの旧文脈は引き継がない。Issue #29）。
    /// </summary>
    private async Task<(AgentSession Session, string? LastGoalId, int? SavedGoalVersion)?>
        TryRestoreAsync(
            AIAgent agent, ShortTermGoal goal, CancellationToken cancellationToken)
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
                int? savedGoalVersion = null;
                if (wrapper?["goalVersion"] is JsonNode versionNode)
                {
                    savedGoalVersion = versionNode.GetValue<int>();
                    if (savedGoalVersion > _framework.Goal.Version)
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
                var session = await agent.DeserializeSessionAsync(
                    sessionJson, null, cancellationToken);
                return (session, savedGoalId, savedGoalVersion);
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
    /// 実行後のセッション履歴をシリアライズしてファイルへ保存する（枠組み＋
    /// 長期ゴールの版への紐づけ付き。goalId は今回実行した短期ゴールの記録）。
    /// 保存に失敗しても処理は止めず、診断として通知する（次回は最後に保存
    /// できた状態から再開する）。
    /// </summary>
    internal async Task SaveAsync(
        PreparedSession prepared, ShortTermGoal goal,
        CancellationToken cancellationToken)
    {
        try
        {
            var sessionJson = await prepared.Agent.SerializeSessionAsync(
                prepared.Session, null, cancellationToken);
            var wrapper = new JsonObject
            {
                ["frameworkId"] = FrameworkId,
                ["goalVersion"] = prepared.GoalVersion,
                ["goalId"] = goal.Id,
                ["skillName"] = goal.SkillName,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            await AgentSessionFileStore.WriteWrapperAsync(
                _sessionFilePath, wrapper, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.Observer.OnDiagnosticLog(
                $"ワーカーセッションの保存に失敗しました（次回は最後に保存できた状態から再開します）: {ex.Message}");
        }
    }
}
