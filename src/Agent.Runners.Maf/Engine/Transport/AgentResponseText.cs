using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Transport;

/// <summary>
/// エージェント応答から相手へ出す最終文を取り出す（Issue #49）。
/// AgentResponse.Text は応答内の全メッセージのテキストを連結するため、
/// ツール実行前の前置き（「承知しました。まず確認します」等）と実行後の
/// 最終文（「受け付けました」）が1つの吹き出しで二重に繰り返されてしまう。
/// 最後のツール呼び出し／ツール結果より後にある assistant テキストだけを
/// 最終文とし、それ以前の中間テキストは表示・履歴へ出さない。
/// ツールを使わなかった応答では全 assistant テキストが最終文になる。
/// 中間テキスト自体はモデル側セッション履歴に残るため、文脈は失われない。
/// </summary>
public static class AgentResponseText
{
    public static string ExtractFinalText(AgentResponse response)
    {
        var messages = response.Messages;
        if (messages is null || messages.Count == 0)
        {
            return response.Text ?? string.Empty;
        }

        var lastToolIndex = -1;
        for (var i = 0; i < messages.Count; i++)
        {
            if (IsToolMessage(messages[i]))
            {
                lastToolIndex = i;
            }
        }

        var parts = new List<string>();
        for (var i = lastToolIndex + 1; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.Role != ChatRole.Assistant)
            {
                continue;
            }
            var text = message.Text?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                parts.Add(text);
            }
        }

        // 最終文が取れない形（ツール結果で終わる等）では従来の連結へ戻し、
        // 空の返答で止めない
        return parts.Count == 0
            ? response.Text ?? string.Empty
            : string.Join("\n", parts);
    }

    private static bool IsToolMessage(ChatMessage message) =>
        message.Role == ChatRole.Tool ||
        message.Contents.Any(content =>
            content is FunctionCallContent or FunctionResultContent);
}
