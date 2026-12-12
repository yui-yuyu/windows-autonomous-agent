using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine;

/// <summary>
/// 短期ゴール候補（貢献／成果物／検証基準／予算をセットで持つ）。
/// RoadmapStepId は、この候補が前進させるロードマップステップの Id。
/// ロードマップが無い場合やモデルが返さなかった場合は null で、
/// エンジンが現在のステップへフォールバックする。
/// </summary>
public sealed record ShortTermGoalProposal(
    string Title,
    string Rationale,
    string ExpectedArtifact,
    IReadOnlyList<string> Criteria,
    int BudgetSteps,
    string? SkillName = null,
    string? RoadmapStepId = null);

/// <summary>
/// 短期ゴール候補の提案結果。消費したトークン量も一緒に返す。
/// 現状把握の過程で長期ゴール自体の変更が必要と判断した場合は、変更提案も一緒に返せる
/// （長期ゴールの変更は確認型事項であり、報告に載って上司役の承認待ちになる）。
/// RoadmapRevision は、成果物や現状を見てロードマップ自体の見直しが必要と判断した場合の
/// 改訂案。軽微な改訂（未着手ステップの完了条件の具体化、ステップの分割・追加、
/// 未着手ステップの順序変更）はエンジンが理由つきで自律適用し、完了済みステップの
/// 変更、進行中ステップの完了条件の変更（作業の途中で物差しを変えないため）、
/// 長期ゴールの完了条件の変更を含むものは適用せず、長期ゴール変更提案として
/// 確認待ちフローへ回す（分類と適用はエンジン側の責務）。
/// </summary>
public sealed record ProposalsResult(
    IReadOnlyList<ShortTermGoalProposal> Proposals,
    TokenUsage Usage,
    string? LongTermGoalChangeProposal = null,
    string? ProposedGoalTitle = null,
    string? ProposedGoalDescription = null,
    RoadmapRevisionProposal? RoadmapRevision = null);

/// <summary>ロードマップ改訂の変更種別。</summary>
public enum RoadmapRevisionKind
{
    /// <summary>未完了ステップの完了条件を具体化する（進行中ステップは自動適用しない）。</summary>
    RefineCriteria,
    /// <summary>未完了ステップを複数のステップへ分割する。</summary>
    SplitStep,
    /// <summary>新しいステップを追加する。</summary>
    AddStep,
    /// <summary>ステップの順序を変更する（完了済みステップの位置は変えない範囲で）。</summary>
    ReorderSteps,
    /// <summary>完了済みステップの変更（自律適用しない）。</summary>
    ChangeCompletedStep,
    /// <summary>長期ゴールの完了条件の変更（自律適用しない）。</summary>
    ChangeGoalCriteria,
}

/// <summary>改訂で新設されるステップの下書き。</summary>
public sealed record RoadmapStepDraft(
    string Title,
    IReadOnlyList<string> CompletionCriteria);

/// <summary>
/// ロードマップ改訂の変更1件。
/// StepId は対象ステップ（AddStep では挿入位置の直前のステップ。null なら末尾へ追加）。
/// CompletionCriteria は RefineCriteria の新しい完了条件。
/// NewSteps は SplitStep の分割先／AddStep の追加ステップ。
/// StepOrder は ReorderSteps の変更後のステップ Id の並び（全ステップ分）。
/// </summary>
public sealed record RoadmapStepRevision(
    RoadmapRevisionKind Kind,
    string? StepId = null,
    IReadOnlyList<string>? CompletionCriteria = null,
    IReadOnlyList<RoadmapStepDraft>? NewSteps = null,
    IReadOnlyList<string>? StepOrder = null);

/// <summary>
/// ロードマップ改訂案。理由と変更の集合。自律適用できるかどうかはエンジンが
/// 変更内容とステップの現在状態から分類する（申告だけでは決めない）。
/// </summary>
public sealed record RoadmapRevisionProposal(
    string Reason,
    IReadOnlyList<RoadmapStepRevision> Revisions);

