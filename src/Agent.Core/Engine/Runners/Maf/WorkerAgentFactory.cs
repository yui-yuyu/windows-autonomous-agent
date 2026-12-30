using Agent.Core.Engine.Runners.Maf.Sessions;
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
/// ワーカー用エージェントの生成と、ワーカーの文面の組み立て
/// （Issue #53 続き）。エージェント指示文の合成（土台＋ツール注意書き＋
/// スキル本文＋ツールスキル本文）と、kind で切り替わるターンプロンプト
/// （フル／継続／次ゴール）はここが担い、WorkerRunner は材料を渡して
/// 受け取るだけにする。kind で切り替わるのはターンプロンプトだけで、
/// エージェント指示文は kind をまたいで再利用される。
/// インスタンスは枠組みごとに、組み立て側（レジストリのファクトリ）が
/// セッションと一緒に作り、同じ実体を WorkerSession と WorkerRunner の
/// 両方へ注入する。
/// </summary>
internal sealed class WorkerAgentFactory
{
    private readonly MafAgentRuntime _runtime;
    private readonly GoalFramework _framework;

    private const string ExecuteInstructions =
    """
    あなたは自律エージェントの実行担当です。与えられた短期ゴールを実行し、
    結果を報告します。
    """ + SharedPrompts.JsonOnly + """

    形式: {"succeeded":true,"summary":"実行内容の要約","evidence":["成果物のパスや数値などの所在"]}
    evidence には成果物の所在（ファイルパス、件数、ログ参照）を具体的に挙げる
    （方向確認とステップ評価の材料になる）。
    """ + SharedPrompts.DeliveryPremise + """
    伝える内容を summary と成果物として用意すればあなたの仕事は完了で、報告と
    プランナーの申し送りが配達で依頼者へ届く。送信できないことを理由に
    作業を繰り返したり実現可能性の申告をしたりしない。
    完了の判断: 検証基準はない。完了前に自分の作業を目的と狙いに照らして
    自己確認し、品質の確認と修正も作業の中で済ませる。検証者は方向の
    逸脱だけを確認し、品質の合否は判定しない。
    メモの規律: 記録目的の作業ログや中間メモはファイルを作らず
    framework_note_append で枠組みメモへ直接残す。棚卸し結果など後続で
    再利用する情報や判断の経緯は短く書く。成果物ファイルは目的で
    「要る」のときだけファイルに書き出す（メモは成果物の代わりではない）。
    不要なときはファイルを作らず、結果（一覧・数値・結論）を summary に
    含める。証拠は成果物で足りる場合は
    証拠用メモを作らず、記録が不要な単純な作業ではメモを書かなくてよい。
    文脈は短期ゴールをまたいで維持されるため、現状把握メモを作り直す
    必要はない。
    実現可能性: 作業前に、期待する成果物が与えられたツールで実現できるか
    確認する。どう工夫しても実現できない場合は作業を始めず、申告だけを返す。
    形式: {"succeeded":false,"summary":"実現可能性の申告","evidence":[],"infeasibleGoal":[{"target":"実現できない点","reason":"なぜツールでは実現できないのか"}]}
    申告はプランナーが判断し、ゴール修正・スキル変更・却下のいずれかで
    返ってくる。単に面倒・時間がかかる理由では申告しない。申告が効くのは
    実行冒頭だけであり、途中のゴール緩和には使えない。プランナーの判断が
    指示として渡されたら、それに従って実行する。
    """ + SharedPrompts.KnowledgeGuidance + "\n" + SharedPrompts.ArtifactFileGuidance + """
    作業中に気付いた環境の事実（ツールの癖、ファイルの置き場所や形式など）や
    手続きのコツも同様に残す。「環境」分類は検証者にも渡るため、自分の作業の
    自己評価や推論過程は書かない。
    """;

    internal const string CompactionMarker = "実行担当の作業履歴を";

