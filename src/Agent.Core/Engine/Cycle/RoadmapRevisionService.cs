using Agent.Core.Engine.Runners.Planner;
using Agent.Core.Models;

namespace Agent.Core.Engine.Cycle;

internal static class RoadmapRevisionService
{
    internal sealed record Plan(List<RoadmapStep> Steps, string Summary);

    // 提案順に作業コピーを更新する。後続の参照・順序は直前の変更後の状態で判定する。
    internal static Plan? CreatePlan(
        Roadmap roadmap, RoadmapRevisionProposal revision, out string blockedReason)
    {
        if (revision.Revisions.Count == 0)
        {
            blockedReason = "改訂内容がありません。";
            return null;
        }

        var steps = roadmap.Steps.OrderBy(s => s.Order).Select(s => new RoadmapStep
        {
            Id = s.Id,
            Order = s.Order,
            Title = s.Title,
            CompletionCriteria = [.. s.CompletionCriteria],
            Status = s.Status,
            EvaluatedAt = s.EvaluatedAt,
            EvaluationNote = s.EvaluationNote,
        }).ToList();
        var summaryLines = new List<string>();
        foreach (var item in revision.Revisions)
        {
            var target = item.StepId is null ? null : steps.FirstOrDefault(s => s.Id == item.StepId);
            switch (item.Kind)
            {
                case RoadmapRevisionKind.RefineCriteria:
                {
                    var step = target;
                    if (step is null)
                    {
                        blockedReason = "完了条件の具体化の対象ステップが見つかりません。";
                        return null;
                    }
                    if (step.Status == RoadmapStepStatus.Completed)
                    {
                        blockedReason = $"完了済みステップ『{step.Title}』の完了条件は変更できません。";
                        return null;
                    }
                    if (step.Status == RoadmapStepStatus.InProgress)
                    {
                        // 作業が始まった対象の物差しは、作業の途中で変えない。
                        // 進行中ステップの完了条件の変更は自動適用せず、確認待ちへ回す
                        // （未着手ステップへの具体化は従来どおり自動適用でよい）。
                        blockedReason = $"進行中ステップ『{step.Title}』の完了条件は、作業の途中で物差しを変えないため自動適用できません。";
                        return null;
                    }
                    if (item.CompletionCriteria is null || !item.CompletionCriteria.Any(c => !string.IsNullOrWhiteSpace(c)))
                    {
                        blockedReason = "完了条件の具体化に新しい完了条件が含まれていません。";
                        return null;
                    }
                    step.CompletionCriteria = CleanCriteria(item.CompletionCriteria);
                    summaryLines.Add($"ステップ{step.Order}『{step.Title}』の完了条件を具体化");
                    break;
                }
                case RoadmapRevisionKind.SplitStep:
                {
                    var step = target;
                    if (step is null)
                    {
                        blockedReason = "分割の対象ステップが見つかりません。";
                        return null;
                    }
                    if (step.Status == RoadmapStepStatus.Completed)
                    {
                        blockedReason = $"完了済みステップ『{step.Title}』は分割できません。";
                        return null;
                    }
                    if (item.NewSteps is null || item.NewSteps.Count == 0
                        || item.NewSteps.Any(s => string.IsNullOrWhiteSpace(s.Title)))
                    {
                        blockedReason = "分割先のステップが正しく含まれていません。";
                        return null;
                    }
                    var index = steps.IndexOf(step);
                    var drafts = item.NewSteps;
                    var replacements = drafts.Select(CreateStep).ToList();
                    replacements[0].Status = step.Status;
                    steps.RemoveAt(index);
                    steps.InsertRange(index, replacements);
                    summaryLines.Add(
                        $"ステップ{step.Order}『{step.Title}』を {drafts.Count} 件へ分割" +
                        $"（{string.Join("／", replacements.Select(s => s.Title))}）");
                    break;
                }
                case RoadmapRevisionKind.AddStep:
                {
                    if (item.StepId is not null && target is null)
                    {
                        blockedReason = "ステップ追加の挿入位置が見つかりません。";
                        return null;
                    }
                    if (item.NewSteps is null || item.NewSteps.Count == 0
                        || item.NewSteps.Any(s => string.IsNullOrWhiteSpace(s.Title)))
                    {
                        blockedReason = "追加するステップが正しく含まれていません。";
                        return null;
                    }
                    var additions = item.NewSteps.Select(CreateStep).ToList();
                    steps.InsertRange(target is null ? steps.Count : steps.IndexOf(target) + 1, additions);
                    summaryLines.Add($"ステップを追加（{string.Join("／", additions.Select(s => s.Title))}）");
                    break;
                }
                case RoadmapRevisionKind.ReorderSteps:
                {
                    if (item.StepOrder is null
                        || item.StepOrder.Count != steps.Count
                        || !steps.Select(s => s.Id).ToHashSet().SetEquals(item.StepOrder)
                        || item.StepOrder.Distinct().Count() != steps.Count)
                    {
                        blockedReason = "順序変更のステップ並びが現在のロードマップと一致しません。";
                        return null;
                    }
                    // 完了済みステップは同じ位置にいなければならない（履歴を動かさない）
                    for (var i = 0; i < steps.Count; i++)
                    {
                        if (steps[i].Status == RoadmapStepStatus.Completed
                            && item.StepOrder[i] != steps[i].Id)
                        {
                            blockedReason = $"完了済みステップ『{steps[i].Title}』の位置は変更できません。";
                            return null;
                        }
                    }
                    var byId = steps.ToDictionary(s => s.Id);
                    steps = item.StepOrder.Select(id => byId[id]).ToList();
                    summaryLines.Add("未着手ステップの順序を変更");
                    break;
                }
                case RoadmapRevisionKind.ChangeCompletedStep:
                    blockedReason = "完了済みステップの変更が含まれています。";
                    return null;
                case RoadmapRevisionKind.ChangeGoalCriteria:
                    blockedReason = "長期ゴールの完了条件の変更が含まれています。";
                    return null;
                default:
                    blockedReason = $"未知の改訂種別（{item.Kind}）が含まれています。";
                    return null;
            }
            for (var i = 0; i < steps.Count; i++)
            {
                steps[i].Order = i + 1;
            }
        }

        blockedReason = string.Empty;
        return new Plan(steps, string.Join("／", summaryLines));
    }

    private static RoadmapStep CreateStep(RoadmapStepDraft draft) => new()
    {
        Title = draft.Title.Trim(),
        CompletionCriteria = CleanCriteria(draft.CompletionCriteria),
    };

    private static List<string> CleanCriteria(IEnumerable<string> criteria) =>
        criteria.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
}