/// <summary>
/// 実行結果。生出力は文脈に入れず、要約と証拠参照だけを返す前提。
/// Steps は Execute 中のツール呼び出しトレース（ワーカーの動き）で、エンジンが
/// 試行記録（CycleAttempt）へ移して保存する。トレースを持たない実装では null。
/// InfeasibleCriteria は、実行冒頭でワーカーが「与えられたツールでは満たせない」と
/// 申告した検証基準（Issue #27）。申告がある場合、そのターンは作業ではなく申告であり、
/// エンジンがプランナーの判断（基準修正／スキル変更／却下）を仰いでから実行し直す。
/// 申告が効くのは実行冒頭（検証フィードバック無しの初回実行）だけであり、
/// 検証リトライ中の基準緩和には使えない（エンジン側で弾く）。
/// </summary>
public sealed record ExecutionResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> Evidence,
    TokenUsage Usage,
    IReadOnlyList<AttemptStep>? Steps = null,
    IReadOnlyList<CriteriaInfeasibilityDeclaration>? InfeasibleCriteria = null);

/// <summary>
/// 実現可能性の申告に対するプランナーの判断結果（Issue #27）。
/// RevisedCriteria は Decision が RevisedCriteria のときの修正後の検証基準一式、
/// NewSkillName は Decision が ChangedSkill のときの変更後のスキル名
/// （null は「スキル無し＝ファイル基本ツールのみ」への変更を表す）。
/// </summary>
public sealed record CriteriaFeasibilityJudgment(
    CriteriaFeasibilityDecision Decision,
    string Reason,
    TokenUsage Usage,
    IReadOnlyList<string>? RevisedCriteria = null,
    string? NewSkillName = null);

/// <summary>
/// 自己検証の判定。実行とは別セッションで「基準と証拠だけ」から判定させる想定。
/// 検証者は「判定だけの役」であり、合否に使うのは基準ごとの構造化判定（Items）だけ。
/// Opinions（基準を超える改善提案＝参考意見）と Ambiguities（基準自体の曖昧さ）は
/// 判定とは分離して保持し、報告には残すが、改善リトライの指示には Opinions を
/// 決して含めない。Notes は Items 等から組み立てた要約文（表示・ログ・プランナー
/// 報告用）で、構造化が無い実装（Dummy 等）では自由文の判定メモが入る。
/// </summary>
public sealed record VerificationResult(
    bool Passed,
    string Notes,
    TokenUsage Usage,
    IReadOnlyList<VerificationItem>? Items = null,
    IReadOnlyList<string>? Opinions = null,
    IReadOnlyList<string>? Ambiguities = null)
{
    /// <summary>
    /// 改善リトライへ渡す指示を組み立てる。「満たさない／確認できない」項目の
    /// 不足分だけから作り、参考意見は含めない。構造化判定が無い場合は Notes に倒す。
    /// </summary>
    public string BuildRetryFeedback() => VerificationText.BuildRetryFeedback(Items, Notes);
}

/// <summary>
/// 改善リトライの上限まで行っても検証が不合格だった場合に、上司役へ出す
/// 「提案形式」の材料。残る論点と推奨案を分けて持つ（確認事項の文面はエンジンが組み立てる）。
/// </summary>
public sealed record EscalationSummaryResult(
    string RemainingIssues,
    string Recommendation,
    TokenUsage Usage);

/// <summary>
/// ロードマップ生成の結果。ロードマップ本体と、長期ゴール自体の完了条件
/// （達成の定義）を併せて返す。エンジンが状態へ保存する。
/// </summary>
public sealed record RoadmapCreationResult(
    Roadmap Roadmap,
    IReadOnlyList<string> GoalCompletionCriteria,
    TokenUsage Usage);

/// <summary>ロードマップのステップ1件分の評価（状態と根拠）。</summary>
public sealed record RoadmapStepEvaluation(
    string StepId,
    RoadmapStepStatus Status,
    string Rationale);

