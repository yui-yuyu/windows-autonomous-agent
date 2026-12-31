using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Skills;
using Agent.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// ワーカー用エージェントの生成（Issue #53 続き）。材料収集（スキル探索、
/// ツール組み立て、スキル本文・ツールスキル本文の読み込み、計測申告）と
/// エージェント生成だけを担い、文面は Prompts/WorkerPrompts へ材料を
/// 渡して受け取る。インスタンスは枠組みごとに、組み立て側（レジストリの
/// ファクトリ）がセッションと一緒に作って WorkerSession へ注入する。
/// </summary>
internal sealed class WorkerAgentFactory
{
    private readonly AgentSettings _settings;
    private readonly ToolSetup? _toolSetup;
    private readonly KnowledgeStore _knowledge;
    private readonly MafAgentFactory _agents;
    private readonly GoalFramework _framework;

    internal WorkerAgentFactory(
        AgentSettings settings, ToolSetup? toolSetup, KnowledgeStore knowledge,
        MafAgentFactory agents, GoalFramework framework)
    {
        _settings = settings;
        _toolSetup = toolSetup;
        _knowledge = knowledge;
        _agents = agents;
        _framework = framework;
    }

    private SkillMetadata? FindSkill(string? skillName)
    {
        if (string.IsNullOrWhiteSpace(skillName))
        {
            return null;
        }
        return SkillLoader.Scan(_settings.ResolvedSkillsRoot)
            .FirstOrDefault(s => s.Name.Equals(skillName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ワーカー用エージェントを作る。store=false 構成＋CompactionProvider
    /// （要約圧縮）付き。
    /// </summary>
    internal async Task<(AIAgent Agent, IReadOnlyList<string> ToolNotes)> CreateAsync(
        ShortTermGoal goal, StepRecorder stepRecorder,
        CancellationToken cancellationToken)
    {
        var (instructions, tools, toolNotes) = await BuildPartsAsync(
            goal, stepRecorder, cancellationToken);
        var agent = _agents.CreateAgent(
            AgentNames.Worker, instructions, tools,
            _settings.ResolvedReasoningEffortWorker, WorkerPrompts.SummarizationPrompt);
        return (agent, toolNotes);
    }

    /// <summary>
    /// ワーカーの指示とツール一式を組み立てる。
    /// 継続セッションでも実行ごとに組み立てる。
    /// </summary>
    private async Task<(string Instructions, IList<AITool>? Tools, IReadOnlyList<string> ToolNotes)>
        BuildPartsAsync(
            ShortTermGoal goal, StepRecorder stepRecorder,
            CancellationToken cancellationToken)
    {
        var workRoot = _settings.ResolvedWorkRoot;
        IList<AITool>? tools = null;
        var toolNotes = new List<string>();

        // ファイル基本ツールは常備装備として、スキル有無にかかわらず常に渡す。
        // CLI ツールはスキルが宣言したものだけを渡す（検証NGは渡さず注意書きを残す）。
        // ツール呼び出しは StepRecorder でトレースし、実行結果に載せて試行記録へ残す。
        var skill = FindSkill(goal.SkillName);
        var fileTools = FrameworkWorkspace.CreateScopedFileTools(
            _settings.ResolvedWorkFolders, workRoot,
            _settings.ResolvedFrameworksRoot, _framework);
        var includedCliToolIds = new List<string>();
        var built = ExecuteToolBuilder.Build(
            skill?.Tools ?? Array.Empty<string>(), fileTools, _toolSetup, toolNotes,
            includedCliToolIds, stepRecorder);
        // 共有ナレッジの書き込みツールは常備装備として渡す（気付いた環境の事実や
        // 一般化できる教訓を残すため。ステップトレースにも記録される）
        var toolList = built.ToList();
        toolList.AddRange(KnowledgeToolBuilder.Build(
            _knowledge, KnowledgeRole.Worker, stepRecorder));
        // 枠組みメモの追記ツールも常備装備として渡す（記録目的の作業ログ・
        // 中間メモをファイル量産せず枠組みの状態へ残すため。Issue #44）
        toolList.AddRange(FrameworkNoteToolBuilder.Build(
            _framework, "ワーカー", stepRecorder));
        tools = toolList;
        var hasCliTools = toolList.OfType<AIFunction>()
            .Any(f => f.Name.StartsWith("tool_", StringComparison.Ordinal));

        // スキルが指定されていれば、そのスキル本文（手順）を指示に含める（段階的開示の2段目）。
        string? skillBody = null;
        if (skill is not null)
        {
            skillBody = await SkillLoader.LoadBodyOnlyAsync(skill, cancellationToken);
            TimingScope.AddInstructionPart("スキル本文", skillBody.Length);
        }
        else if (!string.IsNullOrWhiteSpace(goal.SkillName))
        {
            toolNotes.Add($"指定スキル '{goal.SkillName}' が見つかりませんでした。ファイルツールのみで実行します。");
        }

        // ツール基準スキル: 実際に渡されたCLIツールについてだけ、そのツールの
        // 使い方（ツールスキル本文）を指示へ追加する（許可外・未配置の分は載らない）。
        var toolSkillBodies = new List<(string ToolId, string Body)>();
        foreach (var toolId in includedCliToolIds)
        {
            var toolSkillBody = await ToolSkillLoader.LoadBodyOnlyAsync(
                _settings.ResolvedSkillsRoot, toolId, cancellationToken);
            if (toolSkillBody is not null)
            {
                TimingScope.AddInstructionPart("ツールスキル本文", toolSkillBody.Length);
                toolSkillBodies.Add((toolId, toolSkillBody));
            }
        }

        var instructions = WorkerPrompts.ComposeInstructions(
            hasCliTools, skill?.Name, skillBody, toolSkillBodies);
        return (instructions, tools, toolNotes);
    }

}
