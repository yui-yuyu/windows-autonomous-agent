using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Dummy;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Engine.Runners.FrontDesk.Dummy;

/// <summary>窓口のダミー実装（決定的キーワード判定）。</summary>
internal sealed class DummyFrontDeskRunner : IFrontDeskRunner
{
    private readonly ConversationSessions _sessions;
    private readonly KnowledgeStore? _knowledge;
    private readonly IAgentCallObserver _observer;
    private readonly KnowledgeDistributor _distributor;
    private readonly DummyCallMeasurement _measurement;

    internal DummyFrontDeskRunner(
        KnowledgeStore? knowledge, IAgentCallObserver observer,
        KnowledgeDistributor distributor, DummyCallMeasurement measurement,
        ConversationSessions sessions)
    {
        _knowledge = knowledge;
        _observer = observer;
        _distributor = distributor;
        _measurement = measurement;
        _sessions = sessions;
    }

    /// <summary>
    /// 報告配達文のダミー生成（Issue #38）。本物の窓口は会話文脈から文面を
    /// 書くが、ダミーは会話文脈に寄せた定型文で材料をそのまま伝える。
    /// </summary>
    public Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken)
    {
        _measurement.Measure(AgentCallKind.FrontDeskReport, otherChars: request.MaterialText.Length);
        var opening = request.Kind switch
        {
            ReportDeliveryKind.Completed => "依頼の作業が終わりました。",
            ReportDeliveryKind.AttentionRequired =>
                "確認をお願いしたいことがあります。" +
                "承認／方向修正／やり直し／ゴール更新のどれで進めるか教えてください。",
            _ => "エラーで止まってしまいました。再開を指示してもらえれば再起動します。",
        };
        var material = StripDeliveryHeadline(request.Kind, request.MaterialText);
        var title = string.IsNullOrWhiteSpace(request.FrameworkTitle)
            ? string.Empty
            : $"『{request.FrameworkTitle}』について、";
        var text = string.IsNullOrWhiteSpace(material)
            ? $"{title}{opening}"
            : $"{title}{opening}\n{material}";
        return Task.FromResult<FrontDeskReply?>(
            new FrontDeskReply(text, TokenUsage.Zero));
    }

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合、ダミー窓口の作用系は本物の窓口と同じく
    /// ブリッジ（ツール相当）経由でエンジンへ作用する。未設定の場合は解釈結果を
    /// FrontDeskReply の予備フィールドで返すフォールバックになる。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions { get; set; }

    /// <summary>
    /// 窓口チャット（Phase C）のダミー応答。Azure 未設定でもチャット欄を試せるよう、
    /// 状態に基づく定型文で現況を答える。確認応答の解釈は決定的なキーワード判定で行う
    /// （確認待ちがある場合のみ）: 「やり直し／もう一度」→ Retry、「ゴール更新」を含む
    /// → UpdateGoal、「方向修正」で始まる → Redirect（残りをメモにする）、
    /// 「承認」を含む／「そのまま進めて」→ Approve。どれにも当たらなければ応答としては
    /// 解釈しない（曖昧な発話ではエンジンへ渡らない）。
    /// 指示の記録は「指示:／指示：」で始まるか「優先して」を含む発話を対象にする。
    /// ブリッジが設定されている場合は、中止（「中止／止めて」）・一時停止・再開に加え、
    /// 登録簿の操作も決定的キーワードでブリッジ経由で作用させる:
    /// 「ゴール一覧」→ 一覧、「ゴール追加: タイトル（目的: 〜）」→ 追加、
    /// 「切り替え: タイトル」→ 切り替え、「アーカイブ: タイトル」→ アーカイブ、
    /// 「目的更新: 〜」→ アクティブな枠組みの目的（Why）を部分更新。
    /// </summary>
    public Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken) =>
        _sessions.RunTurnAsync(conversation.ConversationKey,
            async distribution =>
            {
                var result = await ChatAsync(state, userMessage, currentPhase, runState, loopError,
                    conversation, distribution, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }, cancellationToken);

    private async Task<FrontDeskReply> ChatAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation, KnowledgeDistributionState distribution,
        CancellationToken cancellationToken)
    {
        // 入口ごとに使えるツールを絞る（Issue #33）。本物の窓口はツール自体を
        // 渡さない形で制限し、ダミーはキーワード分岐の入口で同じ制限を再現する
        bool Allowed(string toolName) => conversation.Channel.IsToolAllowed(toolName);
        var text = userMessage.Trim();
        // 窓口は指示役兼任のため目次だけを配る
        _measurement.Measure(AgentCallKind.FrontDeskChat, state.ActiveFramework,
            _distributor.KnowledgeSectionFor(KnowledgeRole.Front, distribution).Length,
            userMessage.Length);
        var pending = state.ActiveFramework?.PendingAttentionReport;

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

        // ブリッジがある場合は、作用系を本物の窓口と同じ経路（ツール相当）で適用する
        if (FrontDeskActions is { } bridge)
        {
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
                toolResult = await bridge.GetFrameworkReportAsync(null, cancellationToken);
            }
            else if (Allowed("list_goals") && text.Contains("ゴール一覧"))
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("list_goals"));
                toolResult = await bridge.ListGoalsAsync(cancellationToken);
            }
            else if (Allowed("add_goal")
                     && TryParseRegistryCommand(text, "ゴール追加") is { } addTitle)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("add_goal"));
                var (title, purpose) = SplitDummyGoalTitleAndPurpose(addTitle);
                toolResult = await bridge.AddGoalAsync(
                    title, null, purpose, cancellationToken);
            }
            else if (Allowed("reopen_goal")
                     && TryParseRegistryCommand(text, "ゴール再開") is { } reopenTitle)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("reopen_goal"));
                toolResult = await bridge.ReopenGoalAsync(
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
                    ? await bridge.DeriveGoalAsync(
                        parts[0], parts[1], null, new GoalPurpose(), cancellationToken)
                    : "形式は「派生追加: 派生元タイトル | 新タイトル」です。";
            }
            else if (Allowed("switch_goal")
                     && TryParseRegistryCommand(text, "切り替え") is { } switchTitle)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("switch_goal"));
                toolResult = await bridge.SwitchGoalAsync(switchTitle, cancellationToken);
            }
            else if (Allowed("archive_goal")
                     && TryParseRegistryCommand(text, "アーカイブ") is { } archiveTitle)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("archive_goal"));
                toolResult = await bridge.ArchiveGoalAsync(archiveTitle, cancellationToken);
            }
            else if (Allowed("list_schedules") && text.Contains("スケジュール一覧"))
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("list_schedules"));
                toolResult = await bridge.ListSchedulesAsync(cancellationToken);
            }
            else if (Allowed("add_schedule")
                     && TryParseRegistryCommand(text, "スケジュール追加") is { } scheduleSpec)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("add_schedule"));
                toolResult = await AddDummyScheduleAsync(bridge, scheduleSpec, cancellationToken);
            }
            else if (Allowed("cancel_schedule")
                     && TryParseRegistryCommand(text, "スケジュール取消") is { } cancelTitle)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("cancel_schedule"));
                toolResult = await bridge.CancelScheduleAsync(cancelTitle, cancellationToken);
            }
            else if (Allowed("update_goal_purpose")
                     && TryParseRegistryCommand(text, "目的更新") is { } purposeWhy)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("update_goal_purpose"));
                // アクティブな枠組みの目的（Why）を部分更新する（深掘りの再現は本物の窓口が担う）
                toolResult = await bridge.UpdateGoalPurposeAsync(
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
                toolResult = await bridge.RespondAttentionAsync(actionKey, note, cancellationToken);
            }
            else if (Allowed("inject_directive") && instruction is not null)
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("inject_directive"));
                toolResult = await bridge.InjectDirectiveAsync(instruction, cancellationToken);
            }
            else if (Allowed("cancel_current_activity")
                     && (text.Contains("中止") || text.Contains("止めて")))
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("cancel_current_activity"));
                toolResult = await bridge.CancelCurrentActivityAsync(
                    "上司指示による中止（窓口チャット）", cancellationToken);
            }
            else if (Allowed("pause_framework") && text.Contains("一時停止"))
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("pause_framework"));
                toolResult = await bridge.PauseFrameworkAsync(cancellationToken);
            }
            else if (Allowed("resume_framework") && text.Contains("再開"))
            {
                _observer.OnFrontDeskToolCalled(new FrontDeskToolCallInfo("resume_framework"));
                toolResult = await bridge.ResumeFrameworkAsync(cancellationToken);
            }

            if (toolResult is not null)
            {
                return new FrontDeskReply(
                    $"（ダミー窓口）{StripInternalMemo(toolResult)}", TokenUsage.Zero);
            }
            return new FrontDeskReply(
                BuildDummyFrontReply(state, currentPhase, runState, loopError,
                    pending, null, null, text),
                TokenUsage.Zero);
        }

        var reply = BuildDummyFrontReply(
            state, currentPhase, runState, loopError, pending, action, instruction, text);
        return new FrontDeskReply(reply, TokenUsage.Zero, action, note, instruction);
    }

    /// <summary>
    /// 挨拶・呼びかけだけの発話か（Issue #43。本物の窓口と同じく、挨拶には
    /// 状況報告ではなく挨拶を返す）。短い発話に限る。
    /// </summary>
    private static bool IsDummyGreeting(string text)
    {
        if (text.Length > 12)
        {
            return false;
        }
        string[] greetings =
        {
            "もしもし", "こんにちは", "こんばんは", "おはよう", "やあ", "どうも",
            "お疲れ", "おつかれ", "聞こえる", "聞こえますか", "hello", "hi",
        };
        return greetings.Any(g => text.Contains(g, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>状況・進捗を聞く発話か。状況サマリーはこの場合だけ返す（Issue #43）。</summary>
    private static bool IsDummyStatusQuery(string text)
    {
        string[] keywords =
        {
            "状況", "進捗", "状態", "どうなって", "何してる", "なにしてる",
            "稼働", "トークン", "確認待ち",
        };
        return keywords.Any(text.Contains);
    }

    /// <summary>
    /// ダミー窓口の定型応答文を組み立てる。挨拶には挨拶を返し、現況サマリーは
    /// 状況を聞かれたときだけ返す（Issue #43。本物の窓口の作法に合わせる）。
    /// </summary>
    private static string BuildDummyFrontReply(
        AgentState state, CyclePhase phase, EngineRunState runState, string? loopError,
        CycleReport? pending, SupervisorResponseKind? action, string? instruction,
        string userText)
    {
        if (action is null && instruction is null && IsDummyGreeting(userText))
        {
            return "（ダミー窓口）もしもし、聞こえています。" +
                   "何かお手伝いしましょうか？";
        }
        if (action is not null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。その内容で進めます。";
        }
        if (instruction is not null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。今後の作業に反映します。";
        }
        if (action is null && instruction is null && !IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。作業の依頼や、状況の確認をどうぞ。" +
                   "ダミー窓口では「ゴール追加: タイトル」の形式でも受け付けます。";
        }
        var lines = new List<string>();
        if (action is not null)
        {
            lines.Add("（ダミー窓口）承知しました。その内容で進めます。");
        }
        else if (instruction is not null)
        {
            lines.Add("（ダミー窓口）承知しました。今後の作業に反映します。");
        }

        var framework = state.ActiveFramework;
        lines.Add(framework is null
            ? $"いま進めている作業はありません（受け付け済みの依頼は {state.Frameworks.Count} 件）。" +
              "「ゴール追加: タイトル」で依頼できます。"
            : $"いま進めているのは『{framework.Goal.Title}』" +
              $"（{FrontStatusSnapshot.FrameworkStatusLabel(framework.Status)}、" +
              $"受け付け済みの依頼は {state.Frameworks.Count} 件）です。");
        if (framework?.Roadmap is { } roadmap)
        {
            lines.Add($"進捗は {roadmap.CompletedCount}/{roadmap.Steps.Count} 完了" +
                      (roadmap.CurrentStep is { } current
                          ? $"、現在は『{current.Title}』です。"
                          : "しています。"));
        }
        lines.Add($"完了した作業単位は {framework?.CycleCount ?? 0} 件、現在の段階は {phase} です。" +
                  $"全体の累計トークンは合計 {state.TotalTokens:N0} です。");
        lines.Add($"稼働状態は {FrontStatusSnapshot.RunStateLabel(runState)}" +
                  (runState == EngineRunState.Error && loopError is not null
                      ? $"（{loopError}。「再開」でループを再起動できます）"
                      : runState == EngineRunState.Paused
                          ? "（「再開」で再開できます）"
                          : string.Empty) + "です。");
        if (pending is not null && action is null)
        {
            lines.Add("確認をお願いしている事項があります。" +
                      "「承認」「方向修正: 内容」「やり直し」「ゴール更新」のいずれかで応答できます。");
        }
        else if (pending is null)
        {
            lines.Add("現在、確認をお願いしている事項はありません。");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// 配達材料の先頭にある見出しを取り除く。ダミーの冒頭文と材料の見出しが
    /// 同じ内容を繰り返さないようにするため。本文の改行や字下げは保つ。
    /// </summary>
    private static string StripDeliveryHeadline(
        ReportDeliveryKind kind, string materialText)
    {
        var material = (materialText ?? string.Empty).Trim();
        if (kind == ReportDeliveryKind.LoopError)
        {
            const string prefix = "エラーで止まってしまいました。理由は";
            const string suffix = "再開を指示してもらえれば再起動します";
            if (material.StartsWith(prefix, StringComparison.Ordinal))
            {
                var reason = material[prefix.Length..];
                var suffixIndex = reason.IndexOf(suffix, StringComparison.Ordinal);
                if (suffixIndex >= 0)
                {
                    reason = reason[..suffixIndex].Trim();
                }
                return reason.Length == 0 ? string.Empty : $"理由は{reason}";
            }
            return material;
        }

        string[] headlines =
        {
            "依頼の作業が完了しました。",
            "定時実行の今回分が完了しました。",
            "確認をお願いしたい事項があります。",
        };
        foreach (var headline in headlines)
        {
            if (material.StartsWith(headline, StringComparison.Ordinal))
            {
                return material[headline.Length..].TrimStart('\r', '\n');
            }
        }
        return material;
    }

    /// <summary>
    /// ツール結果に含まれる「（内部メモ: ...）」を取り除く。本物の窓口は
    /// 指示文で内部メモを相手へ出さない作法だが、ダミーは結果文をそのまま
    /// 返すため、ここで落とす。
    /// </summary>
    private static string StripInternalMemo(string toolResult)
    {
        var result = toolResult;
        while (true)
        {
            var start = result.IndexOf("（内部メモ:", StringComparison.Ordinal);
            if (start < 0)
            {
                return result.Trim();
            }
            var end = result.IndexOf('）', start);
            if (end < 0)
            {
                return result[..start].Trim();
            }
            result = result[..start] + result[(end + 1)..];
        }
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
