using System.Text.Json;
using System.Text.Json.Nodes;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>ワーカー（短期ゴールの実行）の MAF 実装。</summary>
internal sealed class WorkerRunner : IWorkerRunner
{
    private readonly MafAgentRuntime _runtime;

    internal WorkerRunner(MafAgentRuntime runtime) => _runtime = runtime;

    // ワーカーの継続セッション（Issue #29）。枠組み＋長期ゴールの版に紐づけ、
    // 短期ゴールをまたいで文脈を維持する（同じゴールの再試行も、次のゴールも
    // 同じセッションで続ける）。保存ファイルは枠組みごとに分け、切り替えで
    // 別枠組みの文脈が混ざらないようにする。作り直すのは長期ゴールの版上げ
    // （紐づけ不一致）・枠組みアーカイブ・実行中止（メモリのみ無効化）のとき。
    // エージェント（指示＋ツール）はスキル構成ごとに作り、スキルが変わる場合は
    // 履歴を保持したまま作り直す。StepRecorder は試行ごとにリセットして使う
    // （ツールはレコーダへの参照を保持するため、エージェント再作成でも同じ
    // レコーダを渡す）。
    private readonly SemaphoreSlim _workerLock = new(1, 1);
    private AIAgent? _workerAgent;
    private AgentSession? _workerSession;
    private string? _workerFrameworkId;
    private int _workerGoalVersion;
    // セッション内で最後に実行した短期ゴールの Id（同一ゴールの再試行か、
    // 次のゴールへの移行かをプロンプトの形で区別するために保持する）
    private string? _workerGoalId;
    // 現在のエージェント構成のスキル名（スキル変更の検知用）
    private string? _workerSkillName;
    private StepRecorder? _workerRecorder;
    private IReadOnlyList<string> _workerToolNotes = Array.Empty<string>();

    /// <summary>
    /// ワーカーの継続セッションに対応する配布キー（枠組み＋長期ゴールの版）。
    /// 文脈は短期ゴールをまたいで維持されるため、ゴール単位では分けない
    /// （変更の無いナレッジをゴールごとに全文配り直さない。Issue #29）。
    /// </summary>
    private static string WorkerKnowledgeKey(GoalFramework framework) =>
        $"worker:{framework.Id}:{framework.Goal.Version}";

    private SkillMetadata? FindSkill(string? skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }
        return SkillLoader.Scan(_runtime.Settings.ResolvedSkillsRoot)
            .FirstOrDefault(s => s.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 短期ゴールを実行する。ワーカーの継続セッションは枠組み＋長期ゴールの版に
    /// 紐づき、同じゴールの再実行でも次の短期ゴールでも前回までの作業文脈を
    /// 引き継いで再開する（Issue #29）。feasibilityDirective はゴールの実現可能性の
    /// 申告への判断（却下理由・修正後のゴールなど）を添える指示で、プロンプトへ
    /// そのまま載せる（Issue #27、#30 で再定義）。
    /// 継続セッションが実行時エラーで使えない場合は、その回だけ従来の単発
    /// セッション（ExecuteOneShotAsync）へフォールバックして止めない。
    /// </summary>
    public async Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin("ワーカー", "実行");
        await _workerLock.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteWithWorkerSessionAsync(
                framework, goal, feasibilityDirective, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidateWorkerSession();
            _runtime.RaiseDiagnosticLog(
                $"ワーカーの継続セッションでエラーのため、この回は単発セッションで実行します: {ex.Message}");
            return await ExecuteOneShotAsync(
                framework, goal, feasibilityDirective, cancellationToken);
        }
        finally
        {
            _workerLock.Release();
        }
    }

    /// <summary>ワーカーセッションの用意結果（プロンプトの形の区別用）。</summary>
    private enum WorkerSessionKind
    {
        /// <summary>新規セッション（初回ターンのフルプロンプト）。</summary>
        New,
        /// <summary>同じ短期ゴールの継続（やり直し・申告への判断後）。</summary>
        SameGoal,
        /// <summary>前ゴールまでの文脈を引き継いだ次の短期ゴール（Issue #29）。</summary>
        NextGoal,
    }

