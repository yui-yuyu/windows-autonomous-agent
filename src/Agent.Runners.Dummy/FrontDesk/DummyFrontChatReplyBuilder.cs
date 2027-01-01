using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Models;

namespace Agent.Runners.Dummy.FrontDesk;

internal static class DummyFrontChatReplyBuilder
{
    internal static FrontDeskReply Build(
        DummyFrontChatContext context, CycleReport? pending, string? toolResult)
    {
        if (toolResult is not null)
        {
            return new FrontDeskReply(
                $"（ダミー窓口）{StripInternalMemo(toolResult)}", TokenUsage.Zero);
        }
        return new FrontDeskReply(
            BuildDummyFrontReply(context.State, context.CurrentPhase, context.RunState, context.LoopError,
                pending, context.Text),
            TokenUsage.Zero);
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
        CycleReport? pending, string userText)
    {
        if (IsDummyGreeting(userText))
        {
            return "（ダミー窓口）もしもし、聞こえています。" +
                   "何かお手伝いしましょうか？";
        }
        if (!IsDummyStatusQuery(userText))
        {
            return "（ダミー窓口）承知しました。作業の依頼や、状況の確認をどうぞ。" +
                   "ダミー窓口では「ゴール追加: タイトル」の形式でも受け付けます。";
        }
        var lines = new List<string>();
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
        if (pending is not null)
        {
            lines.Add("確認をお願いしている事項があります。" +
                      "「承認」「方向修正: 内容」「やり直し」「ゴール更新」のいずれかで応答できます。");
        }
        else
        {
            lines.Add("現在、確認をお願いしている事項はありません。");
        }
        return string.Join("\n", lines);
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
}
