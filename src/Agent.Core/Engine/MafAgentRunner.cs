using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

namespace Agent.Core.Engine;

/// <summary>
/// Microsoft Agent Framework（MAF）による IAgentRunner 実装（Issue #4）。
/// Azure OpenAI の Responses クライアントをエージェント化して使う
/// （GPT-6 Luna ではツールコールが Responses API 前提のため、Chat Completions は使わない）。
/// 履歴管理は store=false のクライアント側方式に統一する（CreateAgent 参照）。
/// Propose / Execute / Verify は毎回新しいセッションで実行し、状態を共有しない
/// （特に Verify は実行セッションと分離し、検証基準と証拠だけで判定させる）。
/// 認証は API キー（環境変数／.env の AZURE_OPENAI_API_KEY）があれば ApiKeyCredential、
/// 無ければ DefaultAzureCredential（Entra ID）。ApiKeyCredential が api-key ヘッダを付与するため、
/// ヘッダ付与はそちらに一本化し、ポリシー側では重ねない（RequestSettingsPolicy は
/// api-version 等のクエリと追加ヘッダ／クエリの付与を担当する）。
/// 可観測性: 各エージェント実行はセッションログ（SessionLog）を開き、SessionLogPolicy が
/// 実際に流れたリクエスト／レスポンスと usage を %AppData% 配下へダンプする。
/// トークン使用量は AgentResponse.Usage を優先し、取れない場合はセッションログ側で
/// レスポンスボディから拾った usage の合計にフォールバックする。キャッシュ内訳
/// （リード／ライト）も同様に追跡し、UsageDetails で欠けた項目はボディ側で補う。
/// ツール接続（Issue #6）: Execute セッションに限りツールを渡す。ファイル基本ツールは
/// 常備装備としてスキル有無にかかわらず常に渡し、CLI ツールはスキルが宣言したものの
/// うち検証OKなものだけを AIFunction として渡す（スキルの役割は CLI の絞り込み）。
/// スキル本文はスキルが見つかった場合のみ指示に含める。
/// CLI は作業ルートを作業ディレクトリとして実行する（相対パスは作業ルート基準）。
/// ツールごとの使い方（ツール基準スキル: skills/tools/＜id＞/SKILL.md）があれば、
/// 実際に渡したツールの分だけ本文を指示へ追加する。
/// Execute 中のツール呼び出しは StepRecorder でトレースし（ツール名・引数と結果の
/// 要約・成否・時刻・所要時間）、ExecutionResult.Steps 経由で試行記録に残す。
/// ワーカーの動きの見える化と、将来の逸脱検知の土台になる。
/// Propose / Verify にはツールを渡さない（Verify は基準と証拠だけで判定させる）。
/// 検証フィードバックループ: Verify が不合格の場合、エンジンが検証メモ（notes）を
/// 次の Execute のプロンプトへ「前回の検証で不合格になった指摘」として渡し、改善して
/// 再実行させる。Verify の notes がそのまま改善指示になるため、判定理由は基準単位で
/// 具体的に書かせる。判定の物差しは固定された基準のみとし、基準外の要求で落とさない
/// （Issue #14）。リトライ上限後も不合格なら、Escalation 専用セッションが試行履歴から
/// 残る論点と推奨案を作り、上司役へは提案形式で確認を求める。
/// ロードマップ: 長期ゴールをステップ列へ分解する生成セッションと、直近の報告・
/// 証拠からステップ状態と達成可否を判定する評価セッションを、それぞれ専用セッション
/// で実行する。Propose にはロードマップ（ステップと状態）を含め、候補は最も手前の
/// 未完了ステップを前進させるものに限定させる。短期ゴールの選定・実行とは別セッション
/// にし、評価が実行側の自己申告に引きずられないようにする。
/// </summary>
public sealed class MafAgentRunner : IAgentRunner
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private readonly AgentSettings _settings;
    private readonly PipelineTransport? _transport;
    private readonly ToolSetup? _toolSetup;
    private readonly Lazy<AzureOpenAIClient> _client;

    public MafAgentRunner(
        AgentSettings settings, PipelineTransport? transport = null, ToolSetup? toolSetup = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _transport = transport;
        _toolSetup = toolSetup;
        _client = new Lazy<AzureOpenAIClient>(CreateClient);
    }

    private AzureOpenAIClient CreateClient()
    {
        var endpoint = new Uri(_settings.ResolvedAzureEndpoint);
        var options = new AzureOpenAIClientOptions();
        // 追加ヘッダ／クエリ（api-version 含む）をリクエスト直前に付与する。
        // BeforeTransport なので Responses サブクライアントにも同じパイプラインが効く。
        options.AddPolicy(
            new RequestSettingsPolicy(
                _settings.ResolvedAzureHeaders, _settings.ResolvedAzureQueryParameters),
            PipelinePosition.BeforeTransport);
        // セッションログ記録は設定付与の後ろに差し込み、最終形のリクエストを残す。
        options.AddPolicy(new SessionLogPolicy(), PipelinePosition.BeforeTransport);
        if (_transport is not null)
        {
            // テスト／検証用にトランスポートを差し替えられるようにする（通常は null）
            options.Transport = _transport;
        }
        var apiKey = _settings.ResolvedAzureApiKey;
        return string.IsNullOrWhiteSpace(apiKey)
            ? new AzureOpenAIClient(endpoint, new DefaultAzureCredential(), options)
            : new AzureOpenAIClient(endpoint, new ApiKeyCredential(apiKey), options);
    }

    /// <summary>
    /// store=false（クライアント側履歴管理）構成のエージェントを作る。
    /// 履歴をサーバー側に任せないという Namiki の決定により、Propose / Execute /
    /// Verify の全セッションでこの生成方法に統一する（2026-12-10）。
    /// AsIChatClientWithStoredOutputDisabled がリクエストへ "store":false と
    /// reasoning の暗号化コンテンツ同梱を付け、履歴は InMemoryChatHistoryProvider が
    /// セッション内に保持して毎ターン再送する（previous_response_id は使わない）。
    /// 履歴がクライアント側に残るため、将来の文脈圧縮（CompactionProvider）の
    /// 適用対象にもなる。セッションの永続化は Phase A（Issue #11）で別途行う。
    /// </summary>
    private AIAgent CreateAgent(string name, string instructions, IList<AITool>? tools)
    {
        // GetResponsesClient（OPENAI001）と AsIChatClientWithStoredOutputDisabled
        // （MAAI001）はどちらも実験的 API。Azure.AI.OpenAI 2.1.0 に Responses 専用
        // クライアントは無く、store=false 化にはこの経路が公式パターンになる。
#pragma warning disable OPENAI001, MAAI001
        var chatClient = _client.Value
            .GetResponsesClient()
            .AsIChatClientWithStoredOutputDisabled(
                _settings.ResolvedAzureDeploymentName,
                includeReasoningEncryptedContent: true);
#pragma warning restore OPENAI001, MAAI001
        var options = new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools,
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// 役割ごとのエージェントを作り、新規セッションで1回だけ実行して
    /// 応答テキストとトークン使用量を返す。実行中はセッションログを開く。
    /// tools が指定された場合、そのセッションにだけそのツール群を渡す（Execute 専用）。
    /// </summary>
    private async Task<(string Text, TokenUsage Usage)> RunOnceAsync(
        string sessionKind, string name, string instructions, string prompt,
        CancellationToken cancellationToken, IList<AITool>? tools = null)
    {
        AIAgent agent = CreateAgent(name, instructions, tools);
        using var log = SessionLog.Begin(
            _settings.LogDirectory, sessionKind, name, _settings.ResolvedAzureDeploymentName);
        var session = await agent.CreateSessionAsync(cancellationToken);
        var response = await agent.RunAsync(prompt, session, cancellationToken: cancellationToken);
        var usage = FromUsageDetails(response.Usage);
        // UsageDetails が取れなければボディ由来の合計を使い、取れていても
        // キャッシュ内訳の欠けた項目はボディ由来の値で補う（キャッシュライト対策）。
        usage = usage is null
            ? log.TotalUsage
            : usage.FillCacheFrom(log.TotalUsage);
        return (response.Text, usage.Normalized());
    }

    /// <summary>
    /// MAF の UsageDetails を TokenUsage に変換する。全て未設定なら null。
    /// キャッシュリードは CachedInputTokenCount（Responses の cached_tokens 由来）。
    /// キャッシュライトは専用プロパティが無いため AdditionalCounts の候補キーを探し、
    /// 無ければ 0 のままにして呼び出し側でボディ由来の値にフォールバックさせる。
    /// </summary>
    private static TokenUsage? FromUsageDetails(Microsoft.Extensions.AI.UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }
        long cacheWrite = 0;
        if (usage.AdditionalCounts is not null)
        {
            foreach (var key in new[]
                     {
                         "CacheWriteTokenCount", "CacheWriteTokens", "cache_write_tokens",
                         "CacheWriteInputTokenCount",
                     })
            {
                if (usage.AdditionalCounts.TryGetValue(key, out var value) && value > 0)
                {
                    cacheWrite = value;
                    break;
                }
            }
        }
        var result = new TokenUsage(
            usage.InputTokenCount ?? 0,
            usage.OutputTokenCount ?? 0,
            usage.TotalTokenCount ?? 0,
            usage.CachedInputTokenCount ?? 0,
            cacheWrite).Normalized();
        return result.InputTokens == 0 && result.OutputTokens == 0 && result.TotalTokens == 0
            ? null
            : result;
    }

    /// <summary>スキル名からスキルを引く。見つからなければ null（メタデータのみ読む）。</summary>
    private SkillMetadata? FindSkill(string? skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }
        return SkillLoader.Scan(_settings.ResolvedSkillsRoot)
            .FirstOrDefault(s => s.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<RoadmapCreationResult> CreateRoadmapAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        var goal = state.CurrentGoal
            ?? throw new InvalidOperationException("長期ゴールが未設定のためロードマップを生成できません。");
        var prompt = $"""
            次の長期ゴールを、達成までのロードマップに分解してください。
            - 長期ゴール: 『{goal.Title}』（v{goal.Version}）
            - 長期ゴールの説明: {goal.Description}
            - 作業ルート: {_settings.ResolvedWorkRoot}（文書作業や成果物はこの配下で完結させる）
            """;
        var (text, usage) = await RunOnceAsync(
            "roadmap", "RoadmapPlanner", RoadmapInstructions, prompt, cancellationToken);
        var dto = ParseJson<RoadmapDto>(text)
            ?? throw new InvalidOperationException(
                $"ロードマップの応答をJSONとして解釈できませんでした: {Truncate(text)}");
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
        AgentState state, CycleReport report, CancellationToken cancellationToken)
    {
        var roadmap = state.Roadmap
            ?? throw new InvalidOperationException("ロードマップが無いため評価できません。");
        var goal = state.CurrentGoal;
        var linkedGoal = report.ShortTermGoalId is not null
            ? state.ShortTermGoals.FirstOrDefault(g => g.Id == report.ShortTermGoalId)
            : null;
        var prompt = $"""
            ロードマップの進捗を評価してください。
            - 長期ゴール: 『{goal?.Title}』（v{goal?.Version}）
            - 長期ゴールの完了条件:
            {(goal is null || goal.CompletionCriteria.Count == 0 ? "（未設定）" : string.Join("\n", goal.CompletionCriteria.Select(c => $"  - {c}")))}
            - ロードマップ（ステップと現在の状態）:
            {string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"  - ステップ{s.Order} [id: {s.Id}] 状態: {s.Status}『{s.Title}』完了条件: {string.Join(" / ", s.CompletionCriteria)}"))}
            - 直近のサイクル報告（サイクル #{report.CycleNumber}）:
              - 短期ゴール: {report.ShortTermGoalTitle}（紐づくステップ: {report.RoadmapStepTitle ?? "（なし）"}）
              - 結果: {report.Outcome}／自己検証: {(report.VerificationPassed ? "合格" : "不合格")}
              - 完了内容: {report.CompletedSummary}
              - 検証メモ: {report.VerificationNotes}
              - 証拠:
            {(report.VerificationEvidence.Count == 0 ? "（証拠なし）" : string.Join("\n", report.VerificationEvidence.Select(e => $"    - {e}")))}
            """;
        var (text, usage) = await RunOnceAsync(
            "roadmap-eval", "RoadmapEvaluator", RoadmapEvaluationInstructions, prompt, cancellationToken);
        var dto = ParseJson<RoadmapEvaluationDto>(text)
            ?? throw new InvalidOperationException(
                $"ロードマップ評価の応答をJSONとして解釈できませんでした: {Truncate(text)}");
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
            string.IsNullOrWhiteSpace(dto.RevisionNote) ? null : dto.RevisionNote);
    }

    public async Task<ProposalsResult> ProposeShortTermGoalsAsync(
        AgentState state, CancellationToken cancellationToken)
    {
        var backlog = state.Backlog
            .Where(i => i.Status == BacklogItemStatus.Pending)
            .OrderBy(i => i.Priority)
            .Select(i => $"- {i.Title}")
            .ToList();
        var skills = SkillLoader.Scan(_settings.ResolvedSkillsRoot);
        var skillCatalog = skills.Count == 0
            ? "（利用可能なスキルなし）"
            : string.Join("\n", skills.Select(s =>
                $"- {s.Name}: {s.Description}（使えるツール: {(s.Tools.Count == 0 ? "なし" : string.Join(", ", s.Tools))}）"));
        // ロードマップがある場合は、その現在地を渡して候補を現在のステップへ寄せる
        var roadmap = state.Roadmap;
        var roadmapSection = roadmap is null
            ? "（ロードマップなし）"
            : string.Join("\n", roadmap.Steps.OrderBy(s => s.Order).Select(s =>
                $"- ステップ{s.Order} [{s.Status}]『{s.Title}』（id: {s.Id}／完了条件: {string.Join(" / ", s.CompletionCriteria)}）")) +
              $"\n現在のステップはステップ{roadmap.CurrentStep?.Order}『{roadmap.CurrentStep?.Title}』です。";
        var lastReport = state.Reports.OrderBy(r => r.CycleNumber).LastOrDefault();
        var lastCycleSection = lastReport is null
            ? "（まだサイクルなし）"
            : $"サイクル #{lastReport.CycleNumber}: 短期ゴール『{lastReport.ShortTermGoalTitle}』" +
              $"（結果: {lastReport.Outcome}／検証: {(lastReport.VerificationPassed ? "合格" : "不合格")}）";
        var prompt = $"""
            現在の状態:
            - 長期ゴール: 『{state.CurrentGoal?.Title}』（v{state.CurrentGoal?.Version}）
            - 長期ゴールの説明: {state.CurrentGoal?.Description}
            - 完了サイクル数: {state.CycleCount}
            - 作業ルート: {_settings.ResolvedWorkRoot}（文書作業や成果物はこの配下で完結させる）
            - ロードマップ:
            {roadmapSection}
            - 直近のサイクル:
            {lastCycleSection}
            - バックログ（未着手）:
            {(backlog.Count == 0 ? "（なし）" : string.Join("\n", backlog))}
            - 教訓メモ:
            {(state.Lessons.Count == 0 ? "（なし）" : string.Join("\n", state.Lessons.Select(l => $"- {l}")))}
            - 利用可能なスキル:
            {skillCatalog}

            長期ゴールに貢献する短期ゴール候補を2〜3件提案してください。
            ロードマップがある場合、候補はすべて「現在のステップ（最も手前の未完了ステップ）」を
            前進させるものにし、各候補に roadmapStepId（そのステップの id）を含めてください。
            各候補には title（件名）、rationale（長期ゴールへの貢献）、expectedArtifact（期待する成果物）、
            criteria（実行前に固定できる検証基準の配列）、budgetSteps（必要ステップ数の目安）、
            skillName（使うスキル名。なければ null）を含めてください。
            """;
        var (text, usage) = await RunOnceAsync(
            "propose", "Proposer", ProposeInstructions, prompt, cancellationToken);
        var dtos = ParseJson<List<ProposalDto>>(text)
            ?? throw new InvalidOperationException(
                $"短期ゴール候補の応答をJSONとして解釈できませんでした: {Truncate(text)}");
        var proposals = dtos.Select(d => new ShortTermGoalProposal(
            d.Title, d.Rationale, d.ExpectedArtifact, d.Criteria, d.BudgetSteps, d.SkillName,
            d.RoadmapStepId)).ToList();
        return new ProposalsResult(proposals, usage);
    }

    public async Task<ExecutionResult> ExecuteAsync(
        ShortTermGoal goal, string? verificationFeedback, CancellationToken cancellationToken)
    {
        var workRoot = _settings.ResolvedWorkRoot;
        var instructions = ExecuteInstructions;
        IList<AITool>? tools = null;
        var toolNotes = new List<string>();

        // ファイル基本ツールは常備装備として、スキル有無にかかわらず常に渡す。
        // CLI ツールはスキルが宣言したものだけを渡す（検証NGは渡さず注意書きを残す）。
        // ツール呼び出しは StepRecorder でトレースし、実行結果に載せて試行記録へ残す。
        var skill = FindSkill(goal.SkillName);
        var fileTools = new FileTools(workRoot);
        var stepRecorder = new StepRecorder();
        var includedCliToolIds = new List<string>();
        var built = ExecuteToolBuilder.Build(
            skill?.Tools ?? Array.Empty<string>(), fileTools, _toolSetup, toolNotes,
            includedCliToolIds, stepRecorder);
        tools = built.Count > 0 ? built : null;
        if (tools is not null)
        {
            var hasCliTools = built.OfType<AIFunction>()
                .Any(f => f.Name.StartsWith("tool_", StringComparison.Ordinal));
            instructions += hasCliTools
                ? """

                    このセッションでは提供されたツール（ファイル操作／登録済みCLIツール）を使って実際に作業してください。
                    ツールのパスは作業ルート配下の相対パスで指定します。CLIツールは作業ルートを作業ディレクトリとして
                    実行されるため、CLIへ渡す相対パスも作業ルート基準で指定してください。抽出結果などの中間成果物は
                    ファイルに書き出し、文脈には要約と参照だけを残してください。作業が終わったら、最後に結果を所定のJSON形式で返してください。
                    """
                : """

                    このセッションでは提供されたファイル操作ツールを使って実際に作業してください。
                    ツールのパスは作業ルート配下の相対パスで指定します。成果物はファイルに書き出し、
                    文脈には要約と参照だけを残してください。作業が終わったら、最後に結果を所定のJSON形式で返してください。
                    """;
        }

        // スキルが指定されていれば、そのスキル本文（手順）を指示に含める（段階的開示の2段目）。
        if (skill is not null)
        {
            var body = await SkillLoader.LoadBodyOnlyAsync(skill, cancellationToken);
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
                _settings.ResolvedSkillsRoot, toolId, cancellationToken);
            if (toolSkillBody is not null)
            {
                instructions += $"""

                    ## ツールスキル: {toolId}
                    {toolSkillBody}
                    """;
            }
        }

        var prompt = $"""
            次の短期ゴールを実行してください。
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 検証基準（実行前に固定済み。事後に緩めないこと）:
            {string.Join("\n", goal.Criteria.Select(c => $"- {c}"))}
            - 使うスキル: {goal.SkillName ?? "（指定なし）"}
            - 予算ステップ数: {goal.BudgetSteps}
            - 作業ルート: {workRoot}（対象フォルダや成果物はこの配下に置くこと。ファイルツールのパスはこの配下の相対パス）
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            {(string.IsNullOrWhiteSpace(verificationFeedback) ? string.Empty : $"""
            - 前回の検証で不合格になった指摘（再実行にあたっての改善指示）:
            {verificationFeedback}
            検証基準は前回から変更されていません。指摘された基準について、検証担当が証拠だけから
            確認できる形で、成果物と証拠を整え直してください。
            """)}
            """;
        var (text, usage) = await RunOnceAsync(
            "execute", "Executor", instructions, prompt, cancellationToken, tools);
        var steps = stepRecorder.Steps;
        var dto = ParseJson<ExecutionDto>(text);
        if (dto is null)
        {
            // パース不能な実行結果は「失敗」として返し、検証フェーズで不合格→エスカレーションに倒す
            return new ExecutionResult(
                Succeeded: false,
                Summary: $"実行結果の応答をJSONとして解釈できませんでした: {Truncate(text)}",
                Evidence: Array.Empty<string>(),
                Usage: usage,
                Steps: steps);
        }
        return new ExecutionResult(dto.Succeeded, dto.Summary, dto.Evidence, usage, steps);
    }

    public async Task<VerificationResult> VerifyAsync(
        ShortTermGoal goal, ExecutionResult result, CancellationToken cancellationToken)
    {
        // 検証には検証基準と証拠だけを渡す（実行の自己申告や経緯は渡さない）
        var prompt = $"""
            次の検証基準と証拠だけから合否を判定してください。
            検証基準:
            {string.Join("\n", goal.Criteria.Select(c => $"- {c}"))}
            証拠:
            {(result.Evidence.Count == 0 ? "（証拠なし）" : string.Join("\n", result.Evidence.Select(e => $"- {e}")))}
            """;
        var (text, usage) = await RunOnceAsync(
            "verify", "Verifier", VerifyInstructions, prompt, cancellationToken);
        var dto = ParseJson<VerificationDto>(text);
        if (dto is null)
        {
            // 判定不能は合格に倒さず、上司役の確認（エスカレーション）に倒す
            return new VerificationResult(
                Passed: false,
                Notes: $"判定不能: 検証応答をJSONとして解釈できませんでした: {Truncate(text)}",
                Usage: usage);
        }
        return new VerificationResult(dto.Passed, dto.Notes, usage);
    }

    public async Task<EscalationSummaryResult> SummarizeEscalationAsync(
        ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts, CancellationToken cancellationToken)
    {
        // 試行履歴（実行概要と検証の指摘）から、残る論点と推奨案を短い専用セッションで作る。
        // 応答はプレーンテキスト（JSONにしない）。パース不能という失敗モードを持たない代わりに、
        // 空応答は例外としてエンジン側のテンプレート・フォールバックに倒す。
        var prompt = $"""
            次の短期ゴールは、改善リトライを重ねても自己検証が不合格でした。
            上司役へは「方針を教えてください」ではなく、残る論点と推奨案を示す提案形式で確認を求めます。
            試行履歴を読んで、「残る論点」と「推奨案」を作成してください。

            - 短期ゴール: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 検証基準（固定）:
            {string.Join("\n", goal.Criteria.Select(c => $"- {c}"))}
            - 試行履歴:
            {string.Join("\n", attempts.Select(a =>
                $"  - {a.AttemptNumber}回目: 実行概要「{a.ExecutionSummary}」／検証: {(a.VerificationPassed ? "合格" : "不合格")}（{a.VerificationNotes}）"))}
            """;
        var (text, usage) = await RunOnceAsync(
            "escalation", "EscalationAdvisor", EscalationInstructions, prompt, cancellationToken);
        var (remainingIssues, recommendation) = SplitEscalationText(text);
        return new EscalationSummaryResult(remainingIssues, recommendation, usage);
    }

    /// <summary>
    /// 推奨案セッションの応答（【残る論点】【推奨案】の2見出し）を2項目に分ける。
    /// 見出しが解釈できない場合は全文を残る論点側に入れ、推奨案は汎用文にする
    /// （エンジン側のテンプレート・フォールバックとは別に、ここでも落とさない）。
    /// </summary>
    private static (string RemainingIssues, string Recommendation) SplitEscalationText(string text)
    {
        var trimmed = (text ?? string.Empty).Trim();
        var marker = trimmed.IndexOf("【推奨案】", StringComparison.Ordinal);
        if (marker < 0)
        {
            return (trimmed,
                "上記の残る論点を確認のうえ、承認／方向修正／やり直しのいずれかで応答してください。");
        }
        var issues = trimmed[..marker].Replace("【残る論点】", string.Empty).Trim();
        var recommendation = trimmed[(marker + "【推奨案】".Length)..].Trim();
        return (issues.Length == 0 ? "（残る論点の抽出に失敗しました）" : issues,
            recommendation.Length == 0
                ? "上記の残る論点を確認のうえ、承認／方向修正／やり直しのいずれかで応答してください。"
                : recommendation);
    }

    private const string ProposeInstructions = """
        あなたは自律エージェントの計画担当です。長期ゴールに向けて、次に取り組むべき短期ゴールを提案します。
        応答はJSON配列のみを返してください。説明文やコードフェンスは付けないでください。
        形式: [{"title":"...","rationale":"...","expectedArtifact":"...","criteria":["...", "..."],"budgetSteps":10,"skillName":null,"roadmapStepId":null}]
        criteria（検証基準）は、成果物や記録（ファイルの有無・内容、件数、ログなど）から後から確認できる形で、
        具体的に書いてください。確認のしようがない基準は書かないでください。
        タスクに合うスキルが利用可能なスキル一覧にある場合は、必ず skillName にそのスキル名を指定してください
        （例: 文書の抽出・要約には doc-summary）。スキルを指定しないと、そのスキル専用のCLIツールが実行時に使えません。
        粒度について: 短期ゴールは、ロードマップのステップを前進させる「成果物の単位」で立ててください。
        状況確認・棚卸し・検証だけを目的とするゴールを単独で立てないでください（確認は本作業の一部として
        含めてください）。直近のサイクルが準備・確認中心だった場合は、次の候補は本作業を優先してください。
        確認と再確認を小刻みに繰り返す候補は提案しないでください。
        """;

    private const string RoadmapInstructions = """
        あなたは自律エージェントの計画担当です。長期ゴールを達成までのロードマップに分解します。
        応答はJSONオブジェクトのみを返してください。説明文やコードフェンスは付けないでください。
        形式: {"goalCompletionCriteria":["...", "..."],"steps":[{"title":"...","completionCriteria":["...", "..."]}]}
        steps は3〜7件にしてください。多すぎる分解は進捗を細切れにするため避けてください。
        各ステップは、数件の短期ゴールで完了できる大きさにし、title は成果物や状態の変化が分かる名前にしてください。
        completionCriteria（各ステップの完了条件と goalCompletionCriteria: 長期ゴールの完了条件）は、
        成果物や記録（ファイルの有無・内容、件数、ログなど）から後から確認できる形で具体的に書いてください。
        「確認する」「検討する」のような、完了したかどうか判定できない条件は書かないでください。
        """;

    private const string RoadmapEvaluationInstructions = """
        あなたは自律エージェントの進捗評価担当です。実行担当とは独立に、ロードマップの各ステップが
        完了条件を満たしたかを、直近のサイクル報告と証拠だけから評価します。
        応答はJSONオブジェクトのみを返してください。説明文やコードフェンスは付けないでください。
        形式: {"steps":[{"stepId":"...","status":"NotStarted|InProgress|Completed","rationale":"判定根拠"}],"goalAchieved":false,"notes":"全体の進捗メモ","revisionNote":null}
        steps には、状態を変えるべきステップだけを含めてください（変えないステップは省略可）。
        完了条件を証拠から確認できないステップを Completed にしないでください。推測で完了にしないでください。
        rationale には、どの証拠からそう判断したかを具体的に書いてください。
        goalAchieved は、全ステップが Completed で、かつ長期ゴールの完了条件をすべて満たす場合にだけ
        true にしてください。
        ロードマップ自体の組み替え（ステップの追加・削除・順序変更）が必要と判断した場合は、
        revisionNote に理由と組み替え案を書いてください。それ以外の場合は null にしてください。
        """;

    private const string ExecuteInstructions = """
        あなたは自律エージェントの実行担当です。与えられた短期ゴールを実行し、結果を報告します。
        応答はJSONオブジェクトのみを返してください。説明文やコードフェンスは付けないでください。
        形式: {"succeeded":true,"summary":"実行内容の要約","evidence":["成果物のパスや数値などの証拠"]}
        証拠は後段の検証担当が検証基準と照合できる具体的なもの（ファイルパス、件数、ログ参照）だけを挙げてください。
        """;

    private const string VerifyInstructions = """
        あなたは自律エージェントの検証担当です。実行担当とは独立に、検証基準と証拠だけから合否を判定します。
        判定の物差しは、提示された検証基準のみです。基準に書かれていない要求を理由に不合格にしてはいけません
        （例: 成果物が文書であるゴールに対して、実際に処理を実行した証跡を求めること）。
        各基準について、証拠から確認できるかを基準単位で判定してください。証拠が不足して確認できない基準が
        ある場合は、その基準を確認できないことを理由に不合格にしてください。推測で合格にしないでください。
        notes には、基準ごとに「確認できた／確認できない（理由）」が分かるよう判定理由を書いてください。
        不合格の場合は、実行担当が次に何を直せばよいかも具体的に書いてください（この notes がそのまま
        改善指示として実行担当へ渡ります）。
        応答はJSONオブジェクトのみを返してください。説明文やコードフェンスは付けないでください。
        形式: {"passed":true,"notes":"判定理由"}
        """;

    private const string EscalationInstructions = """
        あなたは自律エージェントの報告担当です。改善を重ねても自己検証が不合格だった短期ゴールについて、
        上司役への確認文の材料を作成します。
        出力はプレーンテキストで、次の2つの見出しを使ってください。JSONやコードフェンスは付けないでください。
        【残る論点】
        どの検証基準が、なぜまだ確認できないのか。試行履歴に根拠を求め、憶測で書かないでください。
        【推奨案】
        上司役に推奨する次の一手（例: このまま承認して次へ進む／証拠の形式を変えて再実行する／
        ゴールの分割や基準の見直しを検討する）を、理由とともに1つ挙げてください。
        """;

    /// <summary>LLM応答からJSON部分を取り出してパースする。失敗したら null。</summary>
    private static T? ParseJson<T>(string text) where T : class
    {
        var json = ExtractJson(text);
        if (json is null)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<T>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ExtractJson(string text)
    {
        var start = text.IndexOfAny(new[] { '{', '[' });
        var end = Math.Max(text.LastIndexOf('}'), text.LastIndexOf(']'));
        return start < 0 || end <= start ? null : text[start..(end + 1)];
    }

    private static string Truncate(string text) =>
        text.Length <= 200 ? text : text[..200] + "…";

    private sealed class ProposalDto
    {
        public string Title { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
        public string ExpectedArtifact { get; set; } = string.Empty;
        public List<string> Criteria { get; set; } = new();
        public int BudgetSteps { get; set; } = 20;
        public string? SkillName { get; set; }
        public string? RoadmapStepId { get; set; }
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
    }

    private sealed class RoadmapStepEvaluationDto
    {
        public string StepId { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public string Rationale { get; set; } = string.Empty;
    }

    private sealed class ExecutionDto
    {
        public bool Succeeded { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Evidence { get; set; } = new();
    }

    private sealed class VerificationDto
    {
        public bool Passed { get; set; }
        public string Notes { get; set; } = string.Empty;
    }
}
