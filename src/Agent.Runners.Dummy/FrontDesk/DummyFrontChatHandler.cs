using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.FrontDesk;

internal sealed class DummyFrontChatHandler(
    KnowledgeStore? knowledge, IAgentCallObserver observer, IFrontDeskActions actions)
{
    private readonly KnowledgeStore? _knowledge = knowledge;
    private readonly IAgentCallObserver _observer = observer;
    private readonly IFrontDeskActions _actions = actions;

    /// <summary>
    /// 窓口チャット（Phase C）のダミー応答。Azure 未設定でもチャット欄を試せるよう、
    /// 状態に基づく定型文で現況を答える。確認応答の解釈は決定的なキーワード判定で行う
    /// （確認待ちがある場合のみ）: 「やり直し／もう一度」→ Retry、「ゴール更新」を含む
    /// → UpdateGoal、「方向修正」で始まる → Redirect（残りをメモにする）、
    /// 「承認」を含む／「そのまま進めて」→ Approve。どれにも当たらなければ応答としては
    /// 解釈しない（曖昧な発話ではエンジンへ渡らない）。
    /// 指示の記録は「指示:／指示：」で始まるか「優先して」を含む発話を対象にする。
    /// 中止（「中止／止めて」）・一時停止・再開に加え、
    /// 登録簿の操作も決定的キーワードでブリッジ経由で作用させる:
    /// 「ゴール一覧」→ 一覧、「ゴール追加: タイトル（目的: 〜）」→ 追加、
    /// 「切り替え: タイトル」→ 切り替え、「アーカイブ: タイトル」→ アーカイブ、
    /// 「目的更新: 〜」→ アクティブな枠組みの目的（Why）を部分更新。
    /// </summary>
    internal async Task<FrontDeskReply> ChatAsync(
        DummyFrontChatContext context, CancellationToken cancellationToken)
    {
        var conversation = context.Conversation;
        var text = context.Text;
        // 入口ごとに使えるツールを絞る（Issue #33）。本物の窓口はツール自体を
        // 渡さない形で制限し、ダミーはキーワード分岐の入口で同じ制限を再現する
        bool Allowed(string toolName) => conversation.Channel.IsToolAllowed(toolName);
        var pending = context.State.ActiveFramework?.PendingAttentionReport;

        SupervisorResponseKind? action = null;
        string? note = null;
        if (pending is not null)
        {
            if (text.Contains("やり直し") || text.Contains("もう一度"))
            {
                action = SupervisorResponseKind.Retry;
            }
            else if (text.Contains("ゴール更新") || text.Contains("ゴールを更新"))
            {
                action = SupervisorResponseKind.UpdateGoal;
            }
            else if (text.StartsWith("方向修正"))
            {
                action = SupervisorResponseKind.Redirect;
                note = text["方向修正".Length..].Trim(' ', '　', ':', '：');
            }
            else if (text.Contains("承認") || text.Contains("そのまま進めて")
                     || text.Equals("OK", StringComparison.OrdinalIgnoreCase))
            {
                action = SupervisorResponseKind.Approve;
            }
        }

        string? instruction = null;
        if (action is null
            && (text.StartsWith("指示:") || text.StartsWith("指示：") || text.Contains("優先して")))
        {
            instruction = text;
        }

        // 作用系は本物の窓口と同じ経路（ツール相当）で適用する
        string? toolResult = null;
        if (_knowledge is not null && Allowed("knowledge_read") && text.Contains("ナレッジ一覧"))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("knowledge_read"));
            toolResult = BuildDummyKnowledgeIndex();
        }
        else if (_knowledge is not null && Allowed("knowledge_append")
                 && TryParseRegistryCommand(text, "ナレッジ追記") is { } appendSpec)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("knowledge_append"));
            toolResult = AppendDummyKnowledge(appendSpec);
        }
        else if (Allowed("get_framework_report")
                 && (text.Contains("実施内容") || text.Contains("報告確認")))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("get_framework_report"));
            toolResult = await _actions.GetFrameworkReportAsync(null, cancellationToken);
        }
        else if (Allowed("list_goals") && text.Contains("ゴール一覧"))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("list_goals"));
            toolResult = await _actions.ListGoalsAsync(cancellationToken);
        }
        else if (Allowed("add_goal")
                 && TryParseRegistryCommand(text, "ゴール追加") is { } addTitle)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("add_goal"));
            var (title, purpose) = SplitDummyGoalTitleAndPurpose(addTitle);
            toolResult = await _actions.AddGoalAsync(
                title, null, purpose, cancellationToken);
        }
        else if (Allowed("reopen_goal")
                 && TryParseRegistryCommand(text, "ゴール再開") is { } reopenTitle)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("reopen_goal"));
            toolResult = await _actions.ReopenGoalAsync(
                reopenTitle, null, null, "追加の依頼による再開（ダミー窓口）",
                new GoalPurpose(), cancellationToken);
        }
        else if (Allowed("derive_goal")
                 && TryParseRegistryCommand(text, "派生追加") is { } deriveSpec)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("derive_goal"));
            var parts = deriveSpec.Split('|', 2,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            toolResult = parts.Length == 2
                ? await _actions.DeriveGoalAsync(
                    parts[0], parts[1], null, new GoalPurpose(), cancellationToken)
                : "形式は「派生追加: 派生元タイトル | 新タイトル」です。";
        }
        else if (Allowed("switch_goal")
                 && TryParseRegistryCommand(text, "切り替え") is { } switchTitle)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("switch_goal"));
            toolResult = await _actions.SwitchGoalAsync(switchTitle, cancellationToken);
        }
        else if (Allowed("archive_goal")
                 && TryParseRegistryCommand(text, "アーカイブ") is { } archiveTitle)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("archive_goal"));
            toolResult = await _actions.ArchiveGoalAsync(archiveTitle, cancellationToken);
        }
        else if (Allowed("list_schedules") && text.Contains("スケジュール一覧"))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("list_schedules"));
            toolResult = await _actions.ListSchedulesAsync(cancellationToken);
        }
        else if (Allowed("add_schedule")
                 && TryParseRegistryCommand(text, "スケジュール追加") is { } scheduleSpec)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("add_schedule"));
            toolResult = await AddDummyScheduleAsync(_actions, scheduleSpec, cancellationToken);
        }
        else if (Allowed("cancel_schedule")
                 && TryParseRegistryCommand(text, "スケジュール取消") is { } cancelTitle)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("cancel_schedule"));
            toolResult = await _actions.CancelScheduleAsync(cancelTitle, cancellationToken);
        }
        else if (Allowed("update_goal_purpose")
                 && TryParseRegistryCommand(text, "目的更新") is { } purposeWhy)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("update_goal_purpose"));
            // アクティブな枠組みの目的（Why）を部分更新する（深掘りの再現は本物の窓口が担う）
            toolResult = await _actions.UpdateGoalPurposeAsync(
                null, new GoalPurpose { Why = purposeWhy }, cancellationToken);
        }
        else if (Allowed("respond_attention") && action is { } kind)
        {
            var actionKey = kind switch
            {
                SupervisorResponseKind.Approve => "approve",
                SupervisorResponseKind.Redirect => "redirect",
                SupervisorResponseKind.Retry => "retry",
                SupervisorResponseKind.UpdateGoal => "update_goal",
                _ => "approve",
            };
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("respond_attention"));
            toolResult = await _actions.RespondAttentionAsync(actionKey, note, cancellationToken);
        }
        else if (Allowed("inject_directive") && instruction is not null)
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("inject_directive"));
            toolResult = await _actions.InjectDirectiveAsync(instruction, cancellationToken);
        }
        else if (Allowed("cancel_current_activity")
                 && (text.Contains("中止") || text.Contains("止めて")))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("cancel_current_activity"));
            toolResult = await _actions.CancelCurrentActivityAsync(
                "上司指示による中止（窓口チャット）", cancellationToken);
        }
        else if (Allowed("pause_framework") && text.Contains("一時停止"))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("pause_framework"));
            toolResult = await _actions.PauseFrameworkAsync(cancellationToken);
        }
        else if (Allowed("resume_framework") && text.Contains("再開"))
        {
            _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("resume_framework"));
            toolResult = await _actions.ResumeFrameworkAsync(cancellationToken);
        }

        return DummyFrontChatReplyBuilder.Build(context, pending, toolResult);
    }

    /// <summary>ダミー窓口の「ナレッジ一覧」応答（目次）。</summary>
    private string BuildDummyKnowledgeIndex()
    {
        var categories = _knowledge!.ListCategories();
        var lines = categories.Select(c =>
            $"- {c.Title}（{c.Id}）: {c.Summary}" +
            $"［配布先: {string.Join("/", c.Roles.Select(KnowledgeRoles.Label))}］{c.CharCount} 文字");
        return "共有ナレッジの目次です。\n" + string.Join("\n", lines) +
               "\n「ナレッジ追記: 分類 | 内容」で追記できます。";
    }

    /// <summary>
    /// ダミー窓口の「ナレッジ追記: 分類 | 内容」を処理する。
    /// 分類と内容の区切りは | （全角｜も可）。書き込みは更新履歴に記録される。
    /// </summary>
    private string AppendDummyKnowledge(string spec)
    {
        var separator = spec.IndexOfAny(new[] { '|', '｜' });
        if (separator <= 0)
        {
            return "形式は「ナレッジ追記: 分類 | 内容」です（例: ナレッジ追記: 環境 | xleak は exe の隣に置く）。";
        }
        var category = spec[..separator].Trim();
        var content = spec[(separator + 1)..].Trim();
        return _knowledge!.AppendKnowledge(category, content, KnowledgeRole.Front);
    }

    /// <summary>
    /// ダミー窓口の「スケジュール追加: [一回限り] 曜日 時刻 タイトル（目的: 〜）」を処理する。
    /// 例: スケジュール追加: 月 09:00 週次レポートを作成する
    /// 解釈は本物の窓口が担うため、ここでは決定的な形式だけを受ける。
    /// </summary>
    private static async Task<string> AddDummyScheduleAsync(
        IFrontDeskActions bridge, string spec, CancellationToken cancellationToken)
    {
        var parts = spec.Split(new[] { ' ', '　' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var recurrence = "weekly";
        var index = 0;
        if (parts.Length > 0 && parts[0] is "一回限り" or "1回限り")
        {
            recurrence = "once";
            index = 1;
        }
        if (parts.Length < index + 3)
        {
            return "形式は「スケジュール追加: 曜日 時刻 タイトル」です" +
                   "（例: スケジュール追加: 月 09:00 週次レポートを作成する）。" +
                   "一回限りは先頭に「一回限り」を付けます。";
        }
        var daysOfWeek = parts[index];
        var timeOfDay = parts[index + 1];
        var (title, purpose) = SplitDummyGoalTitleAndPurpose(
            string.Join(" ", parts.Skip(index + 2)));
        return await bridge.AddScheduleAsync(
            title, null, purpose, daysOfWeek, timeOfDay, recurrence, null,
            cancellationToken);
    }

    /// <summary>「キーワード: 値」形式の登録簿コマンドを解析する（当たらなければ null）。</summary>
    private static string? TryParseRegistryCommand(string text, string keyword)
    {
        foreach (var separator in new[] { ":", "：" })
        {
            var prefix = keyword + separator;
            if (text.StartsWith(prefix))
            {
                var value = text[prefix.Length..].Trim();
                return value.Length == 0 ? null : value;
            }
        }
        return null;
    }

    /// <summary>
    /// ダミー窓口のゴール追加で「タイトル（目的: 〜）」形式を分ける。
    /// 目的部分は Why として記録する（深掘りの再現は本物の窓口が担う）。
    /// </summary>
    private static (string Title, GoalPurpose Purpose) SplitDummyGoalTitleAndPurpose(string text)
    {
        foreach (var marker in new[] { "（目的:", "（目的：", "(目的:", "(目的：" })
        {
            var index = text.IndexOf(marker, StringComparison.Ordinal);
            if (index > 0)
            {
                var title = text[..index].Trim();
                var why = text[(index + marker.Length)..].Trim().TrimEnd('）', ')').Trim();
                return (title, new GoalPurpose { Why = why });
            }
        }
        return (text.Trim(), new GoalPurpose());
    }
}