/// <summary>
/// ロードマップ評価の結果。ステップごとの状態評価と、長期ゴールの達成可否。
/// RevisionNote はロードマップ自体の組み替えが必要と判断した場合の申し送り
/// （エンジンが教訓へ残す。自動で組み替えることはしない）。
/// </summary>
public sealed record RoadmapEvaluationResult(
    IReadOnlyList<RoadmapStepEvaluation> StepEvaluations,
    bool LongTermGoalAchieved,
    string Notes,
    TokenUsage Usage,
    string? RevisionNote = null);

/// <summary>
/// 継続セッション（プランナー／ワーカー／窓口）の呼び出し中に文脈圧縮
/// （要約圧縮）が発動したことの通知。SummaryInputTokens は要約生成呼び出しの
/// 入力トークン数（≒圧縮前の履歴量）、PostCompactionInputTokens は圧縮後最初の
/// 本体呼び出しの入力トークン数（≒圧縮後の履歴量）。取得できない場合は null。
/// </summary>
public sealed record CompactionDetectedInfo(
    CompactionRole Role,
    long? SummaryInputTokens,
    long? PostCompactionInputTokens);

/// <summary>
/// 窓口エージェント（Phase C）の応答。表示する返答文と、解釈結果を分けて持つ。
/// 状態への作用（確認応答・上司指示・中止など）は、窓口セッションの関数ツール
/// （IFrontDeskActions ブリッジ）経由で行われるため、通常このレコードで運ぶのは
/// 返答文とトークン使用量だけになる。ResponseAction／SupervisorInstruction は、
/// ツールブリッジを持たない実装（Dummy のフォールバック）のための予備フィールド。
/// </summary>
public sealed record FrontDeskReply(
    string Text,
    TokenUsage Usage,
    SupervisorResponseKind? ResponseAction = null,
    string? ResponseNote = null,
    string? SupervisorInstruction = null);

/// <summary>
/// ナレッジ整理役の実行結果。Summary は実施内容の要約（統合・失効・分割・矛盾指摘）。
/// 変更の実体は KnowledgeStore 経由で更新履歴に記録される。
/// </summary>
public sealed record KnowledgeCurationResult(
    string Summary,
    TokenUsage Usage);

/// <summary>
/// LLM／エージェント実行の境界。次段階で Microsoft Agent Framework 実装に差し替える。
/// 検証は実行と分離した呼び出しにし、基準の事後緩和を構造的に防ぐ。
/// </summary>
public interface IAgentRunner
{
    /// <summary>
    /// Execute 中にツール呼び出しが1件記録されるたびに発火する（画面のライブ更新用）。
    /// トレースを持たない実装では発火しなくてよい。発火は任意であり、購読側の例外で
    /// 実行を止めないよう、実装側は安全に発火すること。
    /// </summary>
    event Action<AttemptStep>? StepRecorded;

    /// <summary>
    /// API 呼び出しが1回終わるたびに、その呼び出しのトークン使用量で発火する
    /// （画面のライブ更新用）。API を呼ばない実装では発火しなくてよい。
    /// </summary>
    event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>
    /// 継続セッションの呼び出し中に文脈圧縮（要約圧縮）が発動したときに発火する
    /// （圧縮の可視化用）。検出の仕組みを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<CompactionDetectedInfo>? CompactionDetected
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 役割へ共有ナレッジが配布されたときに発火する（可視化用。Issue #25）。
    /// エンジンがフェーズ記録へ「渡したナレッジ分類」として残し、画面にも流す。
    /// ナレッジを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<KnowledgeDistributionInfo>? KnowledgeDistributed
    {
        add { }
        remove { }
    }

    /// <summary>
    /// 窓口エージェントが枠組みツール（add_goal 等）やナレッジツールを
    /// 呼び出したときに発火する（窓口チャットのライブ更新用。Issue #28）。
    /// 応答完了を待たず、呼び出しの開始時点で発火すること。購読側の例外で
    /// ツール呼び出しを止めないよう、実装側は安全に発火すること。
    /// 窓口ツールを持たない実装では発火しなくてよい。
    /// </summary>
    event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled
    {
        add { }
        remove { }
    }