    /// <summary>ワーカーの文脈圧縮で使う要約プロンプト。短期ゴールをまたいで必要な事実を残す。</summary>
    private const string SummarizationPrompt = """
    これまでの実行担当の作業履歴を、現在の短期ゴールの残りの作業と、続く短期ゴールでも
    必要な情報が失われないよう要約してください。対象ファイルの棚卸し結果、読み込んだ
    ファイルの要点、作成・変更した成果物とその状態（ファイルパスを含む）、完了した短期
    ゴールとその結果、方向確認で指摘された逸脱と対応状況、ツールの癖や制約、残りの作業は
    具体的に残してください。冗長な逐語の再掲は避け、事実関係を保って簡潔にまとめてください。
    """;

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
    /// （要約圧縮）付き。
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
            Name = AgentNames.Worker,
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
                _runtime.CreateCompactionProvider(chatClient, SummarizationPrompt),
            },
        };
        return (chatClient.AsAIAgent(options), toolNotes);
    }

    /// <summary>
    /// ワーカーの指示とツール一式を組み立てる。
    /// 構成はゴールから決定的に決まる（スキル名はゴールに付き、ツール台帳は
    /// 起動時に確定）ため、継続セッションではゴールごとに1回だけ組み立てる。
    /// </summary>
    private async Task<(string Instructions, IList<AITool>? Tools, IReadOnlyList<string> ToolNotes)>
        BuildPartsAsync(
            ShortTermGoal goal, StepRecorder stepRecorder,
            CancellationToken cancellationToken)
    {
        var workRoot = _runtime.Settings.ResolvedWorkRoot;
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
                _runtime.Settings.ResolvedSkillsRoot, toolId, cancellationToken);
            if (toolSkillBody is not null)
            {
                TimingScope.AddInstructionPart("ツールスキル本文", toolSkillBody.Length);
                toolSkillBodies.Add((toolId, toolSkillBody));
            }
        }

        var instructions = ComposeInstructions(
            hasCliTools, skill?.Name, skillBody, toolSkillBodies);
        return (instructions, tools, toolNotes);
    }

    /// <summary>
    /// ワーカーのエージェント指示文を合成する。土台の指示文に、ツール構成に
    /// 応じた注意書き、スキル本文、実際に渡されたCLIツールのツールスキル本文を
    /// 追記する。kind（新規／同一ゴール継続／次ゴール）はターンプロンプト側の
    /// 区別であり、エージェント指示文は kind で変えない（エージェントは kind を
    /// またいで再利用されるため）。
    /// </summary>
    private static string ComposeInstructions(
        bool hasCliTools, string? skillName, string? skillBody,
        IReadOnlyList<(string ToolId, string Body)> toolSkillBodies)
    {
        var instructions = ExecuteInstructions;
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

        if (skillName is not null && skillBody is not null)
        {
            instructions += $"""

                ## 適用スキル: {skillName}
                以下のスキル手順に従って作業してください。
                {skillBody}
                """;
        }
        foreach (var toolSkill in toolSkillBodies)
        {
            instructions += $"""

                ## ツールスキル: {toolSkill.ToolId}
                {toolSkill.Body}
                """;
        }
        return instructions;
    }

    /// <summary>
    /// ターンごとのプロンプトを、セッション種別（kind）で切り替えて組み立てる。
    /// 新規はフルプロンプト、同じ短期ゴールの継続は継続メッセージ、次の
    /// 短期ゴールは文脈引き継ぎを前提にした提示メッセージ。エージェント指示文
    /// そのものは kind で変えず、切り替わるのはこのターンプロンプトだけ。
    /// </summary>
    internal string BuildTurnPrompt(
        WorkerSessionKind kind, ShortTermGoal goal,
        IReadOnlyList<string> toolNotes, string knowledgeSection,
        string? feasibilityDirective) => kind switch
    {
        WorkerSessionKind.New => BuildFullTurnPrompt(
            goal, toolNotes, knowledgeSection, feasibilityDirective),
        WorkerSessionKind.SameGoal => BuildContinuationTurnPrompt(
            goal, knowledgeSection, feasibilityDirective),
        _ => BuildNextGoalTurnPrompt(
            goal, toolNotes, knowledgeSection, feasibilityDirective),
    };

    private string BuildFullTurnPrompt(
        ShortTermGoal goal, IReadOnlyList<string> toolNotes,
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
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, _framework)}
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
    private static string BuildContinuationTurnPrompt(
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
    private string BuildNextGoalTurnPrompt(
        ShortTermGoal goal, IReadOnlyList<string> toolNotes,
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
            - 長期ゴール: 『{_framework.Goal.Title}』
            {MafPromptSections.PurposeSection(_runtime.Settings, _framework)}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}（履歴内の旧いスキルの記述よりこちらを優先してください）
            - 予算ステップ数: {goal.BudgetSteps}
            {_runtime.Settings.ResolvedWorkFolders.PromptLine()}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            作業が終わったら、結果を所定のJSON形式で返してください。
            """, knowledgeSection);
}
