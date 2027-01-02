using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Runners;
using Agent.Core.Models;
using Agent.Core.State;
using Agent.Core.Tools;

namespace Agent.App;

internal sealed class ReportNode
{
    public required string Header { get; init; }
    public required string Detail { get; init; }
    public List<ReportNode> Children { get; } = new();
}

internal static class ReportPresentation
{
    internal static ReportNode BuildLiveReportNode(int cycleNumber) => new()
    {
        Header = $"サイクル #{cycleNumber}（実行中）",
        Detail = "実行中のサイクルです。完了すると正式な報告に置き換わります。",
    };

    internal static ReportNode BuildLiveAttemptNode(int attemptNumber) => new()
    {
        Header = LiveAttemptHeader(attemptNumber, 0),
        Detail = "実行中の試行です。ツール呼び出しが記録されるたびにステップが増えていきます。",
    };

    internal static string LiveAttemptHeader(int attemptNumber, int stepCount) =>
        $"試行 {attemptNumber}（実行中／ステップ {stepCount} 件）";

    internal static string FormatTokens(long input, long output, long total, long read, long write,
        bool hideEmptyCache = false)
    {
        var cache = !hideEmptyCache || read > 0 || write > 0
            ? $"（読 {read:N0}／書 {write:N0}）"
            : string.Empty;
        return $"入力 {input:N0}{cache} / 出力 {output:N0} / 合計 {total:N0}";
    }

    private static string FormatPhaseTokens(PhaseRecord phase) =>
        FormatTokens(phase.InputTokens, phase.OutputTokens, phase.TotalTokens,
            phase.CachedReadTokens, phase.CacheWriteTokens);

    internal static string FormatReportLine(CycleReport report, GoalFramework? framework)
    {
        var mark = report.CycleNumber == framework?.PendingAttentionCycleNumber
            ? "【確認待ち】"
            : report.SupervisorResponses.Count > 0
                ? "【対応済み】"
                : report.NeedsSupervisorAttention ? "【確認待ち】" : "【報告】";
        var usage = FormatTokens(report.InputTokens, report.OutputTokens, report.TotalTokens,
            report.CachedReadTokens, report.CacheWriteTokens, hideEmptyCache: true);
        var tokens = report.TotalTokens > 0
            ? $"（トークン {usage}）"
            : string.Empty;
        var scheduleMark = report.ScheduleRunNumber is { } runNumber
            ? $"【定時実行 第{runNumber}回】"
            : string.Empty;
        return $"#{report.CycleNumber} {mark}{scheduleMark} {report.ShortTermGoalTitle} - {report.CompletedSummary}{tokens}";
    }

