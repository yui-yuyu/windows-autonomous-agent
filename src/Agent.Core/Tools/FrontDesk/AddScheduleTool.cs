using System.ComponentModel;
using Agent.Core.Knowledge;
using Agent.Core.Engine.FrontDesk;

namespace Agent.Core.Tools;

[Tool("add_schedule",
    "定時実行を登録する（「月曜9時に◯◯して」等）。スケジュール1つに枠組み1つが作られ発火時刻までは開始しない。発火したら実行キューへ入り、作業中・一時停止中・確認待ち中は順番待ちする（並列実行はしない）。実行回ごとにロードマップを作り直し、今回分が達成したら次回待ちに戻る。登録前に add_goal と同じ作法で目的を深掘りし、曜日・時刻または日付指定の単発日時（onceAt）のどちらか一方と合わせて渡すこと。",
    KnowledgeRole.Front,
    DefaultRoles = [KnowledgeRole.Front])]
internal sealed class AddScheduleTool(IFrontDeskActions actions, Action<string>? onToolCalled)
{
    [Description("定時実行スケジュールを登録する。「月曜9時に◯◯して」のような依頼で使う。スケジュール1つに枠組み1つが作られ、発火時刻までは開始しない。発火したら実行キューへ入り、作業中なら順番待ちして実行される（並列実行はしない）。実行回ごとにロードマップを作り直し、今回分が達成したら次回待ちに戻る。呼ぶ前に add_goal と同じ作法で目的を深掘りし、聞き取った内容を引数に構造化して渡すこと。")]
    public Task<string> AddScheduleAsync(
        [Description("繰り返しの仕事そのもののタイトル（例: 週次レポートを作成する）")] string title,
        [Description("発火する曜日（例: 月／月・水・金／平日／毎日）。onceAt がない場合は必須。onceAt と併記しない")] string? daysOfWeek = null,
        [Description("発火時刻（\"HH:mm\" 形式。例: 09:00）。onceAt がない場合は必須。onceAt と併記しない")] string? timeOfDay = null,
        [Description("曜日・時刻指定では weekly（毎週、既定）または once（一回限り）。onceAt 指定では once または省略（既定は once）")] string? recurrence = null,
        [Description("日付指定の単発は未来の発火日時を onceAt のみに指定する（\"2026-12-14 09:00\" 形式）。daysOfWeek と timeOfDay は指定しない")] string? onceAt = null,
        [Description("長期ゴールの説明（任意）")] string? description = null,
        [Description("目的: 何のために使うか（深掘りで聞き取った内容）")] string? why = null,
        [Description("目的: 背景・経緯（任意）")] string? background = null,
        [Description("目的: 成果物を誰が読む／使うか")] string? audience = null,
        [Description("目的: 何が分かったら／できたら成功か（1回分の完了の定義）")] string? successDefinition = null,
        [Description("目的: やらなくていいこと（非ゴール）")] string? nonGoals = null,
        [Description("目的: 成果物ファイルが要るか。依頼が成果物を求める／後で参照・再利用・共有する／長くてチャットに載せにくい／定期実行の記録、のいずれかなら true。その場の確認・短い答え・確認だけの目的や、迷う場合は false（既定は不要で、結果はチャット報告に含める）")] bool? artifactFileRequired = null,
        CancellationToken cancellationToken = default)
    {
        ToolNotification.Notify(onToolCalled, "add_schedule");
        return actions.AddScheduleAsync(title, description,
            GoalPurposeFactory.Create(why, background, audience, successDefinition, nonGoals, artifactFileRequired),
            daysOfWeek, timeOfDay, recurrence, onceAt, cancellationToken);
    }
}