    /// <summary>
    /// ナレッジ整理役を起動し、全ナレッジ＋目次を読んで重複の統合・古い記述の失効・
    /// 肥大した分類の分割・矛盾の指摘を行う。変更は更新履歴に記録され、
    /// 人間が後から戻せる。v1 は画面からの手動トリガーのみ（定期実行はしない）。
    /// </summary>
    Task<KnowledgeCurationResult> CurateKnowledgeAsync(CancellationToken cancellationToken)
        => Task.FromResult(new KnowledgeCurationResult(
            "この実装ではナレッジ整理は行われません。", TokenUsage.Zero));

    /// <summary>
    /// 長期ゴールをステップ列へ分解したロードマップと、長期ゴールの完了条件を作る。
    /// 長期ゴールが有効でロードマップが無い（または陳腐化した）場合にエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapCreationResult> CreateRoadmapAsync(
        GoalFramework framework, CancellationToken cancellationToken);

    /// <summary>
    /// 直近のサイクル報告と証拠から、ロードマップのステップ状態と長期ゴールの
    /// 達成可否を評価する。サイクルの振り返り（Updating）でエンジンが呼ぶ。
    /// </summary>
    Task<RoadmapEvaluationResult> EvaluateRoadmapAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken);

    /// <summary>枠組みの現状（長期ゴール・目的・ロードマップ・進捗）から短期ゴール候補を複数提案する。</summary>
    Task<ProposalsResult> ProposeShortTermGoalsAsync(
        GoalFramework framework, CancellationToken cancellationToken);

    /// <summary>
    /// 1サイクルの結果（短期ゴールの完了内容・証拠・検証結果・ステップ評価の要約）を
    /// プランナーへ「報告」として投入し、次の提案の前に文脈へ蓄積させる。
    /// プランナーが継続セッションを持つ実装（MAF）では文脈に残り、次回以降の提案・
    /// 評価が過去の結果と成果物を踏まえたものになる。継続文脈を持たない実装では
    /// 何もせず TokenUsage.Zero を返してよい。戻り値は消費トークン量。
    /// </summary>
    Task<TokenUsage> ReportCycleResultAsync(
        GoalFramework framework, CycleReport report, CancellationToken cancellationToken);

    /// <summary>
    /// 短期ゴールを実行する（中位ループの内側）。
    /// verificationFeedback が渡された場合は、前回の検証で不合格になった基準の
    /// 「不足分」だけから組み立てた改善指示であり（検証者の参考意見は含まない）、
    /// その不足分を基準の範囲内で解消するよう改善して再実行する（検証基準自体は変わらない）。
    /// 継続セッションを持つ実装では、同じ短期ゴールの再試行（改善リトライと
    /// 上司応答の「やり直し」）は前回の作業文脈を引き継いで再開してよい
    /// （読み直しや再抽出の繰り返しを避けるため）。ゴールが変われば文脈は引き継がない。
    /// </summary>
    Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? verificationFeedback,
        CancellationToken cancellationToken);

    /// <summary>
    /// 実現可能性の申告が却下された後の再実行など、実行冒頭に添える指示つきで実行する
    /// （Issue #27）。feasibilityDirective は、申告へのプランナーの判断（却下の理由など）を
    /// ワーカーへ伝える文面。既定実装は指示を無視して通常の実行へ倒すため、
    /// 指示を文脈へ載せたい実装だけが上書きする。
    /// </summary>
    Task<ExecutionResult> ExecuteAsync(
        GoalFramework framework, ShortTermGoal goal, string? verificationFeedback,
        string? feasibilityDirective, CancellationToken cancellationToken)
        => ExecuteAsync(framework, goal, verificationFeedback, cancellationToken);

    /// <summary>
    /// ワーカーの実現可能性の申告（与えられたツールでは満たせない検証基準）について、
    /// プランナーが判断する（Issue #27）。判断は「基準を修正する／スキル（ツール）を
    /// 追加・変更する／申告を退けてそのまま実行させる」のいずれか。自己申告を
    /// 鵜呑みにせず、基準が本当にツールで実現できないのか、作業の工夫で満たせるのかを
    /// 見分ける。基準修正は作業開始前の是正であり、目的やロードマップステップの
    /// 完了条件そのものを緩めるものではない。既定実装は申告を退ける（安全側）。
    /// </summary>
    Task<CriteriaFeasibilityJudgment> JudgeCriteriaFeasibilityAsync(
        GoalFramework framework, ShortTermGoal goal,
        IReadOnlyList<CriteriaInfeasibilityDeclaration> declarations,
        CancellationToken cancellationToken)
        => Task.FromResult(new CriteriaFeasibilityJudgment(
            CriteriaFeasibilityDecision.Rejected,
            "この実装では実現可能性の判断を行わないため、申告を退けてそのまま実行させます。",
            TokenUsage.Zero));

    /// <summary>
    /// 実行前に固定された検証基準と証拠で合否を判定する。枠組みの目的も文脈として
    /// 渡し、成果物が目的から大きくずれていないかの判定材料にする（合否の物差しは
    /// 基準のまま）。
    /// </summary>
    Task<VerificationResult> VerifyAsync(
        GoalFramework framework, ShortTermGoal goal, ExecutionResult result,
        CancellationToken cancellationToken);

    /// <summary>
    /// ワーカーの継続セッションを破棄する（Issue #29 で枠組み単位の継続へ変更）。
    /// ワーカー文脈は短期ゴールをまたいで維持されるため、検証合格や確認応答で
    /// ゴールが閉じても破棄しない。破棄するのは枠組みのアーカイブ時で、
    /// その場合は goalId に null を渡して枠組みのセッション全体を破棄する。
    /// goalId を指定した場合は、そのゴールに紐づくセッションだけを破棄する
    /// （別のゴールの文脈は触らない）。長期ゴールの版が上がった場合は、
    /// セッションの紐づけ（枠組み＋版）不一致として実行側で作り直される。
    /// 継続セッションを持たない実装では何もしなくてよい。
    /// </summary>
    Task DiscardWorkerSessionAsync(
        string frameworkId, string? goalId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// 実行の中止時に、その枠組みのワーカーセッションをメモリ上だけ無効化する
    /// （Issue #29）。中断されたターンは履歴が中途半端になりうるため、次回は
    /// 最後に保存できた状態から復元し直す。保存ファイルは消さない。
    /// 継続セッションを持たない実装では何もしなくてよい。
    /// </summary>
    Task InvalidateWorkerSessionAsync(
        string frameworkId, CancellationToken cancellationToken = default)
        => Task.CompletedTask;

    /// <summary>
    /// 改善リトライ上限まで不合格だった場合に、試行履歴から「残る論点」と「推奨案」を作る。
    /// 上司役への確認は質問形式ではなく、この提案形式で出す。
    /// </summary>
    Task<EscalationSummaryResult> SummarizeEscalationAsync(
        GoalFramework framework, ShortTermGoal goal, IReadOnlyList<CycleAttempt> attempts,
        CancellationToken cancellationToken);

    /// <summary>
    /// 窓口エージェント（Phase C）と1ターン会話する。呼び出し側（FrontDeskService）が
    /// 状態スナップショットの材料として AgentState と現在のフェーズを渡し、窓口は
    /// それを根拠に現況へ答える。状態への作用は窓口セッションの関数ツール
    /// （IFrontDeskActions ブリッジ）経由でのみ行い、エンジン／状態ストアを通る。
    /// </summary>
    Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        CancellationToken cancellationToken);

    /// <summary>
    /// 上司役の自由文の指示を、その枠組みのプランナーへ投入し、文脈へ蓄積させる
    /// （サイクル結果報告と同じ流儀）。指示の正本は状態ストア側
    /// （GoalFramework.SupervisorInstructions）にあり、継続文脈を持たない実装では
    /// 何もせず TokenUsage.Zero を返してよい。戻り値は消費トークン量。
    /// </summary>
    Task<TokenUsage> ReportSupervisorInstructionAsync(
        GoalFramework framework, SupervisorInstruction instruction, CancellationToken cancellationToken);
}