    /// <summary>選択した報告の詳細テキスト（完了内容・方向確認と証拠・進捗・次案・変更提案・応答履歴・上司の介入）。</summary>
    internal static string FormatReportDetail(CycleReport report, GoalFramework? framework)
    {
        var lines = new List<string>
        {
            $"サイクル #{report.CycleNumber}（{report.StartedAt:yyyy/MM/dd HH:mm:ss} 〜 {report.FinishedAt:HH:mm:ss}）",
            $"結果: {report.Outcome} / {DirectionLabel(report.DirectionCheck)}",
        };
        if (report.ScheduleRunNumber is { } scheduleRunNumber)
        {
            lines.Add($"定時実行: 第{scheduleRunNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）");
        }
        lines.AddRange(new[]
        {
            "",
            "■ 短期ゴール",
            report.ShortTermGoalTitle,
            "",
            "■ 完了内容",
            report.CompletedSummary,
            "",
        });
        if (!string.IsNullOrWhiteSpace(report.FrontDeskHandover))
        {
            lines.AddRange(new[]
            {
                "■ 窓口への申し送り（プランナー報告）",
                report.FrontDeskHandover,
                "",
            });
        }
        if (report.DirectionCheck is not null)
        {
            lines.Add("■ 方向確認");
            lines.AddRange(FormatDirectionLines(report.DirectionCheck));
        }
        lines.Add("証拠（成果物の所在）:");
        lines.AddRange(report.VerificationEvidence.Select(e => $"- {e}"));
        if (report.GoalFeasibilityRecords.Count > 0)
        {
            lines.Add("");
            lines.Add("■ ゴールの実現可能性（申告と判断）");
            lines.AddRange(report.GoalFeasibilityRecords.SelectMany(FormatFeasibilityLines));
        }
        if (report.Attempts.Count == 1 && report.Attempts[0].Steps.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 実行ステップ（ワーカーの動き）");
            lines.AddRange(report.Attempts[0].Steps.Select(FormatStepLine));
        }
        lines.Add("");
        lines.Add("■ 長期ゴールへの進捗");
        lines.Add(report.ProgressNote);
        if (report.RoadmapStepTitle is not null)
        {
            lines.Add($"紐づくロードマップステップ: {report.RoadmapStepTitle}");
        }
        if (report.RoadmapNote is not null)
        {
            lines.Add("");
            lines.Add("■ ロードマップ");
            lines.Add(report.RoadmapNote);
        }
        if (report.LongTermGoalAchieved)
        {
            lines.Add("");
            if (report.ScheduleRunNumber is { } achievedRunNumber)
            {
                lines.Add("■ 定時実行 今回分達成");
                lines.Add($"第{achievedRunNumber}回の全ステップが完了し、今回分の完了条件を満たしたため達成と判定しました。次回発火まで待機します。");
            }
            else
            {
                lines.Add("■ 長期ゴール達成");
                lines.Add("全ステップが完了し、長期ゴールの完了条件を満たしたため達成と判定しました。次のゴールが登録されるまで待機します。");
            }
        }
        lines.Add("");
        lines.Add("■ 次の短期ゴール案");
        lines.Add(report.NextProposal);
        if (report.LongTermGoalChangeProposal is not null)
        {
            lines.Add("");
            lines.Add("■ 長期ゴール変更提案");
            lines.Add(report.LongTermGoalChangeProposal);
            if (!string.IsNullOrWhiteSpace(report.ProposedGoalTitle))
            {
                lines.Add($"新しいタイトル案: {report.ProposedGoalTitle}");
            }
        }
        if (report.EscalationReason is not null)
        {
            lines.Add("");
            lines.Add("■ 確認事項");
            lines.Add(report.EscalationReason);
        }
        if (report.NoEscalationReason is not null)
        {
            lines.Add("");
            lines.Add("■ 相談しなかった理由");
            lines.Add(report.NoEscalationReason);
        }
        lines.Add("");
        lines.Add("■ トークン");
        lines.Add(FormatTokens(report.InputTokens, report.OutputTokens, report.TotalTokens,
            report.CachedReadTokens, report.CacheWriteTokens));
        if (report.Phases.Count > 0)
        {
            lines.Add("");
            lines.Add("■ フェーズ内訳（作業単位の消費）");
            foreach (var phase in report.Phases)
            {
                var attemptText = phase.AttemptNumber is { } n ? $"試行{n} " : string.Empty;
                lines.Add($"- {attemptText}{phase.Name}（{phase.Role}）{FormatPhaseDuration(phase.DurationMilliseconds)}" +
                          $" {FormatPhaseTokens(phase)}");
                if (!string.IsNullOrWhiteSpace(phase.Summary))
                {
                    lines.Add($"  {phase.Summary}");
                }
                if (phase.KnowledgeCategories.Count > 0)
                {
                    lines.Add($"  渡したナレッジ: {string.Join("、", phase.KnowledgeCategories)}");
                }
                lines.AddRange(FormatPhaseTimingLines(phase, "  "));
            }
            // 計測サマリー（Issue #42）: このサイクルの時間の使い道と、
            // 直近サイクル分の役割別平均・最大（LLM待ち）
            var cycleCalls = report.Phases.SelectMany(p => p.ApiCalls).ToList();
            if (cycleCalls.Count > 0)
            {
                lines.Add("");
                lines.Add("■ 計測サマリー（時間の内訳）");
                var llmWait = report.Phases.Sum(p => p.LlmWaitMilliseconds);
                var toolTime = report.Phases.Sum(p => p.ToolMilliseconds);
                var phaseTotal = report.Phases.Sum(p => p.DurationMilliseconds);
                var other = Math.Max(0, phaseTotal - llmWait - toolTime);
                lines.Add($"このサイクル: API呼び出し {cycleCalls.Count} 回／" +
                          $"LLM待ち {FormatPhaseDuration(llmWait)}／" +
                          $"ツール実行 {FormatPhaseDuration(toolTime)}／" +
                          $"その他 {FormatPhaseDuration(other)}");
                var recentCalls = (framework?.Reports ?? new List<CycleReport>())
                    .OrderByDescending(r => r.CycleNumber).Take(10)
                    .SelectMany(r => r.Phases).SelectMany(p => p.ApiCalls).ToList();
                foreach (var summary in TimingSummary.AggregateByRole(recentCalls))
                {
                    lines.Add($"- {summary.Role}: 直近{Math.Min(10, framework?.Reports.Count ?? 0)}サイクルで " +
                              $"{summary.CallCount} 回／LLM待ち 平均 {FormatPhaseDuration(summary.AverageDurationMilliseconds)}" +
                              $"・最大 {FormatPhaseDuration(summary.MaxDurationMilliseconds)}／" +
                              $"入力 平均 {summary.AverageInputTokens:N0} トークン／" +
                              $"リクエスト 平均 {summary.AverageRequestChars:N0} 文字");
                }
                lines.Add("詳細な計測ログ: logs フォルダの timing-*.jsonl（1行1呼び出し）");
            }
        }
        if (report.SupervisorResponses.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 上司役の応答履歴");
            lines.AddRange(report.SupervisorResponses.Select(r =>
                $"- {SupervisorResponseLabel(r.Kind)}（{r.RespondedAt:yyyy/MM/dd HH:mm}、{r.RespondedBy}）" +
                (string.IsNullOrWhiteSpace(r.Note) ? string.Empty : $": {r.Note}")));
        }
        // このサイクルの時間帯に記録された介入と、報告自体に残された介入記録
        var cycleInterventions = (framework?.Interventions ?? new List<SupervisorIntervention>())
            .Where(i => i.OccurredAt >= report.StartedAt && i.OccurredAt <= report.FinishedAt)
            .ToList();
        if (report.InterventionNote is not null || cycleInterventions.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 上司の介入");
            if (report.InterventionNote is not null)
            {
                lines.Add(report.InterventionNote);
            }
            lines.AddRange(cycleInterventions.Select(i =>
                $"- [{InterventionKindLabel(i.Kind)}] {i.Detail}（{i.OccurredAt:yyyy/MM/dd HH:mm:ss}）"));
        }
        // このサイクルで起きた文脈圧縮（全役割）。ワーカー分は試行のステップ列にも
        // マーカーとして出るが、ここでは規模感つきでまとめて見せる
        var cycleCompactions = (framework?.CompactionEvents ?? new List<CompactionEvent>())
            .Where(e => e.CycleNumber == report.CycleNumber)
            .OrderBy(e => e.OccurredAt)
            .ToList();
        if (cycleCompactions.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 文脈圧縮");
            lines.AddRange(cycleCompactions.Select(e => $"- {FormatCompactionLine(e)}"));
        }
        // このサイクルの時間帯に追記された枠組みメモ（Issue #44）
        var cycleNotes = (framework?.Notes ?? new List<FrameworkNote>())
            .Where(n => n.RecordedAt >= report.StartedAt && n.RecordedAt <= report.FinishedAt)
            .OrderBy(n => n.RecordedAt)
            .ToList();
        if (cycleNotes.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 枠組みメモ（このサイクルで追記）");
            lines.AddRange(cycleNotes.Select(n => $"- {FrameworkNotes.FormatLine(n)}"));
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>介入履歴の種別ラベル（表示用）。</summary>
    internal static string InterventionKindLabel(SupervisorInterventionKind kind) => kind switch
    {
        SupervisorInterventionKind.Directive => "指示",
        SupervisorInterventionKind.Cancel => "中止",
        SupervisorInterventionKind.Pause => "一時停止",
        SupervisorInterventionKind.Resume => "再開",
        SupervisorInterventionKind.AttentionResponse => "確認応答",
        SupervisorInterventionKind.GoalAdded => "ゴール登録",
        SupervisorInterventionKind.GoalSwitched => "切り替え",
        SupervisorInterventionKind.GoalArchived => "アーカイブ",
        SupervisorInterventionKind.GoalPurposeUpdated => "目的更新",
        SupervisorInterventionKind.ScheduleAdded => "定時実行登録",
        SupervisorInterventionKind.ScheduleCancelled => "定時実行取消",
        SupervisorInterventionKind.GoalReopened => "再開・版上げ",
        SupervisorInterventionKind.GoalDerived => "派生登録",
        _ => kind.ToString(),
    };

    private static string DirectionLabel(DirectionCheckRecord? record) =>
        record is null ? DirectionText.Label(null) : $"方向確認: {DirectionText.Label(record)}";

    /// <summary>方向確認の記録を、報告詳細とゴールツリーで読める形に整形する（Issue #30）。</summary>
    private static List<string> FormatDirectionLines(DirectionCheckRecord record)
    {
        var lines = new List<string>
        {
            $"- {DirectionText.Label(record)}（{record.CheckedAt:yyyy/MM/dd HH:mm:ss}）",
        };
        if (!record.OnTrack && !string.IsNullOrWhiteSpace(record.DriftReason))
        {
            lines.Add($"  逸脱の理由: {record.DriftReason}");
        }
        if (!string.IsNullOrWhiteSpace(record.Evidence))
        {
            lines.Add($"  判定の根拠: {record.Evidence}");
        }
        if (!string.IsNullOrWhiteSpace(record.Notes))
        {
            lines.Add($"  {record.Notes}");
        }
        return lines;
    }

    /// <summary>
    /// 実現可能性の申告→判断1回分を、報告詳細とゴールツリーで読める形に整形する
    /// （Issue #27、#30 で再定義）。ゴールが修正された場合は修正前後の期待成果物を並べる。
    /// </summary>
    private static List<string> FormatFeasibilityLines(GoalFeasibilityRecord record)
    {
        var lines = new List<string>
        {
            $"- {record.Round}回目: {GoalCycleEngine.FeasibilityDecisionLabel(record.Decision)}" +
            $"（{record.DecisionReason}）",
        };
        lines.AddRange(record.Declarations.Select(d =>
            $"  申告: 「{d.Target}」: {d.Reason}"));
        if (record.Decision == GoalFeasibilityDecision.RevisedGoal)
        {
            lines.Add("  修正前の期待成果物:");
            lines.AddRange(record.ExpectedArtifactsBefore.Select(c => $"  - {c}"));
            lines.Add("  修正後の期待成果物:");
            lines.AddRange(record.ExpectedArtifactsAfter.Select(c => $"  - {c}"));
        }
        if (record.Decision == GoalFeasibilityDecision.ChangedSkill)
        {
            lines.Add($"  スキル: {record.SkillBefore ?? "（指定なし）"} → {record.SkillAfter ?? "（指定なし）"}");
        }
        return lines;
    }

    private static string StepHeader(AttemptStep step) =>
        $"{step.Sequence}. {step.ToolName}（{(step.Succeeded ? "成功" : "失敗")}）{step.ArgumentsSummary}";

    private static string FormatStepLine(AttemptStep step) =>
        CompactionMarker.IsMarker(step)
            ? $"- 文脈圧縮: {step.ResultSummary}"
            : $"- {StepHeader(step)} → {step.ResultSummary}";

    internal static string SupervisorResponseLabel(SupervisorResponseKind kind) => kind switch
    {
        SupervisorResponseKind.Approve => "承認",
        SupervisorResponseKind.Redirect => "方向修正",
        SupervisorResponseKind.Retry => "やり直し",
        SupervisorResponseKind.UpdateGoal => "ゴール更新",
        _ => kind.ToString(),
    };

    /// <summary>文脈圧縮1件の1行表示（ツリー見出し・報告詳細で共用）。</summary>
    internal static string FormatCompactionLine(CompactionEvent compactionEvent)
    {
        var cycle = compactionEvent.CycleNumber > 0 ? $"サイクル #{compactionEvent.CycleNumber}／" : string.Empty;
        var attempt = compactionEvent.AttemptNumber is { } a ? $"試行 {a}／" : string.Empty;
        return $"文脈圧縮（{GoalCycleEngine.CompactionRoleLabel(compactionEvent.Role)}）" +
               $"{compactionEvent.OccurredAt:HH:mm:ss}／{cycle}{attempt}" +
               CompactionMarker.BuildSummary(
                   compactionEvent.SummaryInputTokens, compactionEvent.PostCompactionInputTokens);
    }

    internal static ReportNode BuildReportNode(CycleReport report, GoalFramework? framework)
    {
        var tagLines = new List<string>
        {
            $"サイクル #{report.CycleNumber}（{report.StartedAt:yyyy/MM/dd HH:mm:ss} 〜 {report.FinishedAt:HH:mm:ss}）",
            $"結果: {report.Outcome}／{DirectionLabel(report.DirectionCheck)}",
            $"完了内容: {report.CompletedSummary}",
            $"試行回数: {report.Attempts.Count}",
        };
        if (report.DirectionCheck is not null)
        {
            tagLines.Add("方向確認:");
            tagLines.AddRange(FormatDirectionLines(report.DirectionCheck));
        }
        if (report.RoadmapStepTitle is not null)
        {
            tagLines.Add($"紐づくロードマップステップ: {report.RoadmapStepTitle}");
        }
        if (report.RoadmapNote is not null)
        {
            tagLines.Add($"ロードマップ: {report.RoadmapNote}");
        }
        if (report.ScheduleRunNumber is { } runNumber)
        {
            tagLines.Add($"定時実行: 第{runNumber}回（発火 {report.ScheduleScheduledFor:yyyy/MM/dd HH:mm}）");
        }
        if (report.LongTermGoalAchieved)
        {
            tagLines.Add(report.ScheduleRunNumber is not null
                ? "このサイクルで定時実行の今回分を達成し、次回待ちへ戻りました。"
                : "このサイクルで長期ゴールを達成しました。");
        }
        var node = new ReportNode
        {
            Header = $"サイクル #{report.CycleNumber}" +
                     (report.ScheduleRunNumber is { } headerRun
                         ? $"【定時実行 第{headerRun}回】"
                         : string.Empty) +
                     $"（{report.Outcome}／{DirectionLabel(report.DirectionCheck)}）",
            Detail = string.Join(Environment.NewLine, tagLines),
        };
        // 実現可能性の確認が上限に達した場合は実行フェーズがなく、試行を報告直下に表示する。
        var attachedAttempts = new HashSet<int>();
        foreach (var phase in report.Phases)
        {
            var phaseNode = BuildPhaseNode(phase);
            if (phase.Kind == CyclePhaseKind.Executing && phase.AttemptNumber is { } attemptNumber)
            {
                var attempt = report.Attempts.FirstOrDefault(a => a.AttemptNumber == attemptNumber);
                if (attempt is not null)
                {
                    phaseNode.Children.Add(BuildAttemptNode(attempt));
                    attachedAttempts.Add(attemptNumber);
                }
            }
            node.Children.Add(phaseNode);
        }
        foreach (var attempt in report.Attempts.Where(a => !attachedAttempts.Contains(a.AttemptNumber)))
        {
            node.Children.Add(BuildAttemptNode(attempt));
        }
        // ゴールの実現可能性の申告と判断（Issue #27、#30 で再定義）。フェーズノードにも
        // 出るが、修正前後の期待成果物まで見えるよう専用ノードもぶら下げる
        foreach (var record in report.GoalFeasibilityRecords)
        {
            node.Children.Add(new ReportNode
            {
                Header = $"ゴールの実現可能性 {record.Round}回目: " +
                         GoalCycleEngine.FeasibilityDecisionLabel(record.Decision),
                Detail = string.Join(Environment.NewLine, FormatFeasibilityLines(record)),
            });
        }
        // このサイクルで起きた文脈圧縮（プランナー／窓口分）の行をぶら下げる。
        // ワーカー分は試行のステップ列の先頭にマーカーとして出るため、ここには出さない
        foreach (var compactionEvent in (framework?.CompactionEvents ?? new List<CompactionEvent>())
                     .Where(e => e.CycleNumber == report.CycleNumber
                                 && e.Role != CompactionRole.Worker)
                     .OrderBy(e => e.OccurredAt))
        {
            node.Children.Add(new ReportNode
            {
                Header = FormatCompactionLine(compactionEvent),
                Detail = $"{compactionEvent.OccurredAt:yyyy/MM/dd HH:mm:ss}\n" +
                      CompactionMarker.BuildSummary(
                          compactionEvent.SummaryInputTokens,
                          compactionEvent.PostCompactionInputTokens),
            });
        }
        return node;
    }

    /// <summary>フェーズ所要時間の表示（1分以上は 分秒、それ未満は秒）。</summary>
    private static string FormatPhaseDuration(double durationMilliseconds)
    {
        var elapsed = TimeSpan.FromMilliseconds(durationMilliseconds);
        return elapsed.TotalMinutes >= 1
            ? $"{(int)elapsed.TotalMinutes}分{elapsed.Seconds}秒"
            : $"{elapsed.TotalSeconds:0.0}秒";
    }

    /// <summary>
    /// フェーズの計測表示（Issue #42）: API呼び出し回数、LLM待ち／ツール実行／
    /// その他の時間内訳と、最大リクエストの文脈内訳（何が入力を膨らませているか）。
    /// 計測記録が無いフェーズでは空を返す。
    /// </summary>
    private static IEnumerable<string> FormatPhaseTimingLines(PhaseRecord phase, string indent)
    {
        if (phase.ApiCalls.Count == 0)
        {
            yield break;
        }
        var other = Math.Max(0,
            phase.DurationMilliseconds - phase.LlmWaitMilliseconds - phase.ToolMilliseconds);
        yield return $"{indent}計測: API呼び出し {phase.ApiCalls.Count} 回／" +
                     $"LLM待ち {FormatPhaseDuration(phase.LlmWaitMilliseconds)}／" +
                     $"ツール実行 {FormatPhaseDuration(phase.ToolMilliseconds)}／" +
                     $"その他 {FormatPhaseDuration(other)}";
        var largest = phase.ApiCalls.OrderByDescending(c => c.RequestChars).First();
        if (largest.ContextBreakdown.Count > 0)
        {
            var parts = string.Join("、", largest.ContextBreakdown
                .OrderByDescending(p => p.Chars)
                .Select(p => $"{p.Label} {p.Chars:N0}字"));
            yield return $"{indent}文脈内訳（最大リクエスト {largest.RequestChars:N0}字）: {parts}";
        }
    }

    /// <summary>
    /// フェーズノード。見出しに所要時間とトークン（入力／出力）を含め、
    /// 詳細に役割・開始時刻・キャッシュ内訳・要約を出す。
    /// </summary>
    internal static ReportNode BuildPhaseNode(PhaseRecord phase)
    {
        var lines = new List<string>
        {
            $"{phase.Name}（役割: {phase.Role}）",
            $"開始: {phase.StartedAt:yyyy/MM/dd HH:mm:ss}／所要: {FormatPhaseDuration(phase.DurationMilliseconds)}",
            $"トークン: {FormatPhaseTokens(phase)}",
        };
        if (phase.AttemptNumber is { } attemptNumber)
        {
            lines.Add($"試行: {attemptNumber}");
        }
        if (!string.IsNullOrWhiteSpace(phase.Summary))
        {
            lines.Add($"要約: {phase.Summary}");
        }
        if (phase.KnowledgeCategories.Count > 0)
        {
            lines.Add($"渡したナレッジ: {string.Join("、", phase.KnowledgeCategories)}");
        }
        lines.AddRange(FormatPhaseTimingLines(phase, string.Empty));
        return new ReportNode
        {
            Header = $"フェーズ: {phase.Name}（{phase.Role}／{FormatPhaseDuration(phase.DurationMilliseconds)}" +
                     $"／入力 {phase.InputTokens:N0} / 出力 {phase.OutputTokens:N0}）",
            Detail = string.Join(Environment.NewLine, lines),
        };
    }

    private static ReportNode BuildAttemptNode(CycleAttempt attempt)
    {
        var lines = new List<string>
        {
            $"試行 {attempt.AttemptNumber}（{DirectionLabel(attempt.DirectionCheck)}）",
            $"実行概要: {attempt.ExecutionSummary}",
        };
        if (attempt.DirectionCheck is not null)
        {
            lines.Add("方向確認:");
            lines.AddRange(FormatDirectionLines(attempt.DirectionCheck));
        }
        lines.Add("証拠（成果物の所在）:");
        lines.AddRange(attempt.Evidence.Select(e => $"- {e}"));
        lines.Add($"ステップ数: {attempt.Steps.Count}");
        lines.Add($"トークン: 入力 {attempt.InputTokens:N0} / 出力 {attempt.OutputTokens:N0} / 合計 {attempt.TotalTokens:N0}");
        var node = new ReportNode
        {
            Header = $"試行 {attempt.AttemptNumber}（{DirectionLabel(attempt.DirectionCheck)}／ステップ {attempt.Steps.Count} 件）",
            Detail = string.Join(Environment.NewLine, lines),
        };
        foreach (var step in attempt.Steps)
        {
            node.Children.Add(BuildStepNode(step));
        }
        return node;
    }

    internal static ReportNode BuildStepNode(AttemptStep step)
    {
        if (CompactionMarker.IsMarker(step))
        {
            // 文脈圧縮のマーカー行: 連番や成否ではなく、圧縮の発生と規模感を見せる
            return new ReportNode
            {
                Header = $"文脈圧縮: {step.ResultSummary}",
                Detail = string.Join(Environment.NewLine, new[]
                {
                    "文脈圧縮（要約圧縮）がこの試行の呼び出し冒頭で発生しました。",
                    $"時刻: {step.StartedAt:yyyy/MM/dd HH:mm:ss}",
                    step.ResultSummary,
                }),
            };
        }
        var header = StepHeader(step);
        return new ReportNode
        {
            Header = header.Length <= 90 ? header : header[..90] + "…",
            Detail = string.Join(Environment.NewLine, new[]
            {
                $"ツール: {step.ToolName}（{(step.Succeeded ? "成功" : "失敗")}）",
                $"時刻: {step.StartedAt:yyyy/MM/dd HH:mm:ss}／所要: {step.DurationMilliseconds:0} ms",
                $"引数: {step.ArgumentsSummary}",
                $"結果: {step.ResultSummary}",
            }),
        };
    }
}