    /// <summary>
    /// ワーカーの継続セッションで実行する。セッションが新規なら初回
    /// ターンのフルプロンプト、同じゴールの継続ならやり直しや申告への判断を伝える
    /// 継続メッセージ、次のゴールなら文脈引き継ぎを前提に新しいゴールを提示する
    /// メッセージで再開する。実行後はセッションを保存する。セッションログの
    /// 種別は execute（初回）／execute-continue（同一ゴール継続）／
    /// execute-next-goal（次ゴール）とし、単発セッションと区別できるようにする。
    /// </summary>
    private async Task<ExecutionResult> ExecuteWithWorkerSessionAsync(
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        var kind = await EnsureWorkerSessionAsync(framework, goal, cancellationToken);
        var recorder = _workerRecorder!;
        recorder.BeginNewAttempt();
        using var log = SessionLog.Begin(
            _runtime.Settings.LogDirectory,
            kind switch
            {
                WorkerSessionKind.New => "execute",
                WorkerSessionKind.SameGoal => "execute-continue",
                _ => "execute-next-goal",
            },
            "Executor", _runtime.Settings.ResolvedModelName);
        log.CompactionMarker = WorkerPrompts.WorkerCompactionMarker;
        var knowledgeSection = _runtime.KnowledgeSectionFor(
            KnowledgeRole.Worker, WorkerKnowledgeKey(framework));
        var prompt = kind switch
        {
            WorkerSessionKind.New => BuildWorkerFullPrompt(
                framework, goal, _workerToolNotes, knowledgeSection, feasibilityDirective),
            WorkerSessionKind.SameGoal => BuildWorkerContinuationPrompt(
                goal, knowledgeSection, feasibilityDirective),
            _ => BuildWorkerNextGoalPrompt(
                framework, goal, _workerToolNotes, knowledgeSection, feasibilityDirective),
        };
        MafAgentRuntime.DeclarePromptChars(prompt);
        AgentResponse response;
        try
        {
            response = await _workerAgent!.RunAsync(
                prompt, _workerSession!, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // 中断されたターンは履歴が中途半端になりうるため、メモリ上のセッションを
            // 破棄して、次回は最後に保存できた状態から復元し直す（ファイルは残す）
            InvalidateWorkerSession();
            throw;
        }
        finally
        {
            _runtime.EmitTimings(log);
        }
        // 圧縮の要約呼び出しも含めたスコープ合計で確定する
        var usage = MafAgentRuntime.ResolveUsage(response.Usage, log, includeScopeTotal: true);
        _runtime.RaiseApiCallCompleted(usage);
        if (log.CompactionDetected)
        {
            _runtime.ForgetKnowledgeDistribution("worker:");
            _runtime.RaiseCompactionDetected(CompactionRole.Worker, log);
        }
        await SaveWorkerSessionAsync(cancellationToken);
        var steps = recorder.Steps.ToList();
        if (log.CompactionDetected)
        {
            // 圧縮は呼び出しの冒頭で起きるため、ステップ列の先頭にマーカーを置く
            steps.Insert(0, CompactionMarker.CreateStep(
                log.CompactionSummaryUsage?.InputTokens, log.PostCompactionInputTokens));
        }
        return ParseExecutionResult(AgentResponseText.ExtractFinalText(response), usage, steps);
    }

    /// <summary>
    /// 枠組み＋長期ゴールの版に紐づくワーカーセッションを用意し、その種別
    /// （新規／同一ゴール継続／次ゴール）を返す（Issue #29）。メモリ上に紐づけの
    /// 合うセッションがあればそれを使い、無ければエージェントを作って保存
    /// ファイルから復元し、復元できない場合は新規セッションを作る。
    /// スキル（ツール構成）が前回と変わる場合は、履歴を保持したままエージェント
    /// （指示＋ツール）だけを作り直す。
    /// </summary>
    private async Task<WorkerSessionKind> EnsureWorkerSessionAsync(
        GoalFramework framework, ShortTermGoal goal, CancellationToken cancellationToken)
    {
        if (_workerSession is not null && _workerAgent is not null
            && _workerFrameworkId == framework.Id)
        {
            // 再開・版上げ（Issue #35）でも同じ枠組みの文脈を引き継ぐ。
            // 版が変わった場合は指示を更新するため履歴保持で作り直す
            var versionChanged = _workerGoalVersion != framework.Goal.Version;
            _workerGoalVersion = framework.Goal.Version;
            var kind = _workerGoalId == goal.Id && !versionChanged
                ? WorkerSessionKind.SameGoal
                : WorkerSessionKind.NextGoal;
            if ((versionChanged
                 || !string.Equals(_workerSkillName, goal.SkillName, StringComparison.Ordinal))
                && !await RebuildWorkerAgentKeepingHistoryAsync(framework, goal, cancellationToken))
            {
                // 履歴の引き継ぎに失敗した場合は新規セッションで続行する
                kind = WorkerSessionKind.New;
            }
            _workerGoalId = goal.Id;
            return kind;
        }
        // 枠組み／長期ゴールの版が変わった／初回: エージェントを作り、保存
        // ファイルから復元を試みる（枠組み単位のファイルのため、切り替え先の
        // 文脈はその枠組みの保存分から再開し、別枠組みの文脈は混ざらない）
        var recorder = new StepRecorder();
        // 記録のたびにライブ更新イベントへ中継する（画面がサイクル完了を待たずに追えるように）
        recorder.StepRecorded = _runtime.RaiseStepRecorded;
        var (agent, toolNotes) = await CreateWorkerAgentAsync(framework, goal, recorder, cancellationToken);
        _workerAgent = agent;
        _workerRecorder = recorder;
        _workerToolNotes = toolNotes;
        _workerFrameworkId = framework.Id;
        _workerGoalVersion = framework.Goal.Version;
        _workerSkillName = goal.SkillName;
        var restored = await TryRestoreWorkerSessionAsync(framework, goal, cancellationToken);
        if (restored is null)
        {
            _workerSession = await agent.CreateSessionAsync(cancellationToken);
            _workerGoalId = goal.Id;
            // 新規文脈には共有ナレッジを全文配り直す
            _runtime.ForgetKnowledgeDistribution(WorkerKnowledgeKey(framework));
            return WorkerSessionKind.New;
        }
        _workerSession = restored.Value.Session;
        var restoredKind = restored.Value.LastGoalId == goal.Id
            ? WorkerSessionKind.SameGoal
            : WorkerSessionKind.NextGoal;
        _workerGoalId = goal.Id;
        return restoredKind;
    }

    /// <summary>
    /// スキル（ツール構成）の変更に合わせて、履歴を保持したままワーカーの
    /// エージェント（指示＋ツール）を作り直す（Issue #29）。セッションは
    /// シリアライズ→新エージェントでデシリアライズして引き継ぐ（再起動時の
    /// 復元と同じ経路）。失敗した場合は新規セッションに切り替えて false を返す。
    /// </summary>
    private async Task<bool> RebuildWorkerAgentKeepingHistoryAsync(
        GoalFramework framework, ShortTermGoal goal, CancellationToken cancellationToken)
    {
        try
        {
            var sessionJson = await _workerAgent!.SerializeSessionAsync(
                _workerSession!, null, cancellationToken);
            var (agent, toolNotes) = await CreateWorkerAgentAsync(
                framework, goal, _workerRecorder!, cancellationToken);
            var session = await agent.DeserializeSessionAsync(
                sessionJson, null, cancellationToken);
            _workerAgent = agent;
            _workerSession = session;
            _workerToolNotes = toolNotes;
            _workerSkillName = goal.SkillName;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.RaiseDiagnosticLog(
                $"スキル変更時にワーカー文脈を引き継げなかったため、新規セッションで続行します: {ex.Message}");
            var recorder = new StepRecorder();
            recorder.StepRecorded = _runtime.RaiseStepRecorded;
            var (agent, toolNotes) = await CreateWorkerAgentAsync(
                framework, goal, recorder, cancellationToken);
            _workerAgent = agent;
            _workerRecorder = recorder;
            _workerToolNotes = toolNotes;
            _workerSkillName = goal.SkillName;
            _workerSession = await agent.CreateSessionAsync(cancellationToken);
            _runtime.ForgetKnowledgeDistribution("worker:");
            return false;
        }
    }

    /// <summary>
    /// ワーカー用エージェントを作る。store=false 構成＋CompactionProvider
    /// （要約圧縮）付き。指示とツールは単発実行（ExecuteOneShotAsync）と共通の
    /// 組み立て（BuildWorkerAgentPartsAsync）を使う。
    /// </summary>
    private async Task<(AIAgent Agent, IReadOnlyList<string> ToolNotes)> CreateWorkerAgentAsync(
        GoalFramework framework, ShortTermGoal goal, StepRecorder stepRecorder,
        CancellationToken cancellationToken)
    {
        var (instructions, tools, toolNotes) = await BuildWorkerAgentPartsAsync(
            framework, goal, stepRecorder, cancellationToken);
        var chatClient = _runtime.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = "Executor",
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools,
                RawRepresentationFactory = MafAgentRuntime.CreateReasoningFactory(
                    _runtime.Settings.ResolvedReasoningEffortWorker),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = new AIContextProvider[]
            {
                _runtime.CreateCompactionProvider(chatClient, WorkerPrompts.WorkerSummarizationPrompt),
            },
        };
        return (chatClient.AsAIAgent(options), toolNotes);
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
    private async Task<(AgentSession Session, string? LastGoalId)?> TryRestoreWorkerSessionAsync(
        GoalFramework framework, ShortTermGoal goal, CancellationToken cancellationToken)
    {
        // 枠組み単位のファイルを優先し、無ければ旧形式の単一ファイルを見る
        // （単一ゴール時代のセッションを、移行先の枠組みへ引き継ぐため）
        foreach (var path in new[]
                 {
                     _runtime.Settings.WorkerSessionFilePathFor(framework.Id),
                     _runtime.Settings.WorkerSessionFilePath,
                 })
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }
                var text = await File.ReadAllTextAsync(path, cancellationToken);
                var wrapper = JsonNode.Parse(text) as JsonObject;
                var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
                var savedGoalId = wrapper?["goalId"]?.GetValue<string>();
                var frameworkMatches = savedFrameworkId is null
                                       || savedFrameworkId == framework.Id;
                if (!frameworkMatches)
                {
                    // 別の枠組みの文脈は引き継がない
                    continue;
                }
                if (wrapper?["goalVersion"] is JsonNode versionNode)
                {
                    if (versionNode.GetValue<int>() > framework.Goal.Version)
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
                if (wrapper?["session"] is not JsonNode sessionNode)
                {
                    continue;
                }
                var sessionJson = JsonDocument.Parse(sessionNode.ToJsonString()).RootElement;
                var session = await _workerAgent!.DeserializeSessionAsync(
                    sessionJson, null, cancellationToken);
                return (session, savedGoalId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _runtime.RaiseDiagnosticLog(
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
    /// </summary>
    private async Task SaveWorkerSessionAsync(CancellationToken cancellationToken)
    {
        if (_workerAgent is null || _workerSession is null)
        {
            return;
        }
        try
        {
            var sessionJson = await _workerAgent.SerializeSessionAsync(
                _workerSession, null, cancellationToken);
            var path = _runtime.Settings.WorkerSessionFilePathFor(_workerFrameworkId ?? string.Empty);
            var wrapper = new JsonObject
            {
                ["frameworkId"] = _workerFrameworkId ?? string.Empty,
                ["goalVersion"] = _workerGoalVersion,
                ["goalId"] = _workerGoalId ?? string.Empty,
                ["skillName"] = _workerSkillName,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllTextAsync(
                path,
                wrapper.ToJsonString(JsonFormatting.ReadableOptions), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.RaiseDiagnosticLog(
                $"ワーカーセッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションをメモリ上だけ無効化する。保存ファイルは最後に成功した
    /// 状態のまま残るため、次回はそこから復元して再開できる。
    /// </summary>
    private void InvalidateWorkerSession()
    {
        _runtime.ForgetKnowledgeDistribution("worker:");
        _workerAgent = null;
        _workerSession = null;
        _workerFrameworkId = null;
        _workerGoalVersion = 0;
        _workerGoalId = null;
        _workerSkillName = null;
        _workerRecorder = null;
        _workerToolNotes = Array.Empty<string>();
    }

    /// <summary>
    /// 実行の中止時に、その枠組みのワーカーセッションをメモリ上だけ無効化する
    /// （Issue #29）。保存ファイルは消さず、次回は最後に保存できた状態から
    /// 復元する。別の枠組みのセッションは触らない。
    /// </summary>
    public async Task InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default)
    {
        await _workerLock.WaitAsync(cancellationToken);
        try
        {
            if (_workerFrameworkId == frameworkId)
            {
                InvalidateWorkerSession();
            }
        }
        finally
        {
            _workerLock.Release();
        }
    }

    /// <summary>
    /// ワーカーセッションを破棄する（メモリと保存ファイルの両方）。goalId が
    /// null の場合は枠組みのセッション全体を破棄する（アーカイブ時）。
    /// goalId 指定時は、そのゴールを最後に実行したセッションだけを破棄し、
    /// 別のゴールの文脈は触らない。文脈は短期ゴールをまたいで維持されるため、
    /// ゴール完了や確認応答では呼ばれない（Issue #29）。
    /// 別枠組みの実行でロックが塞がっている場合は、その実行を待たずに
    /// ファイル削除だけ行う（アーカイブ対象の枠組みは実行中ではないため）。
    /// </summary>
    public async Task DiscardWorkerSessionAsync(
        string frameworkId, string? goalId, CancellationToken cancellationToken = default)
    {
        if (!await _workerLock.WaitAsync(0, cancellationToken))
        {
            if (_workerFrameworkId != frameworkId)
            {
                DeleteWorkerSessionFileIfOwned(frameworkId, goalId, ownedInMemory: false);
                return;
            }
            await _workerLock.WaitAsync(cancellationToken);
        }
        try
        {
            var ownedInMemory = _workerFrameworkId == frameworkId
                                && (goalId is null || _workerGoalId == goalId);
            if (ownedInMemory)
            {
                InvalidateWorkerSession();
            }
            DeleteWorkerSessionFileIfOwned(frameworkId, goalId, ownedInMemory);
        }
        finally
        {
            _workerLock.Release();
        }
    }

    /// <summary>
    /// 保存ファイルがその枠組み（goalId 指定時はそのゴール）のものなら削除する。
    /// メモリ上の紐づけが一致していた場合はファイルも同じものとして消す。
    /// 読み取り・削除の失敗は診断に留め、処理は止めない。
    /// </summary>
    private void DeleteWorkerSessionFileIfOwned(
        string frameworkId, string? goalId, bool ownedInMemory)
    {
        // 枠組み単位のファイルと、旧形式の単一ファイル（移行前）の両方を見る。
        // 別枠組みのファイルは触らない。
        foreach (var path in new[]
                 {
                     _runtime.Settings.WorkerSessionFilePathFor(frameworkId),
                     _runtime.Settings.WorkerSessionFilePath,
                 })
        {
            try
            {
                if (!File.Exists(path))
                {
                    continue;
                }
                if (!ownedInMemory || path == _runtime.Settings.WorkerSessionFilePath)
                {
                    var wrapper = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                    var savedFrameworkId = wrapper?["frameworkId"]?.GetValue<string>();
                    var frameworkMatches = savedFrameworkId is null
                                           || savedFrameworkId == frameworkId;
                    if (!frameworkMatches
                        || goalId is not null
                        && wrapper?["goalId"]?.GetValue<string>() != goalId)
                    {
                        // 別の枠組み／ゴールのセッションファイルは消さない
                        continue;
                    }
                }
                File.Delete(path);
            }
            catch (Exception ex)
            {
                _runtime.RaiseDiagnosticLog($"ワーカーセッションの破棄に失敗しました: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// ワーカーの初回ターン用フルプロンプト。ゴールの内容・ツールの注意書きを
    /// すべて含む（継続ターンでは履歴側に残っているため送らない）。
    /// 完了の判断はワーカーの自己確認で行い、検証者は方向確認だけを行う
    /// （Issue #30）ため、合否の物差しとしての検証基準は提示しない。
    /// </summary>
    private string BuildWorkerFullPrompt(
        GoalFramework framework, ShortTermGoal goal, IReadOnlyList<string> toolNotes,
        string knowledgeSection, string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge($"""
            次の短期ゴールを実行してください。成果物は目的に沿う形にし、非ゴールに
            踏み込まないでください。作業が終わったら、完了前に自分の作業を目的と
            狙いに照らして自己確認し、品質の確認と修正も作業の中で済ませてください
            （後段の検証者は方向の逸脱だけを確認し、品質の合否は判定しません）。
            {(string.IsNullOrWhiteSpace(feasibilityDirective) ? string.Empty : $"""
            - ゴールの実現可能性に関する指示（プランナーの判断）:
            {feasibilityDirective}
            """)}
            - 長期ゴール: 『{framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 使うスキル: {goal.SkillName ?? "（指定なし）"}
            - 予算ステップ数: {goal.BudgetSteps}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            """, knowledgeSection);

    /// <summary>
    /// ワーカーの同一ゴール継続ターン用メッセージ。前回の作業内容・読み込んだ
    /// ファイル・成果物はセッションの文脈に残っている前提で、やり直しや
    /// 実現可能性の判断だけを伝える。読み直しや再抽出を繰り返させないことも
    /// 明記する。実現可能性の判断後は、履歴内の旧ゴール・旧スキルと矛盾しないよう
    /// 現在のゴールとスキルを明示する（Issue #29）。
    /// </summary>
    private static string BuildWorkerContinuationPrompt(
        ShortTermGoal goal, string knowledgeSection,
        string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge(!string.IsNullOrWhiteSpace(feasibilityDirective)
            ? $"""
                ゴールの実現可能性に関する指示（プランナーの判断）:
                {feasibilityDirective}
                現在の短期ゴールは次のとおりです（履歴内の旧いゴールの記述よりこちらを優先してください）:
                - 件名: {goal.Title}
                - 狙い: {goal.Rationale}
                - 期待する成果物: {goal.ExpectedArtifact}
                - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}
                前回の作業内容・読み込んだファイル・作成した成果物は、このセッションの
                文脈に残っています。読み直しや再抽出は繰り返さず、上記の判断に従って
                作業を進めてください。作業が終わったら、完了前に自分の作業を目的と
                狙いに照らして自己確認し、結果を所定のJSON形式で返してください。
                """
            : """
                上司役の応答により、この短期ゴールを再実行します。
                前回の作業内容・読み込んだファイル・作成した成果物は、このセッションの
                文脈に残っています。最初からやり直したり、同じファイルの読み直しや
                再抽出を繰り返したりせず、現状を確認したうえで必要な作業だけを行って
                ください。作業が終わったら、完了前に自分の作業を目的と狙いに照らして
                自己確認し、結果を所定のJSON形式で返してください。
                """, knowledgeSection);

    /// <summary>
    /// 前ゴールまでの文脈を引き継いだ次の短期ゴールの初回メッセージ（Issue #29）。
    /// 棚卸しや現状把握をやり直させず、変化した分だけ確認させる。新しいゴールの
    /// 内容・現在のスキル（履歴内の旧スキル記述と矛盾しないよう明示）を提示する。
    /// </summary>
    private string BuildWorkerNextGoalPrompt(
        GoalFramework framework, ShortTermGoal goal, IReadOnlyList<string> toolNotes,
        string knowledgeSection, string? feasibilityDirective = null) =>
        MafAgentRuntime.WithKnowledge($"""
            前の短期ゴールまでの作業文脈（読み込んだファイル、棚卸し結果、作成した
            成果物の状態）は、このセッションに引き継がれています。現状把握や棚卸しを
            最初からやり直したり、同じファイルの読み直し・再抽出を繰り返したりせず、
            変化した分だけ確認して、次の短期ゴールを実行してください。成果物は目的に
            沿う形にし、非ゴールに踏み込まないでください。作業が終わったら、完了前に
            自分の作業を目的と狙いに照らして自己確認し、品質の確認と修正も作業の中で
            済ませてください。
            {(string.IsNullOrWhiteSpace(feasibilityDirective) ? string.Empty : $"""
            - ゴールの実現可能性に関する指示（プランナーの判断）:
            {feasibilityDirective}
            """)}
            - 長期ゴール: 『{framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}（履歴内の旧いスキルの記述よりこちらを優先してください）
            - 予算ステップ数: {goal.BudgetSteps}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            作業が終わったら、結果を所定のJSON形式で返してください。
            """, knowledgeSection);

    /// <summary>実行応答（JSON）を ExecutionResult へ変換する。解釈できない場合は失敗として返す。</summary>
    private static ExecutionResult ParseExecutionResult(
        string text, TokenUsage usage, IReadOnlyList<AttemptStep> steps)
    {
        var dto = MafJson.Parse<ExecutionDto>(text);
        if (dto is null)
        {
            // パース不能な実行結果は「失敗」として返し、確認待ちへ倒す
            return new ExecutionResult(
                Succeeded: false,
                Summary: $"実行結果の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}",
                Evidence: Array.Empty<string>(),
                Usage: usage,
                Steps: steps);
        }
        var declarations = (dto.InfeasibleGoal ?? dto.InfeasibleCriteria)?
            .Where(d => !string.IsNullOrWhiteSpace(d.Target ?? d.Criterion))
            .Select(d => new CriteriaInfeasibilityDeclaration
            {
                Criterion = (d.Target ?? d.Criterion)!.Trim(),
                Reason = d.Reason?.Trim() ?? string.Empty,
            })
            .ToList();
        return new ExecutionResult(
            dto.Succeeded, dto.Summary, dto.Evidence, usage, steps,
            declarations is { Count: > 0 } ? declarations : null);
    }

    /// <summary>
    /// 従来の単発実行。継続セッションが使えない場合のフォールバックとして残す。
    /// 毎回新しいセッションで、フルプロンプトから実行する。
    /// </summary>
    private async Task<ExecutionResult> ExecuteOneShotAsync(
        GoalFramework framework, ShortTermGoal goal, string? feasibilityDirective,
        CancellationToken cancellationToken)
    {
        var stepRecorder = new StepRecorder();
        // 記録のたびにライブ更新イベントへ中継する（画面がサイクル完了を待たずに追えるように）
        stepRecorder.StepRecorded = _runtime.RaiseStepRecorded;
        var (instructions, tools, toolNotes) = await BuildWorkerAgentPartsAsync(
            framework, goal, stepRecorder, cancellationToken);
        var prompt = BuildWorkerFullPrompt(framework, goal, toolNotes,
            _runtime.KnowledgeSectionFor(KnowledgeRole.Worker, MafAgentRuntime.OneShotKnowledgeKey()),
            feasibilityDirective);
        var (text, usage) = await _runtime.RunOnceAsync(
            "execute", "Executor", instructions, prompt, cancellationToken,
            _runtime.Settings.ResolvedReasoningEffortWorker, tools);
        return ParseExecutionResult(text, usage, stepRecorder.Steps);
    }

    /// <summary>
    /// ワーカーの指示とツール一式を組み立てる（単発実行と継続セッションで共通）。
    /// 構成はゴールから決定的に決まる（スキル名はゴールに付き、ツール台帳は
    /// 起動時に確定）ため、継続セッションではゴールごとに1回だけ組み立てる。
    /// </summary>
    private async Task<(string Instructions, IList<AITool>? Tools, IReadOnlyList<string> ToolNotes)>
        BuildWorkerAgentPartsAsync(
            GoalFramework framework, ShortTermGoal goal, StepRecorder stepRecorder,
            CancellationToken cancellationToken)
    {
        var workRoot = _runtime.Settings.ResolvedWorkRoot;
        var instructions = WorkerPrompts.ExecuteInstructions;
        IList<AITool>? tools = null;
        var toolNotes = new List<string>();

        // ファイル基本ツールは常備装備として、スキル有無にかかわらず常に渡す。
        // CLI ツールはスキルが宣言したものだけを渡す（検証NGは渡さず注意書きを残す）。
        // ツール呼び出しは StepRecorder でトレースし、実行結果に載せて試行記録へ残す。
        var skill = FindSkill(goal.SkillName);
        var fileTools = FrameworkWorkspace.CreateScopedFileTools(
            _runtime.Settings.ResolvedWorkFolders, workRoot,
            _runtime.Settings.ResolvedFrameworksRoot, framework);
        var includedCliToolIds = new List<string>();
        var built = ExecuteToolBuilder.Build(
            skill?.Tools ?? Array.Empty<string>(), fileTools, _runtime.ToolSetup, toolNotes,
            includedCliToolIds, stepRecorder);
        // 共有ナレッジの書き込みツールは常備装備として渡す（気付いた環境の事実や
        // 一般化できる教訓を残すため。ステップトレースにも記録される）
        var toolList = built.ToList();
        toolList.AddRange(KnowledgeToolBuilder.Build(
            _runtime.Knowledge, KnowledgeRole.Worker, stepRecorder));
        // 枠組みメモの追記ツールも常備装備として渡す（記録目的の作業ログ・
        // 中間メモをファイル量産せず枠組みの状態へ残すため。Issue #44）
        toolList.AddRange(FrameworkNoteToolBuilder.Build(
            framework, "ワーカー", stepRecorder));
        tools = toolList;
        if (tools is not null)
        {
            var hasCliTools = toolList.OfType<AIFunction>()
                .Any(f => f.Name.StartsWith("tool_", StringComparison.Ordinal));
            instructions += hasCliTools
                ? """

                    このセッションでは提供されたツール（ファイル操作／登録済みCLIツール）を使って実際に作業してください。
                    ファイルツールの相対パスは主フォルダ基準で、専用の作業フォルダと対象フォルダは
                    絶対パスで指定します（読み取りのみのフォルダへは書き込めません）。CLIツールは主フォルダを
                    作業ディレクトリとして実行されるため、CLIへ渡す相対パスも主フォルダ基準で指定してください。
                    抽出結果などの中間成果物は専用の作業フォルダへ
                    ファイルに書き出し、文脈には要約と参照だけを残してください。成果物ファイルは目的で
                    「要る」のときだけ専用の作業フォルダへ書き出し、不要なときは結果を summary に含めてください。
                    作業が終わったら、最後に結果を所定のJSON形式で返してください。
                    """
                : """

                    このセッションでは提供されたファイル操作ツールを使って実際に作業してください。
                    ファイルツールの相対パスは主フォルダ基準で、専用の作業フォルダと対象フォルダは
                    絶対パスで指定します（読み取りのみのフォルダへは書き込めません）。成果物ファイルは目的で
                    「要る」のときだけ専用の作業フォルダへ書き出し、不要なときは結果を summary に含めてください。
                    文脈には要約と参照だけを残してください。作業が終わったら、最後に結果を所定のJSON形式で返してください。
                    """;
        }

        // スキルが指定されていれば、そのスキル本文（手順）を指示に含める（段階的開示の2段目）。
        if (skill is not null)
        {
            var body = await SkillLoader.LoadBodyOnlyAsync(skill, cancellationToken);
            TimingScope.AddInstructionPart("スキル本文", body.Length);
            instructions += $"""

                ## 適用スキル: {skill.Name}
                以下のスキル手順に従って作業してください。
                {body}
                """;
        }
        else if (!string.IsNullOrWhiteSpace(goal.SkillName))
        {
            toolNotes.Add($"指定スキル '{goal.SkillName}' が見つかりませんでした。ファイルツールのみで実行します。");
        }

        // ツール基準スキル: 実際に渡されたCLIツールについてだけ、そのツールの
        // 使い方（ツールスキル本文）を指示へ追加する（許可外・未配置の分は載らない）。
        foreach (var toolId in includedCliToolIds)
        {
            var toolSkillBody = await ToolSkillLoader.LoadBodyOnlyAsync(
                _runtime.Settings.ResolvedSkillsRoot, toolId, cancellationToken);
            if (toolSkillBody is not null)
            {
                TimingScope.AddInstructionPart("ツールスキル本文", toolSkillBody.Length);
                instructions += $"""

                    ## ツールスキル: {toolId}
                    {toolSkillBody}
                    """;
            }
        }

        return (instructions, tools, toolNotes);
    }

    private sealed class ExecutionDto
    {
        public bool Succeeded { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Evidence { get; set; } = new();
        /// <summary>ゴールの実現可能性の申告（Issue #27、#30 で再定義）。申告が無い通常の実行では null／空。</summary>
        public List<InfeasibleGoalDto>? InfeasibleGoal { get; set; }
        /// <summary>旧形式の申告フィールド（互換のため受ける）。</summary>
        public List<InfeasibleGoalDto>? InfeasibleCriteria { get; set; }
    }

    private sealed class InfeasibleGoalDto
    {
        public string? Target { get; set; }
        /// <summary>旧形式のフィールド名（互換のため受ける）。</summary>
        public string? Criterion { get; set; }
        public string? Reason { get; set; }
    }
}
