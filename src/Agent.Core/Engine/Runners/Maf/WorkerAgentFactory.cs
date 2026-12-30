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
/// ワーカー用エージェントの生成（Issue #53 続き）。指示文とツール一式の
/// 組み立ては役割側の仕事としてここに置き、継続セッション側
/// （WorkerSession）と単発フォールバック（WorkerRunner）の両方から使う。
/// インスタンスは枠組みごとに、組み立て側（レジストリのファクトリ）が
/// セッションと一緒に作る。
/// </summary>
internal sealed class WorkerAgentFactory
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;

    internal WorkerAgentFactory(MafAgentRuntime runtime, GoalFramework framework)
    {
        _runtime = runtime;
        _framework = framework;
    }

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
    /// ワーカー用エージェントを作る。store=false 構成＋CompactionProvider
    /// （要約圧縮）付き。指示とツールは単発実行（ExecuteOneShotAsync）と共通の
    /// 組み立て（BuildPartsAsync）を使う。
    /// </summary>
    internal async Task<(AIAgent Agent, IReadOnlyList<string> ToolNotes)> CreateAsync(
        ShortTermGoal goal, StepRecorder stepRecorder,
        CancellationToken cancellationToken)
    {
        var (instructions, tools, toolNotes) = await BuildPartsAsync(
            goal, stepRecorder, cancellationToken);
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

    /// <summary>
    /// ワーカーの指示とツール一式を組み立てる（単発実行と継続セッションで共通）。
    /// 構成はゴールから決定的に決まる（スキル名はゴールに付き、ツール台帳は
    /// 起動時に確定）ため、継続セッションではゴールごとに1回だけ組み立てる。
    /// </summary>
    internal async Task<(string Instructions, IList<AITool>? Tools, IReadOnlyList<string> ToolNotes)>
        BuildPartsAsync(
            ShortTermGoal goal, StepRecorder stepRecorder,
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
            _runtime.Settings.ResolvedFrameworksRoot, _framework);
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
            _framework, "ワーカー", stepRecorder));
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
}
