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

/// <summary>
/// プランナー（ロードマップ生成・短期ゴール提案・評価・報告受領・
/// 実現可能性判断）の MAF 実装。インスタンスは枠組みごとに作られ、
/// 生成時に frameworkId とセッション保存ファイルのパスが固定される
/// （Issue #53 続き）。共有基盤（クライアント、イベント、ナレッジ配布）は
/// MafAgentRuntime を全インスタンスで共有する。
/// </summary>
internal sealed class PlannerRunner : IPlannerRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly string _sessionFilePath;

    public string FrameworkId { get; }

    internal PlannerRunner(MafAgentRuntime runtime, string frameworkId)
    {
        _runtime = runtime;
        FrameworkId = frameworkId;
        _sessionFilePath = runtime.Settings.PlannerSessionFilePathFor(frameworkId);
    }

    /// <summary>別枠組みの仕事を渡されたら、文脈を混ぜる前に止める。</summary>
    private void EnsureFramework(GoalFramework framework)
    {
        if (framework.Id != FrameworkId)
        {
            throw new ArgumentException(
                $"枠組み {FrameworkId} のプランナーに別枠組み {framework.Id} の仕事が渡されました。",
                nameof(framework));
        }
    }

    // プランナーの継続セッション（Phase A）。エンジンの呼び出しは逐次だが、
    // 念のためセマフォで直列化する。セッションはこの枠組みのファイルで持ち、
    // 長期ゴールの版に紐づける。別枠組みの文脈は別インスタンスが持つため
    // 混ざらない。
    private readonly SemaphoreSlim _plannerLock = new(1, 1);
    private AIAgent? _plannerAgent;
    private AgentSession? _plannerSession;
    private int _plannerGoalVersion;

    // ===== プランナーの継続セッション（Phase A / Issue #11） =====

    /// <summary>
    /// プランナー用エージェントを作る。store=false 構成＋読み取り専用ツール
    /// （file_list / file_read）＋CompactionProvider（要約圧縮）付き。
    /// 指示は生成・提案・評価・報告受領を1つに統合した PlannerPrompts.PlannerInstructions を使う。
    /// </summary>
    private AIAgent CreatePlannerAgent(GoalFramework framework)
    {
        var chatClient = _runtime.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = "Planner",
            ChatOptions = new ChatOptions
            {
                Instructions = PlannerPrompts.PlannerInstructions,
                Tools = PlannerToolBuilder.Build(FrameworkWorkspace.CreateScopedFileTools(
                        _runtime.Settings.ResolvedWorkFolders, _runtime.Settings.ResolvedWorkRoot,
                        _runtime.Settings.ResolvedFrameworksRoot, framework))
                    .Concat(KnowledgeToolBuilder.Build(_runtime.Knowledge, KnowledgeRole.Planner))
                    .Concat(FrameworkNoteToolBuilder.Build(framework, "プランナー"))
                    .ToList(),
                RawRepresentationFactory = MafAgentRuntime.CreateReasoningFactory(
                    _runtime.Settings.ResolvedReasoningEffortPlanner),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = new AIContextProvider[]
            {
                _runtime.CreateCompactionProvider(chatClient, PlannerPrompts.PlannerSummarizationPrompt),
            },
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// この枠組みのプランナーセッションを用意する。メモリ上にあればそれを
    /// 使い、無ければこの枠組みの保存ファイルから復元し、復元できない
    /// 場合は新規セッションを作る。
    /// </summary>
    private async Task<AgentSession> EnsurePlannerSessionAsync(
        GoalFramework framework, CancellationToken cancellationToken)
    {
        var goalVersion = framework.Goal.Version;
        if (_plannerSession is not null && _plannerAgent is not null)
        {
            // 再開・版上げ（Issue #35）でも同じ枠組みの文脈を引き継ぐ
            _plannerGoalVersion = goalVersion;
            return _plannerSession;
        }
        // 初回／無効化後は、この枠組みの文脈を用意し直す
        _plannerAgent = CreatePlannerAgent(framework);
        _plannerGoalVersion = goalVersion;
        _plannerSession = await TryRestorePlannerSessionAsync(
                              framework.Goal.Id, goalVersion, cancellationToken)
                          ?? await _plannerAgent.CreateSessionAsync(cancellationToken);
        return _plannerSession;
    }

    /// <summary>
    /// 保存ファイルからプランナーセッションを復元する。ファイルが無い、紐づけが違う、
    /// 壊れている場合は null を返し、呼び出し側が新規セッションで続行する（落とさない）。
    /// </summary>
    private async Task<AgentSession?> TryRestorePlannerSessionAsync(
        string goalId, int goalVersion, CancellationToken cancellationToken)
    {
        // 枠組み単位のファイルを優先し、無ければ旧形式の単一ファイルを見る
        // （単一ゴール時代のセッションを、移行先の枠組みへ引き継ぐため。
        // 旧ファイルは goalId／goalVersion が一致する場合だけ引き継ぐ）
        foreach (var path in new[]
                 {
                     _sessionFilePath,
                     _runtime.Settings.PlannerSessionFilePath,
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
                var savedGoalVersion = wrapper?["goalVersion"]?.GetValue<int>() ?? -1;
                var frameworkMatches = savedFrameworkId is null || savedFrameworkId == FrameworkId;
                if (!frameworkMatches || savedGoalId != goalId || savedGoalVersion > goalVersion)
                {
                    // 別の枠組み／ゴールの文脈は引き継がない
                    continue;
                }
                if (wrapper?["session"] is not JsonNode sessionNode)
                {
                    continue;
                }
                var sessionJson = JsonDocument.Parse(sessionNode.ToJsonString()).RootElement;
                return await _plannerAgent!.DeserializeSessionAsync(
                    sessionJson, null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _runtime.RaiseDiagnosticLog(
                    $"プランナーセッションを復元できなかったため、新規セッションで続行します: {ex.Message}");
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// プランナーセッションをシリアライズしてファイルへ保存する（ゴールへの紐づけ付き）。
    /// 保存に失敗しても処理は止めず、診断として通知する（文脈はプロセス内では継続する）。
    /// </summary>
    private async Task SavePlannerSessionAsync(CancellationToken cancellationToken)
    {
        if (_plannerAgent is null || _plannerSession is null)
        {
            return;
        }
        try
        {
            var sessionJson = await _plannerAgent.SerializeSessionAsync(
                _plannerSession, null, cancellationToken);
            var path = _sessionFilePath;
            var wrapper = new JsonObject
            {
                ["frameworkId"] = FrameworkId,
                // 枠組み Id と長期ゴール Id は同じ値（移行時の紐づけ互換のため両方残す）
                ["goalId"] = FrameworkId,
                ["goalVersion"] = _plannerGoalVersion,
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
                $"プランナーセッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションを無効化する。保存ファイルは最後に成功した状態のまま残るため、
    /// 次回はそこから復元して再開できる。
    /// </summary>
    private void InvalidatePlannerSession()
    {
        _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);
        _plannerAgent = null;
        _plannerSession = null;
        _plannerGoalVersion = 0;
    }

    /// <summary>
    /// プランナーの継続セッションで1ターン実行し、応答テキストとトークン使用量を返す。
    /// 実行後はセッションを保存する。セッションログの種別は planner-＜操作種別＞ とし、
    /// 単発セッション（フォールバック）と区別できるようにする。
    /// </summary>
    private async Task<(string Text, TokenUsage Usage)> RunPlannerAsync(
        string operationKind, string prompt, GoalFramework framework, CancellationToken cancellationToken)
    {
        await _plannerLock.WaitAsync(cancellationToken);
        try
        {
            var session = await EnsurePlannerSessionAsync(framework, cancellationToken);
            using var log = SessionLog.Begin(
                _runtime.Settings.LogDirectory, $"planner-{operationKind}", "Planner",
                _runtime.Settings.ResolvedModelName);
            log.CompactionMarker = PlannerPrompts.PlannerCompactionMarker;
            MafAgentRuntime.DeclarePromptChars(prompt);
            AgentResponse response;
            try
            {
                response = await _plannerAgent!.RunAsync(
                    prompt, session, cancellationToken: cancellationToken);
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
                // 要約圧縮でナレッジ本文が失われうるため、次回は全文を配り直す
                _runtime.ForgetKnowledgeDistribution(KnowledgeKeyPrefix);
                _runtime.RaiseCompactionDetected(CompactionRole.Planner, log);
            }
            await SavePlannerSessionAsync(cancellationToken);
            return (AgentResponseText.ExtractFinalText(response), usage);
        }
        finally
        {
            _plannerLock.Release();
        }
    }

    /// <summary>プランナーの継続セッションに対応する配布キー（枠組み＋ゴールの版）。</summary>
    private string PlannerKnowledgeKey(GoalFramework framework) =>
        $"planner:{FrameworkId}:{framework.Goal.Version}";

    /// <summary>この枠組みの配布済み指紋だけを破棄する接頭辞。</summary>
    private string KnowledgeKeyPrefix => $"planner:{FrameworkId}:";

    /// <summary>スキル名からスキルを引く。見つからなければ null（メタデータのみ読む）。</summary>
    /// <summary>
    /// ワーカーに実際に渡る道具の一覧を、プランナー向けのテキストに組み立てる
    /// （Issue #27）。ファイル基本ツールは常時、CLIツールはスキルが宣言したものだけが
    /// 渡り、検証NG（未配置・エラー）のツールは渡らない。ゴールを立てる側が
    /// 「その道具で作れる証拠か」を判断できるよう、使用可否と理由まで含める。
    /// スキル未指定のゴールではファイル基本ツールのみになることも明示する。
    /// </summary>
    private string BuildWorkerToolCatalog(IReadOnlyList<SkillMetadata> skills)
    {
        var lines = new List<string>
        {
            "- ファイル基本ツール（スキル有無にかかわらず常時）: " +
            "file_list（ファイル一覧）／file_read（テキスト読み、行範囲指定可）／" +
            "file_write（テキスト書き出し）／file_replace_regex（正規表現置換）。" +
            "対象は共有領域（作業ルート、読み取りのみ）と枠組み専用フォルダ（読み書き）で、" +
            "バイナリ形式（Excel/PDF等）の中身は直接読めない",
            "- 枠組みメモツール（常時）: framework_note_append（記録を枠組みの状態へ直接残す。" +
            "作業ログ・中間メモはファイルではなくこちらへ書く）",
            "- スキルを指定しないゴール: ファイル基本ツールのみ（CLIツールは使えない）",
        };
        if (skills.Count == 0)
        {
            lines.Add("- 利用可能なスキル: （なし）");
            return string.Join("\n", lines);
        }
        foreach (var skill in skills)
        {
            var cliTools = skill.Tools
                .Where(id => !id.Equals(ExecuteToolBuilder.FileToolId, StringComparison.OrdinalIgnoreCase))
                .Select(DescribeCliToolAvailability)
                .ToList();
            lines.Add($"- スキル {skill.Name}: {skill.Description}" +
                      $"（使えるCLIツール: {(cliTools.Count == 0 ? "なし（ファイル基本ツールのみ）" : string.Join("、", cliTools))}）");
        }
        return string.Join("\n", lines);
    }

    /// <summary>CLIツール1件の説明と使用可否（検証結果つき）を1行にする。</summary>
    private string DescribeCliToolAvailability(string toolId)
    {
        if (_runtime.ToolSetup is null || !_runtime.ToolSetup.Registry.TryGet(toolId, out var def))
        {
            return $"{toolId}（台帳に未登録のため使用不可）";
        }
        // tools.json の説明には配置方法などの運用メモも含まれるため、
        // プランナーへは先頭部分だけを渡す（実現可能性の判断には用途が分かれば足りる）
        var description = string.IsNullOrWhiteSpace(def.Description)
            ? def.DisplayName
            : MafJson.Truncate(def.Description.ReplaceLineEndings(" "));
        if (_runtime.ToolSetup.IsUsable(toolId))
        {
            return $"{toolId}（{description}／使用可）";
        }
        var status = _runtime.ToolSetup.GetStatus(toolId);
        return $"{toolId}（{description}／検証NGのため使用不可: {status.Status}）";
    }

    public async Task<RoadmapCreationResult> CreateRoadmapAsync(
        GoalFramework framework, CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "ロードマップ生成");
        var goal = framework.Goal;
        var body = $"""
            次の長期ゴールを、達成までのロードマップに分解してください。
            - 長期ゴール: 『{goal.Title}』（v{goal.Version}）
            - 長期ゴールの説明: {goal.Description}
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            {MafPromptSections.FrameworkNotesSection(framework)}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            ステップと完了条件は目的に沿って定め、非ゴールに踏み込むステップは作らないでください。
            """;
        // プランナーの継続セッションで生成する。使えない場合は単発セッションへフォールバックする。
        string text;
        TokenUsage usage;
        RoadmapDto? dto = null;
        try
        {
            (text, usage) = await RunPlannerAsync(
                "roadmap",
                "【依頼種別: ロードマップ生成】\n" + MafAgentRuntime.WithKnowledge(body,
                    _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, PlannerKnowledgeKey(framework))),
                framework, cancellationToken);
            dto = MafJson.Parse<RoadmapDto>(text);
            if (dto is null)
            {
                _runtime.RaiseDiagnosticLog("プランナーのロードマップ生成応答を解釈できなかったため、この回は単発セッションで再試行します。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog($"プランナーの継続セッションでエラーのため、ロードマップ生成は単発セッションで実行します: {ex.Message}");
            dto = null;
            text = string.Empty;
            usage = TokenUsage.Zero;
        }
        if (dto is null)
        {
            (text, usage) = await _runtime.RunOnceAsync(
                "roadmap", "RoadmapPlanner", PlannerPrompts.RoadmapInstructions,
                MafAgentRuntime.WithKnowledge(body, _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, MafAgentRuntime.OneShotKnowledgeKey())),
                cancellationToken, _runtime.Settings.ResolvedReasoningEffortPlanner);
            dto = MafJson.Parse<RoadmapDto>(text)
                ?? throw new InvalidOperationException(
                    $"ロードマップの応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
        }
        var steps = dto.Steps
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .Take(10)
            .Select((s, index) => new RoadmapStep
            {
                Order = index + 1,
                Title = s.Title.Trim(),
                CompletionCriteria = s.CompletionCriteria
                    .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList(),
            })
            .ToList();
        if (steps.Count == 0)
        {
            throw new InvalidOperationException("ロードマップのステップが生成されませんでした。");
        }
        var roadmap = new Roadmap
        {
            GoalId = goal.Id,
            GoalVersion = goal.Version,
            Version = 1,
            Steps = steps,
        };
        var goalCriteria = dto.GoalCompletionCriteria
            .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
        return new RoadmapCreationResult(roadmap, goalCriteria, usage);
    }

    public async Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "ロードマップ評価");
        var roadmap = framework.Roadmap
            ?? throw new InvalidOperationException("ロードマップが無いため評価できません。");
        var goal = framework.Goal;
        var body = $"""
            ロードマップの進捗を評価してください。
            - 長期ゴール: 『{goal.Title}』（v{goal.Version}）
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            {MafPromptSections.FrameworkNotesSection(framework)}
            - 長期ゴールの完了条件:
            {(goal.CompletionCriteria.Count == 0 ? "（未設定）" : string.Join("\n", goal.CompletionCriteria.Select(c => $"  - {c}")))}
            - ロードマップ（ステップと現在の状態）:
            {string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"  - ステップ{s.Order} [id: {s.Id}] 状態: {s.Status}『{s.Title}』完了条件: {string.Join(" / ", s.CompletionCriteria)}"))}
            - 直近のサイクル報告（サイクル #{report.CycleNumber}）:
              - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
              - 結果: {report.Outcome}／方向確認: {DirectionText.Label(report.DirectionCheck)}
              - 完了内容: {report.CompletedSummary}
              - 方向確認メモ: {report.DirectionCheck?.Notes ?? "（なし）"}
              - 証拠（成果物の所在）:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"    - {e}")))}
            """;
        // プランナーの継続セッションで評価する。使えない場合は単発セッションへフォールバックする。
        string text;
        TokenUsage usage;
        RoadmapEvaluationDto? dto = null;
        try
        {
            (text, usage) = await RunPlannerAsync(
                "roadmap-eval",
                "【依頼種別: ロードマップ評価】\n" + MafAgentRuntime.WithKnowledge(body,
                    _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, PlannerKnowledgeKey(framework))),
                framework, cancellationToken);
            dto = MafJson.Parse<RoadmapEvaluationDto>(text);
            if (dto is null)
            {
                _runtime.RaiseDiagnosticLog("プランナーのロードマップ評価応答を解釈できなかったため、この回は単発セッションで再試行します。");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog($"プランナーの継続セッションでエラーのため、ロードマップ評価は単発セッションで実行します: {ex.Message}");
            dto = null;
            text = string.Empty;
            usage = TokenUsage.Zero;
        }
        if (dto is null)
        {
            (text, usage) = await _runtime.RunOnceAsync(
                "roadmap-eval", "RoadmapEvaluator", PlannerPrompts.RoadmapEvaluationInstructions,
                MafAgentRuntime.WithKnowledge(body, _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, MafAgentRuntime.OneShotKnowledgeKey())),
                cancellationToken, _runtime.Settings.ResolvedReasoningEffortPlanner);
            dto = MafJson.Parse<RoadmapEvaluationDto>(text)
                ?? throw new InvalidOperationException(
                    $"ロードマップ評価の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
        }
        var validStepIds = roadmap.Steps.Select(s => s.Id).ToHashSet();
        var evaluations = dto.Steps
            .Where(e => validStepIds.Contains(e.StepId)
                        && Enum.TryParse<RoadmapStepStatus>(e.Status, ignoreCase: true, out _))
            .Select(e => new RoadmapStepEvaluation(
                e.StepId,
                Enum.Parse<RoadmapStepStatus>(e.Status, ignoreCase: true),
                e.Rationale))
            .ToList();
        return new RoadmapEvaluationResult(
            evaluations, dto.GoalAchieved, dto.Notes, usage,
            string.IsNullOrWhiteSpace(dto.RevisionNote) ? null : dto.RevisionNote,
            string.IsNullOrWhiteSpace(dto.Handover) ? null : dto.Handover.Trim());
    }

    public async Task<ProposalsResult> ProposeShortTermGoalsAsync(
        GoalFramework framework, CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "提案");
        var backlog = framework.Backlog
            .Where(i => i.Status == BacklogItemStatus.Pending)
            .OrderBy(i => i.Priority)
            .Select(i => $"- {i.Title}")
            .ToList();
        var skills = SkillLoader.Scan(_runtime.Settings.ResolvedSkillsRoot);
        // ゴールの実現可能性（Issue #27、#30 で再定義）: ゴールを立てるプランナーへ、
        // ワーカーに実際に渡る道具（スキルごとのCLIツールの使用可否まで）を見せる。
        // 道具では実現できないゴールを立てさせないための前提情報。
        var skillCatalog = BuildWorkerToolCatalog(skills);
        // ロードマップがある場合は、その現在地を渡して候補を現在のステップへ寄せる
        var roadmap = framework.Roadmap;
        var roadmapSection = roadmap is null
            ? "（ロードマップなし）"
            : string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"- ステップ{s.Order} [{s.Status}]『{s.Title}』（id: {s.Id}／完了条件: {string.Join(" / ", s.CompletionCriteria)}）")) +
              $"\n現在のステップはステップ{roadmap.CurrentStep?.Order}『{roadmap.CurrentStep?.Title}』です。";
        var lastReport = framework.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        var lastCycleSection = lastReport is null
            ? "（まだサイクルなし）"
            : $"サイクル #{lastReport.CycleNumber}: 短期ゴール『{lastReport.ShortTermGoalTitle}』" +
              $"（結果: {lastReport.Outcome}／方向確認: {DirectionText.Label(lastReport.DirectionCheck)}）";
        // 上司役の指示（窓口チャット経由で状態に記録されたもの）は提案の判断材料にする
        var supervisorInstructionsSection = framework.SupervisorInstructions.Count == 0
            ? "（なし）"
            : string.Join("\n", framework.SupervisorInstructions.TakeLast(5).Select(i =>
                $"- {i.Text}（{i.RecordedAt:yyyy/MM/dd HH:mm}）"));
        var body = $"""
            現在の状態:
            - 長期ゴール: 『{framework.Goal.Title}』（v{framework.Goal.Version}）
            - 長期ゴールの説明: {framework.Goal.Description}
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            - 完了サイクル数: {framework.CycleCount}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            - ロードマップ:
            {roadmapSection}
            - 直近のサイクル:
            {lastCycleSection}
            - バックログ（未着手）:
            {(backlog.Count == 0 ? "（なし）" : string.Join("\n", backlog))}
            - 教訓メモ:
            {(framework.Lessons.Count == 0 ? "（なし）" : string.Join("\n", framework.Lessons.Select(l => $"- {l}")))}
            {MafPromptSections.FrameworkNotesSection(framework)}
            - 上司役からの指示（直近。提案ではこれを優先すること）:
            {supervisorInstructionsSection}
            - ワーカーに渡る道具（スキルとツール。ゴールはこの道具で実現できる形で立てること）:
            {skillCatalog}

            現在のステップの完了に向けて、短期ゴール候補を提案してください
            （過去の結果と成果物を見て残作業から逆算すること。必要なら file_read で
            実物を確認）。ロードマップの見直しが必要な場合は roadmapRevision に
            改訂案を含めてください（不要なら null）。
            """;
        // プランナーの継続セッションで提案する。使えない場合は単発セッションへフォールバックする。
        try
        {
            var (plannerText, plannerUsage) = await RunPlannerAsync(
                "propose",
                "【依頼種別: 短期ゴール提案】\n" + MafAgentRuntime.WithKnowledge(body,
                    _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, PlannerKnowledgeKey(framework))),
                framework, cancellationToken);
            if (TryParseProposals(plannerText, plannerUsage) is { } parsed)
            {
                return parsed;
            }
            _runtime.RaiseDiagnosticLog("プランナーの提案応答を解釈できなかったため、この回は単発セッションで再試行します。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog($"プランナーの継続セッションでエラーのため、短期ゴール提案は単発セッションで実行します: {ex.Message}");
        }
        var (text, usage) = await _runtime.RunOnceAsync(
            "propose", "Proposer", PlannerPrompts.ProposeInstructions,
            MafAgentRuntime.WithKnowledge(body, _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, MafAgentRuntime.OneShotKnowledgeKey())),
            cancellationToken, _runtime.Settings.ResolvedReasoningEffortPlanner);
        return TryParseProposals(text, usage)
            ?? throw new InvalidOperationException(
                $"短期ゴール候補の応答をJSONとして解釈できませんでした: {MafJson.Truncate(text)}");
    }

    /// <summary>
    /// 提案応答をパースする。新形式（オブジェクト: proposals＋roadmapRevision 等）と
    /// 旧形式（候補のJSON配列）の両方を受ける。解釈できなければ null。
    /// </summary>
    private static ProposalsResult? TryParseProposals(string text, TokenUsage usage)
    {
        var obj = MafJson.Parse<ProposalsDto>(text);
        if (obj is not null && obj.Proposals is not null)
        {
            var proposals = obj.Proposals.Select(ToProposal).ToList();
            return new ProposalsResult(
                proposals, usage,
                string.IsNullOrWhiteSpace(obj.LongTermGoalChangeProposal)
                    ? null : obj.LongTermGoalChangeProposal,
                obj.ProposedGoalTitle,
                obj.ProposedGoalDescription,
                ToRevisionProposal(obj.RoadmapRevision));
        }
        var arr = MafJson.Parse<List<ProposalDto>>(text);
        if (arr is not null)
        {
            return new ProposalsResult(arr.Select(ToProposal).ToList(), usage);
        }
        return null;
    }

    private static ShortTermGoalProposal ToProposal(ProposalDto d) => new(
        d.Title, d.Rationale, d.ExpectedArtifact, d.BudgetSteps, d.SkillName,
        d.RoadmapStepId);

    /// <summary>
    /// 改訂案DTOをドメイン型へ変換する。kind が解釈できない変更は、自律適用の対象に
    /// ならない種別（ChangeGoalCriteria）へ倒し、エンジン側で確認待ちフローへ回させる。
    /// </summary>
    private static RoadmapRevisionProposal? ToRevisionProposal(RoadmapRevisionDto? dto)
    {
        if (dto is null || dto.Revisions.Count == 0)
        {
            return null;
        }
        var revisions = dto.Revisions.Select(r => new RoadmapStepRevision(
            Enum.TryParse<RoadmapRevisionKind>(r.Kind, ignoreCase: true, out var kind)
                ? kind
                : RoadmapRevisionKind.ChangeGoalCriteria,
            r.StepId,
            r.CompletionCriteria,
            r.NewSteps?.Select(s => new RoadmapStepDraft(
                s.Title,
                s.CompletionCriteria.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList()
            )).ToList(),
            r.StepOrder)).ToList();
        return new RoadmapRevisionProposal(dto.Reason, revisions);
    }

    public async Task<TokenUsage> ReportCycleResultAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "結果報告");
        // サイクル結果をプランナーへ「報告」として投入し、文脈に蓄積させる。
        // 次の提案・評価はこの報告と、必要に応じて file_read で確認した成果物を踏まえて行われる。
        // 投入に失敗してもサイクルは止めない（状態プロンプト側で事実は次回も渡る）。
        var driftNote = report.DirectionCheck is { OnTrack: false } drift
            ? $"\n            - 方向確認の逸脱: {DirectionText.SeverityLabel(drift.Severity)} - {drift.DriftReason}" +
              "（次の短期ゴールや指示で軌道修正してください。検証者の指摘をそのまま作業指示にしないこと）"
            : string.Empty;
        var prompt = $"""
            【報告: サイクル #{report.CycleNumber} の結果】
            - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
            - 結果: {report.Outcome}／方向確認: {DirectionText.Label(report.DirectionCheck)}
            - 完了内容: {report.CompletedSummary}
            - 証拠（成果物の所在）:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"  - {e}")))}
            - 方向確認メモ: {report.DirectionCheck?.Notes ?? "（なし）"}{driftNote}
            - ステップ評価の要約: {report.RoadmapNote ?? "（評価なし）"}
            {(report.EscalationReason is not null ? $"- 確認事項: {report.EscalationReason}" : string.Empty)}
            この報告は記録のみです。成果物の実物確認が必要なら file_read を使ってください。
            返答は短い受領のみで構いません。
            """;
        try
        {
            var (_, usage) = await RunPlannerAsync("report", prompt, framework, cancellationToken);
            return usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog(
                $"サイクル結果のプランナーへの報告に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    public async Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction, CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "上司指示の投入");
        // 上司役の指示をプランナーへ投入し、以後の提案・評価の文脈に蓄積させる
        // （サイクル結果報告と同じ流儀）。指示の正本は状態ストア側にあり、
        // 投入に失敗してもサイクルやチャットは止めない。
        var prompt = $"""
            【上司指示】
            上司役から次の指示がありました。今後の提案・評価ではこの指示を優先してください。
            - 指示: {instruction.Text}
            - 受け取り経路: {instruction.Source}（{instruction.RecordedAt:yyyy/MM/dd HH:mm}）
            この伝達は記録のみです。返答は短い受領のみで構いません。
            """;
        try
        {
            var (_, usage) = await RunPlannerAsync(
                "supervisor-instruction", prompt, framework, cancellationToken);
            return usage;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog(
                $"上司指示のプランナーへの投入に失敗したため、この回の文脈蓄積はスキップします: {ex.Message}");
            return TokenUsage.Zero;
        }
    }

    /// <summary>
    /// ワーカーの実現可能性の申告について、プランナーが判断する
    /// （Issue #27、#30 で再定義）。提案と同じプランナー継続セッションで判断し
    /// （ゴールを立てた文脈と道具の一覧を踏まえられる）、使えない場合は
    /// 単発セッションへフォールバックする。応答を解釈できない場合は
    /// 安全側（申告を退ける）に倒す。
    /// </summary>
    public async Task<GoalFeasibilityJudgment> JudgeGoalFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
    {
        EnsureFramework(framework);
        using var timingScope = TimingScope.Begin("プランナー", "実現可能性判断");
        var skills = SkillLoader.Scan(_runtime.Settings.ResolvedSkillsRoot);
        var body = $"""
            短期ゴールの実行冒頭に、実行担当から「与えられたツールではゴール自体を
            実現できない」という申告がありました。作業はまだ始まっていません。
            申告を鵜呑みにせず、次のいずれかを判断してください。
            - revise_goal: ゴールが本当に道具で実現できない場合。目的とステップの
              完了条件は緩めず、道具で実現できる期待成果物（と必要なら狙い）へ修正する
            - change_skill: 別のスキル（使えるCLIツール）に替えれば実現できる場合
            - reject: 作業の工夫で実現できる、または申告の根拠が弱い場合。そのまま実行させる
            - 長期ゴール: 『{framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, framework)}
            - 短期ゴール: {goal.Title}（狙い: {goal.Rationale}／期待する成果物: {goal.ExpectedArtifact}）
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}
            - 実行担当の申告:
            {string.Join("\n", declarations.Select(d => $"- 「{d.Criterion}」: {d.Reason}"))}
            - ワーカーに渡る道具（スキルとツール）:
            {BuildWorkerToolCatalog(skills)}
            共有ナレッジ（手続きの知恵・共通教訓）に書かれたツールの制約も判断材料にしてください。
            """;
        try
        {
            var (plannerText, plannerUsage) = await RunPlannerAsync(
                "feasibility",
                "【依頼種別: ゴールの実現可能性判断】\n" + MafAgentRuntime.WithKnowledge(body,
                    _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, PlannerKnowledgeKey(framework))),
                framework, cancellationToken);
            if (TryParseFeasibilityJudgment(plannerText, plannerUsage) is { } parsed)
            {
                return parsed;
            }
            _runtime.RaiseDiagnosticLog("プランナーの実現可能性判断の応答を解釈できなかったため、この回は単発セッションで再試行します。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidatePlannerSession();
            _runtime.RaiseDiagnosticLog(
                $"プランナーの継続セッションでエラーのため、実現可能性の判断は単発セッションで実行します: {ex.Message}");
        }
        var (text, usage) = await _runtime.RunOnceAsync(
            "feasibility", "Planner", PlannerPrompts.FeasibilityInstructions,
            MafAgentRuntime.WithKnowledge(body, _runtime.KnowledgeSectionFor(KnowledgeRole.Planner, MafAgentRuntime.OneShotKnowledgeKey())),
            cancellationToken, _runtime.Settings.ResolvedReasoningEffortPlanner);
        return TryParseFeasibilityJudgment(text, usage)
               ?? new GoalFeasibilityJudgment(
                   CriteriaFeasibilityDecision.Rejected,
                   "実現可能性の判断応答を解釈できなかったため、安全側として申告を退けてそのまま実行させます。",
                   usage);
    }

    /// <summary>実現可能性の判断応答をパースする。解釈できなければ null。</summary>
    private static GoalFeasibilityJudgment? TryParseFeasibilityJudgment(
        string text, TokenUsage usage)
    {
        var dto = MafJson.Parse<FeasibilityJudgmentDto>(text);
        if (dto is null || string.IsNullOrWhiteSpace(dto.Decision))
        {
            return null;
        }
        var decision = dto.Decision.Trim().ToLowerInvariant() switch
        {
            "revise_goal" or "revisedgoal" or "revise_criteria" or "revisedcriteria" or "revise" =>
                CriteriaFeasibilityDecision.RevisedCriteria,
            "change_skill" or "changedskill" or "change" =>
                CriteriaFeasibilityDecision.ChangedSkill,
            "reject" or "rejected" => CriteriaFeasibilityDecision.Rejected,
            _ => (CriteriaFeasibilityDecision?)null,
        };
        if (decision is null)
        {
            return null;
        }
        return new GoalFeasibilityJudgment(
            decision.Value,
            string.IsNullOrWhiteSpace(dto.Reason) ? "（理由の記載なし）" : dto.Reason.Trim(),
            usage,
            string.IsNullOrWhiteSpace(dto.RevisedExpectedArtifact)
                ? null : dto.RevisedExpectedArtifact.Trim(),
            string.IsNullOrWhiteSpace(dto.RevisedRationale)
                ? null : dto.RevisedRationale.Trim(),
            string.IsNullOrWhiteSpace(dto.NewSkillName) ? null : dto.NewSkillName.Trim());
    }

    private sealed class ProposalDto
    {
        public string Title { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
        public string ExpectedArtifact { get; set; } = string.Empty;
        public int BudgetSteps { get; set; } = 20;
        public string? SkillName { get; set; }
        public string? RoadmapStepId { get; set; }
    }

    /// <summary>提案応答の新形式（オブジェクト）。候補とロードマップ改訂案を併せて受ける。</summary>
    private sealed class ProposalsDto
    {
        public List<ProposalDto>? Proposals { get; set; }
        public RoadmapRevisionDto? RoadmapRevision { get; set; }
        public string? LongTermGoalChangeProposal { get; set; }
        public string? ProposedGoalTitle { get; set; }
        public string? ProposedGoalDescription { get; set; }
    }

    private sealed class RoadmapRevisionDto
    {
        public string Reason { get; set; } = string.Empty;
        public List<RoadmapStepRevisionDto> Revisions { get; set; } = new();
    }

    private sealed class RoadmapStepRevisionDto
    {
        public string Kind { get; set; } = string.Empty;
        public string? StepId { get; set; }
        public List<string>? CompletionCriteria { get; set; }
        public List<RoadmapStepDto>? NewSteps { get; set; }
        public List<string>? StepOrder { get; set; }
    }

    private sealed class RoadmapDto
    {
        public List<string> GoalCompletionCriteria { get; set; } = new();
        public List<RoadmapStepDto> Steps { get; set; } = new();
    }

    private sealed class RoadmapStepDto
    {
        public string Title { get; set; } = string.Empty;
        public List<string> CompletionCriteria { get; set; } = new();
    }

    private sealed class RoadmapEvaluationDto
    {
        public List<RoadmapStepEvaluationDto> Steps { get; set; } = new();
        public bool GoalAchieved { get; set; }
        public string Notes { get; set; } = string.Empty;
        public string? RevisionNote { get; set; }
        /// <summary>窓口への申し送り（Issue #36）。旧形式の応答では null。</summary>
        public string? Handover { get; set; }
    }

    private sealed class RoadmapStepEvaluationDto
    {
        public string StepId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
    }

    private sealed class FeasibilityJudgmentDto
    {
        public string Decision { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string? RevisedExpectedArtifact { get; set; }
        public string? RevisedRationale { get; set; }
        public string? NewSkillName { get; set; }
    }
}
