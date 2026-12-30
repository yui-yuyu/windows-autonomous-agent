using Agent.Core.Models;

namespace Agent.Core.Engine.FrontDesk;

/// <summary>
/// 窓口エージェントが「長期ゴールの枠組み」へ作用するためのツールブリッジ。
/// 窓口セッションの関数ツール（get_status／list_goals／add_goal／switch_goal／
/// archive_goal／update_goal_purpose／inject_directive／cancel_current_activity／pause_framework／
/// resume_framework／respond_attention）はこのインターフェース越しにだけ状態へ
/// 作用し、実装側はすべての作用をエンジン／状態ストア経由で行う
/// （窓口が状態を直接書き換えることはない）。
/// 既存の作用系（指示・中止・一時停止／再開・確認応答）はアクティブな枠組みに
/// 作用する。各メソッドは、ツール結果としてモデルへ返す短い結果文を返す。
/// </summary>
public interface IFrontDeskActions
{
    /// <summary>現在の状態スナップショットを取得する（読み取り専用）。</summary>
    Task<string> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>登録簿の枠組み一覧を取得する（読み取り専用）。</summary>
    Task<string> ListGoalsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 枠組みの実施内容（直近のサイクル報告の要約: 完了内容・成果物の所在・
    /// 次にやること）を取得する（読み取り専用。Issue #33）。
    /// 対象は Id／タイトル指定、未指定ならアクティブな枠組み。
    /// 画面はデバッグ・観測用であり、窓口はこれで実施内容を知る。
    /// </summary>
    Task<string> GetFrameworkReportAsync(
        string? frameworkIdOrTitle, CancellationToken cancellationToken);

    /// <summary>
    /// 新しい長期ゴールの枠組みを登録する。目的は窓口が深掘りで聞き取った内容を
    /// 構造化して渡す。作業中の枠組みが無ければ登録した枠組みが動き出し、
    /// 作業中があれば下書きとして積まれる。
    /// </summary>
    Task<string> AddGoalAsync(
        string title, string? description, GoalPurpose purpose,
        CancellationToken cancellationToken);

    /// <summary>
    /// 既存の枠組みを再開・版上げする（Issue #35）。同じ対象の続き・追加調査は
    /// 新しい枠組みを作らず、同じ枠組みで長期ゴールを v+1 にして目的・文脈・
    /// 成果物を引き継ぐ。達成済み・アーカイブ済みでも再開できる。
    /// </summary>
    Task<string> ReopenGoalAsync(
        string frameworkIdOrTitle, string? newTitle, string? newDescription,
        string? reason, GoalPurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// 親枠組みから派生した新しい枠組みを登録する（Issue #35）。
    /// 目的は別だが素材が共通する依頼向け。親の報告要約と作業フォルダ
    /// （読み取り専用）を引き継ぐ。
    /// </summary>
    Task<string> DeriveGoalAsync(
        string parentFrameworkIdOrTitle, string title, string? description,
        GoalPurpose purpose, CancellationToken cancellationToken);

    /// <summary>
    /// アクティブな枠組みを切り替える（Id またはタイトルで指定）。
    /// 実行中の作業がある場合は中止してから切り替える。
    /// </summary>
    Task<string> SwitchGoalAsync(string frameworkIdOrTitle, CancellationToken cancellationToken);

    /// <summary>達成／中止した枠組みをアーカイブする（Id またはタイトルで指定）。</summary>
    Task<string> ArchiveGoalAsync(string frameworkIdOrTitle, CancellationToken cancellationToken);

    /// <summary>
    /// 既存の枠組みの目的を部分更新する。対象は Id／タイトル指定、未指定なら
    /// アクティブな枠組み。目的が空／不足している枠組みへ、後から深掘りした
    /// 内容を記録するための口で、値のある項目だけを上書きし既存の記録は消さない。
    /// </summary>
    Task<string> UpdateGoalPurposeAsync(
        string? frameworkIdOrTitle, GoalPurpose purpose,
        CancellationToken cancellationToken);

    /// <summary>上司指示をアクティブな枠組みへ差し込む（状態ストアへ記録し、プランナーが参照する）。</summary>
    Task<string> InjectDirectiveAsync(string directive, CancellationToken cancellationToken);

    /// <summary>実行中のサイクル／短期ゴールを協調的に中止する。実行中でなければ何もしない。</summary>
    Task<string> CancelCurrentActivityAsync(string reason, CancellationToken cancellationToken);

    /// <summary>フレームワークを一時停止する。</summary>
    Task<string> PauseFrameworkAsync(CancellationToken cancellationToken);

    /// <summary>フレームワークを再開する。</summary>
    Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 定時実行スケジュールを登録する（Issue #32）。スケジュール1つに枠組み1つを
    /// 作り、発火時刻までは開始しない。曜日・時刻・繰り返し（毎週／一回限り）と、
    /// 深掘りで聞き取った目的を構造化して渡す。
    /// </summary>
    Task<string> AddScheduleAsync(
        string title, string? description, GoalPurpose purpose,
        string? daysOfWeek, string? timeOfDay, string? recurrence, string? onceAt,
        CancellationToken cancellationToken);

    /// <summary>定時実行スケジュール一覧と実行キューを取得する（読み取り専用）。</summary>
    Task<string> ListSchedulesAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 定時実行スケジュールを取り消す（スケジュール Id／枠組み Id／タイトルで指定）。
    /// 以後の発火を止め、実行待ち分も取り除く。実行中の回はそのまま続く。
    /// </summary>
    Task<string> CancelScheduleAsync(
        string scheduleIdOrFrameworkIdOrTitle, CancellationToken cancellationToken);

    /// <summary>
    /// アクティブな枠組みの確認待ちへの応答を適用する。action は
    /// approve／redirect／retry／update_goal。前提条件（確認待ちがあること、
    /// update_goal は変更提案があること）を満たさない場合は適用せず、
    /// その旨の結果文を返す。
    /// </summary>
    Task<string> RespondAttentionAsync(string action, string? note, CancellationToken cancellationToken);
}
