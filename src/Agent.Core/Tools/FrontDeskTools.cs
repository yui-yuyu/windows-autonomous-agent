using System.ComponentModel;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Models;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// 窓口エージェントの関数ツールのホスト。「長期ゴールの枠組み」への作用は
/// すべてここから IFrontDeskActions（ブリッジ）経由で行い、状態変更は
/// エンジン／状態ストアを通る。状況の質問応答は会話でよいが、状態に作用する
/// 操作は画面側の自由文解釈ではなく、このツール呼び出しとして実装する。
/// </summary>
public sealed class FrontDeskToolFunctions
{
    private readonly IFrontDeskActions _actions;
    private readonly Action<string>? _onToolCalled;

    /// <param name="onToolCalled">
    /// ツール呼び出しの開始通知（窓口チャットのライブ更新用。Issue #28）。
    /// 引数は関数ツールの名前。通知側の例外は飲み込み、呼び出し本体は止めない。
    /// </param>
    public FrontDeskToolFunctions(
        IFrontDeskActions actions, Action<string>? onToolCalled = null)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
        _onToolCalled = onToolCalled;
    }

    private void NotifyToolCalled(string toolName)
    {
        try
        {
            _onToolCalled?.Invoke(toolName);
        }
        catch
        {
            // 通知の失敗でツール呼び出しを止めない
        }
    }

    [Description("現在の状態（枠組みの登録簿、アクティブな枠組みの長期ゴールと目的、ロードマップ進捗、直近の報告、確認待ち、累計トークン、現在のフェーズ）を取得する。状況を正確に把握し直したいときに使う。")]
    public Task<string> GetStatusAsync(CancellationToken cancellationToken)
    {
        NotifyToolCalled("get_status");
        return _actions.GetStatusAsync(cancellationToken);
    }

    [Description("登録簿の枠組み（長期ゴール）一覧を取得する。各枠組みの状態（下書き／作業中／休止中／達成／アーカイブ）、進捗、確認待ちの有無が分かる。読み取り専用。")]
    public Task<string> ListGoalsAsync(CancellationToken cancellationToken)
    {
        NotifyToolCalled("list_goals");
        return _actions.ListGoalsAsync(cancellationToken);
    }

    [Description("枠組みの実施内容（直近のサイクル報告の要約: 完了内容・成果物の所在・長期ゴールへの進捗・次にやること）を取得する。作業結果や成果物について聞かれたら、推測せずこれで確認すること。対象を省略するとアクティブな枠組み。読み取り専用。")]
    public Task<string> GetFrameworkReportAsync(
        [Description("対象の枠組みの Id または長期ゴールのタイトル（任意。省略時はアクティブな枠組み）")] string? frameworkIdOrTitle = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("get_framework_report");
        return _actions.GetFrameworkReportAsync(frameworkIdOrTitle, cancellationToken);
    }

    [Description("新しい長期ゴールの枠組みを登録する。呼ぶ前に受け答えで目的を深掘りすること（何のために使うか／誰が読むか／何が分かったら成功か／やらなくていいこと）。聞き取った目的は引数に構造化して渡し、枠組みに記録される。作業中の枠組みが無ければ登録した枠組みがそのまま動き出し、作業中があれば下書きとして積まれる（開始は switch_goal）。")]
    public Task<string> AddGoalAsync(
        [Description("長期ゴールのタイトル")] string title,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（深掘りで聞き取った内容）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("add_goal");
        return _actions.AddGoalAsync(title, description,
            BuildPurpose(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }

    private static GoalPurpose BuildPurpose(
        string? why, string? background, string? audience,
        string? successDefinition, string? nonGoals,
        bool? artifactFileRequired = null) => new()
    {
        Why = why?.Trim() ?? string.Empty,
        Background = background?.Trim() ?? string.Empty,
        Audience = audience?.Trim() ?? string.Empty,
        SuccessDefinition = successDefinition?.Trim() ?? string.Empty,
        NonGoals = string.IsNullOrWhiteSpace(nonGoals)
            ? new List<string>()
            : nonGoals.Split(new[] { '、', '／', '/', ';', '；' },
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList(),
        ArtifactFileRequired = artifactFileRequired,
    };

    [Description("既存の枠組みを再開・版上げする。同じ対象の続き・追加調査の依頼では、新しい枠組みを作らずこちらを使う。長期ゴールが v+1 になり、目的・これまでの文脈・成果物・作業フォルダを引き継いでロードマップだけ作り直す。達成済み・アーカイブ済みの枠組みでも再開できる。")]
    public Task<string> ReopenGoalAsync(
        [Description("再開する枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        [Description("新しい長期ゴールのタイトル（追加調査の内容に合わせて変える場合のみ）")] string? newTitle = null,
        [Description("新しい長期ゴールの説明（任意）")] string? newDescription = null,
        [Description("再開・版上げの理由（追加依頼の内容を短く）")] string? reason = null,
        [Description("目的の更新: 何のために使うか（変わる場合のみ）")] string? why = null,
        [Description("目的の更新: 背景・経緯（任意）")] string? background = null,
        [Description("目的の更新: 成果物を誰が読む／使うか（変わる場合のみ）")] string? audience = null,
        [Description("目的の更新: 何が分かったら／できたら成功か（変わる場合のみ）")] string? successDefinition = null,
        [Description("目的の更新: やらなくていいこと（変わる場合のみ）")] string? nonGoals = null,
        [Description("目的の更新: 成果物ファイルが要るか（変わる場合のみ。既定は不要）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("reopen_goal");
        return _actions.ReopenGoalAsync(frameworkIdOrTitle, newTitle, newDescription,
            reason, BuildPurpose(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }

    [Description("親枠組みから派生した新しい枠組みを登録する。目的は別だが素材（対象ファイル・調査結果）が共通する依頼で使う。親の直近報告要約と成果物の所在が文脈へ入り、親の作業フォルダを読み取り専用で参照できるため、同じ抽出・調査を繰り返さずに済む。目的を省略すると親の目的を引き継ぐ。")]
    public Task<string> DeriveGoalAsync(
        [Description("派生元の枠組みの Id または長期ゴールのタイトル")] string parentFrameworkIdOrTitle,
        [Description("新しい長期ゴールのタイトル")] string title,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（親と違う場合のみ）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか（親と違う場合のみ）")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("derive_goal");
        return _actions.DeriveGoalAsync(parentFrameworkIdOrTitle, title, description,
            BuildPurpose(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }

    [Description("アクティブな枠組みを切り替える。今の枠組みは進捗ごと保存されて寝て、指定した枠組みが起きる。実行中の作業がある場合は、現在の活動を中止（介入として記録）してから切り替わる。")]
    public Task<string> SwitchGoalAsync(
        [Description("切り替え先の枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("switch_goal");
        return _actions.SwitchGoalAsync(frameworkIdOrTitle, cancellationToken);
    }

    [Description("達成／中止した枠組みをアーカイブして整理する。記録は残るが、一覧の通常表示と切り替え先からは外れる。アクティブな枠組みをアーカイブすると、実行中なら中止してから閉じ、アクティブ無しになる。")]
    public Task<string> ArchiveGoalAsync(
        [Description("アーカイブする枠組みの Id または長期ゴールのタイトル")] string frameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("archive_goal");
        return _actions.ArchiveGoalAsync(frameworkIdOrTitle, cancellationToken);
    }

    [Description("既存の枠組みの目的を後から更新する。目的が未記録／不足している枠組みへ、深掘りで聞き取れた項目だけを部分更新で記録する（空で渡した項目は既存の記録を保持する）。対象を省略するとアクティブな枠組みが対象になる。")]
    public Task<string> UpdateGoalPurposeAsync(
        [Description("対象の枠組みの Id または長期ゴールのタイトル（任意。省略時はアクティブな枠組み）")] string? frameworkIdOrTitle = null,
        [Description("目的: 何のために使うか（聞き取れた場合のみ）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか（聞き取れた場合のみ）")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か（聞き取れた場合のみ）")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール。聞き取れた場合のみ）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか（判断できた場合のみ。既定は不要）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("update_goal_purpose");
        return _actions.UpdateGoalPurposeAsync(frameworkIdOrTitle,
            BuildPurpose(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            cancellationToken);
    }

    [Description("上司役の指示（作業の進め方に関する自由文の指示）を枠組みへ差し込む。指示は状態ストアに記録され、プランナーが今後の提案で参照する。")]
    public Task<string> InjectDirectiveAsync(
        [Description("指示の内容（上司役の発話を短く要約したもの）")] string directive,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("inject_directive");
        return _actions.InjectDirectiveAsync(directive, cancellationToken);
    }

    [Description("実行中のサイクル／短期ゴールを中止する（協調的キャンセル）。中止された短期ゴールは理由つきで記録され、そのサイクルの報告に介入として残る。実行中でなければ何もしない。")]
    public Task<string> CancelCurrentActivityAsync(
        [Description("中止の理由（上司役の発話から読み取れる理由）")] string reason,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("cancel_current_activity");
        return _actions.CancelCurrentActivityAsync(reason, cancellationToken);
    }

    [Description("フレームワークを一時停止する。現在のサイクルが終わったところで止まり、再開まで新しいサイクルは始まらない。")]
    public Task<string> PauseFrameworkAsync(CancellationToken cancellationToken)
    {
        NotifyToolCalled("pause_framework");
        return _actions.PauseFrameworkAsync(cancellationToken);
    }

    [Description("一時停止中のフレームワークを再開する。")]
    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken)
    {
        NotifyToolCalled("resume_framework");
        return _actions.ResumeFrameworkAsync(cancellationToken);
    }

    [Description("定時実行スケジュールを登録する。「月曜9時に◯◯して」のような依頼で使う。スケジュール1つに枠組み1つが作られ、発火時刻までは開始しない。発火したら実行キューへ入り、作業中なら順番待ちして実行される（並列実行はしない）。実行回ごとにロードマップを作り直し、今回分が達成したら次回待ちに戻る。呼ぶ前に add_goal と同じ作法で目的を深掘りし、聞き取った内容を引数に構造化して渡すこと。")]
    public Task<string> AddScheduleAsync(
        [Description("繰り返しの仕事そのもののタイトル（例: 週次レポートを作成する）")] string title,
        [Description("発火する曜日（例: 月／月・水・金／平日／毎日）。onceAt を指定する場合は省略可")] string? daysOfWeek = null,
        [Description("発火時刻（\"HH:mm\" 形式。例: 09:00）。onceAt を指定する場合は省略可")] string? timeOfDay = null,
        [Description("繰り返し方: weekly（毎週）または once（一回限り）。省略時は weekly")] string? recurrence = null,
        [Description("一回限りの発火日時（\"2026-12-14 09:00\" 形式。日付まで決まっている場合のみ）")] string? onceAt = null,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（深掘りで聞き取った内容）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か（1回分の完了の定義）")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        NotifyToolCalled("add_schedule");
        return _actions.AddScheduleAsync(title, description,
            BuildPurpose(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            daysOfWeek, timeOfDay, recurrence, onceAt, cancellationToken);
    }

    [Description("定時実行スケジュール一覧と実行キューの状態を取得する（次回発火時刻・実行待ちの有無）。読み取り専用。")]
    public Task<string> ListSchedulesAsync(CancellationToken cancellationToken)
    {
        NotifyToolCalled("list_schedules");
        return _actions.ListSchedulesAsync(cancellationToken);
    }

    [Description("定時実行スケジュールを取り消す。以後の発火が止まり、実行待ち分も取り除かれる。実行中の回はそのまま続く。枠組みと記録は残る。")]
    public Task<string> CancelScheduleAsync(
        [Description("取り消すスケジュールの Id、枠組みの Id、または長期ゴールのタイトル")] string scheduleIdOrFrameworkIdOrTitle,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("cancel_schedule");
        return _actions.CancelScheduleAsync(scheduleIdOrFrameworkIdOrTitle, cancellationToken);
    }

    [Description("確認待ちの報告へ上司役の応答を適用する。action は approve（承認）／redirect（方向修正）／retry（やり直し）／update_goal（ゴール更新）。方向修正の場合は note に修正内容を入れる。確認待ちが無い、または変更提案が無いのに update_goal を指定した場合は適用されない。")]
    public Task<string> RespondAttentionAsync(
        [Description("応答の種類: approve / redirect / retry / update_goal")] string action,
        [Description("方向修正の内容などの補足メモ（任意）")] string? note,
        CancellationToken cancellationToken)
    {
        NotifyToolCalled("respond_attention");
        return _actions.RespondAttentionAsync(action, note, cancellationToken);
    }
}

/// <summary>窓口セッションへ渡す関数ツール一式を組み立てる。</summary>
public static class FrontDeskToolBuilder
{
    /// <summary>
    /// 窓口ツール一式を組み立てる。channel を渡すと、その入口で使える
    /// ツールだけに絞る（Issue #33 の安全面。読み取りだけの入口など）。
    /// </summary>
    public static IList<AITool> Build(
        IFrontDeskActions actions, Action<string>? onToolCalled = null,
        ConversationChannelConfig? channel = null)
    {
        var host = new FrontDeskToolFunctions(actions, onToolCalled);
        var tools = new List<AITool>
        {
            Create(host, nameof(FrontDeskToolFunctions.GetStatusAsync), "get_status",
                "現在の状態スナップショット（稼働状態・登録簿・アクティブ枠組みの目的・直近報告・確認待ち・スケジュール・累計トークン）を取得する（読み取り専用）。状態の詳細が要る場面では推測せずこれで確認すること。"),
            Create(host, nameof(FrontDeskToolFunctions.ListGoalsAsync), "list_goals",
                "登録簿の枠組み一覧（状態・進捗・確認待ちの有無）を見る（読み取り専用）。作業依頼の3分類（再開・派生・新規）の判断前に確認すること。"),
            Create(host, nameof(FrontDeskToolFunctions.GetFrameworkReportAsync), "get_framework_report",
                "枠組みの実施内容（直近報告: プランナーの申し送り全文・成果物の所在・次にやること・枠組みメモ直近分）を読む（読み取り専用）。作業結果や成果物について聞かれたら推測せずこれで確認すること。申し送りが依頼者向け報告の本文で、get_status 側は短縮表示のため、詳しく答える場合はこちらで全文を読む。"),
            Create(host, nameof(FrontDeskToolFunctions.AddGoalAsync), "add_goal",
                "新しい長期ゴールを登録する。呼ぶ前に目的を深掘りし、聞き取った内容を引数に構造化して渡すこと。作業中の枠組みが無ければ登録した枠組みがそのまま動き出し、作業中があれば下書きとして積まれる（開始は switch_goal）。"),
            Create(host, nameof(FrontDeskToolFunctions.ReopenGoalAsync), "reopen_goal",
                "既存の枠組みを再開・版上げする（同じ対象の続き・追加調査）。長期ゴールが v+1 になり、目的・文脈・成果物・作業フォルダを引き継いでロードマップだけ作り直す。達成済み・アーカイブ済みでも再開できる。タイトルや説明は追加依頼に合わせて更新してよい。"),
            Create(host, nameof(FrontDeskToolFunctions.DeriveGoalAsync), "derive_goal",
                "親枠組みから派生した新しい枠組みを登録する（目的は別・素材は共通）。親の直近報告要約が文脈へ入り、親の作業フォルダを読み取り専用で参照できる。目的を省略すると親の目的を引き継ぐ。"),
            Create(host, nameof(FrontDeskToolFunctions.SwitchGoalAsync), "switch_goal",
                "アクティブな枠組みを切り替える。実行中の作業がある場合は現在の活動を中止してから切り替わる。中止してよいか曖昧な場合は先に上司役へ確認すること。"),
            Create(host, nameof(FrontDeskToolFunctions.ArchiveGoalAsync), "archive_goal",
                "達成／中止した枠組みをアーカイブする。記録は残るが一覧の通常表示と切り替え先からは外れる。"),
            Create(host, nameof(FrontDeskToolFunctions.UpdateGoalPurposeAsync), "update_goal_purpose",
                "既存の枠組みの目的を部分更新する（聞き取れた項目だけ。空で渡した項目は既存の記録が保持される）。対象を省略するとアクティブな枠組み。"),
            Create(host, nameof(FrontDeskToolFunctions.InjectDirectiveAsync), "inject_directive",
                "上司役の作業の進め方に関する指示を要約して差し込む。アクティブな枠組みへ記録され、プランナーが後の提案で参照する。"),
            Create(host, nameof(FrontDeskToolFunctions.CancelCurrentActivityAsync), "cancel_current_activity",
                "実行中のサイクル／短期ゴールを中止する。中止理由を引数に渡すこと。"),
            Create(host, nameof(FrontDeskToolFunctions.PauseFrameworkAsync), "pause_framework",
                "一時停止する。現在のサイクルが終わったところで止まり、再起動後も維持される。"),
            Create(host, nameof(FrontDeskToolFunctions.ResumeFrameworkAsync), "resume_framework",
                "一時停止を解除して再開する。エラー停止からの復帰もこれで行う。"),
            Create(host, nameof(FrontDeskToolFunctions.AddScheduleAsync), "add_schedule",
                "定時実行を登録する（「月曜9時に◯◯して」等）。スケジュール1つに枠組み1つが作られ発火時刻までは開始しない。発火したら実行キューへ入り、作業中・一時停止中・確認待ち中は順番待ちする（並列実行はしない）。実行回ごとにロードマップを作り直し、今回分が達成したら次回待ちに戻る。登録前に add_goal と同じ作法で目的を深掘りし、曜日・時刻・繰り返し（weekly／once）と合わせて渡すこと。日付まで決まった一回限りは onceAt に日時を入れる。"),
            Create(host, nameof(FrontDeskToolFunctions.ListSchedulesAsync), "list_schedules",
                "定時実行スケジュール一覧と実行キュー（次回発火時刻・実行待ち）を見る（読み取り専用）。"),
            Create(host, nameof(FrontDeskToolFunctions.CancelScheduleAsync), "cancel_schedule",
                "定時実行を取り消す。以後の発火と実行待ち分が止まる（実行中の回はそのまま続く）。"),
            Create(host, nameof(FrontDeskToolFunctions.RespondAttentionAsync), "respond_attention",
                "確認待ちへの応答を適用する。action は approve（承認）／redirect（方向修正、note に修正内容）／retry（やり直し）／update_goal（ゴール更新、変更提案がある場合のみ）。上司役の発話が明確に解釈できるときだけ呼ぶこと。"),
        };
        if (channel is null)
        {
            return tools;
        }
        return tools
            .Where(t => t is AIFunction function && channel.IsToolAllowed(function.Name))
            .ToList();
    }

    private static AIFunction Create(object host, string methodName, string name, string description)
    {
        var method = host.GetType().GetMethod(methodName)
                     ?? throw new InvalidOperationException($"メソッド {methodName} が見つかりません。");
        return AIFunctionFactory.Create(method, host, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
        });
    }
}
