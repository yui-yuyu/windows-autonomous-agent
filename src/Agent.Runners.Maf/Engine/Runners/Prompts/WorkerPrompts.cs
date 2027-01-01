using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Models;

/// <summary>
/// ワーカーの指示文とターンプロンプト（Issue #53 続き）。文面は他の役割と
/// 同じく Prompts 配下のクラスで管理する。材料（スキル本文、目的の節、
/// 対象フォルダ行、共有ナレッジの節など）は呼び出し側（WorkerAgentFactory /
/// WorkerRunner）が集めて渡し、ここは文面の組み立てだけを行う。
/// kind（新規／同一ゴール継続／次ゴール）で切り替わるのはターンプロンプト
/// だけで、エージェント指示文は kind で変えない。
/// </summary>
namespace Agent.Core.Engine.Runners.Prompts;

internal static class WorkerPrompts
{
    /// <summary>ワーカーのエージェント指示文の土台（ツール注意書きとスキル本文は合成時に追記）。</summary>
    internal const string ExecuteInstructions =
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
    internal const string SummarizationPrompt = """
    これまでの実行担当の作業履歴を、現在の短期ゴールの残りの作業と、続く短期ゴールでも
    必要な情報が失われないよう要約してください。対象ファイルの棚卸し結果、読み込んだ
    ファイルの要点、作成・変更した成果物とその状態（ファイルパスを含む）、完了した短期
    ゴールとその結果、方向確認で指摘された逸脱と対応状況、ツールの癖や制約、残りの作業は
    具体的に残してください。冗長な逐語の再掲は避け、事実関係を保って簡潔にまとめてください。
    """;

    /// <summary>
    /// ワーカーのエージェント指示文を合成する。土台の指示文に、ツール構成に
    /// 応じた注意書き、スキル本文、実際に渡されたCLIツールのツールスキル本文を
    /// 追記する。kind（新規／同一ゴール継続／次ゴール）はターンプロンプト側の
    /// 区別であり、エージェント指示文は kind で変えない（エージェントは kind を
    /// またいで再利用されるため）。
    /// </summary>
    internal static string ComposeInstructions(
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

    internal static string BuildFullTurnPrompt(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<string> toolNotes, string purposeSection,
        string workFoldersLine, string knowledgeSection,
        string? feasibilityDirective = null) =>
        WithKnowledge($"""
            次の短期ゴールを実行してください。成果物は目的に沿う形にし、非ゴールに
            踏み込まないでください。作業が終わったら、完了前に自分の作業を目的と
            狙いに照らして自己確認し、品質の確認と修正も作業の中で済ませてください
            （後段の検証者は方向の逸脱だけを確認し、品質の合否は判定しません）。
            {(string.IsNullOrWhiteSpace(feasibilityDirective) ? string.Empty : $"""
            - ゴールの実現可能性に関する指示（プランナーの判断）:
            {feasibilityDirective}
            """)}
            - 長期ゴール: 『{framework.Goal.Title}』
            {purposeSection}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 使うスキル: {goal.SkillName ?? "（指定なし）"}
            - 予算ステップ数: {goal.BudgetSteps}
            {workFoldersLine}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            """, knowledgeSection);

    /// <summary>
    /// ワーカーの同一ゴール継続ターン用メッセージ。前回の作業内容・読み込んだ
    /// ファイル・成果物はセッションの文脈に残っている前提で、やり直しや
    /// 実現可能性の判断だけを伝える。読み直しや再抽出を繰り返させないことも
    /// 明記する。実現可能性の判断後は、履歴内の旧ゴール・旧スキルと矛盾しないよう
    /// 現在のゴールとスキルを明示する（Issue #29）。
    /// </summary>
    internal static string BuildContinuationTurnPrompt(
        ShortTermGoal goal, string knowledgeSection,
        string? feasibilityDirective = null) =>
        WithKnowledge(!string.IsNullOrWhiteSpace(feasibilityDirective)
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
    internal static string BuildNextGoalTurnPrompt(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<string> toolNotes, string purposeSection,
        string workFoldersLine, string knowledgeSection,
        string? feasibilityDirective = null) =>
        WithKnowledge($"""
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
            {purposeSection}
            - 件名: {goal.Title}
            - 狙い: {goal.Rationale}
            - 期待する成果物: {goal.ExpectedArtifact}
            - 現在のスキル: {goal.SkillName ?? "（指定なし。ファイル基本ツールのみ）"}（履歴内の旧いスキルの記述よりこちらを優先してください）
            - 予算ステップ数: {goal.BudgetSteps}
            {workFoldersLine}
            {(toolNotes.Count == 0 ? string.Empty : "- ツールに関する注意:\n" + string.Join("\n", toolNotes.Select(n => $"  - {n}")))}
            作業が終わったら、結果を所定のJSON形式で返してください。
            """, knowledgeSection);

    /// <summary>プロンプト本文へ共有ナレッジの節を添える（節が空なら本文のまま）。</summary>
    private static string WithKnowledge(string body, string knowledgeSection) =>
        string.IsNullOrWhiteSpace(knowledgeSection)
            ? body
            : body + "\n\n" + knowledgeSection;
}
