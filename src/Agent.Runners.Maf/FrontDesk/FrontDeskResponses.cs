using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Settings;

namespace Agent.Runners.Maf.FrontDesk;

// 解釈・例外処理は会話ロックの外。通常会話の保存後に返答を整形する。
internal sealed class ChatResponseMiddleware(AgentSettings _settings, IAgentCallObserver observer)
    : ITurnMiddleware<FrontChatContext, FrontDeskReply>
{
    public async Task<FrontDeskReply> InvokeAsync(
        FrontChatContext context, TurnDelegate<FrontChatContext, FrontDeskReply> next,
        CancellationToken cancellationToken)
    {
        try
        {
            var reply = await next(context, cancellationToken);
            return reply with { Text = reply.Text.Trim() };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            observer.OnDiagnosticLog(
                $"窓口の実行でエラーのため、応答を止めます: " +
                $"{ex.GetType().Name}: {ex.Message}");
            // 汎用メッセージだけでは切り分けられないため、プロバイダ・モデル・
            // 例外の種類と発生箇所（内側例外のスタック先頭数フレーム）を
            // 付けた例外に包んで返す。FormatException のように発生箇所が
            // メッセージに現れない例外でも一発で特定できるようにする
            var innermost = ex;
            while (innermost.InnerException is { } inner)
            {
                innermost = inner;
            }
            var frames = (innermost.StackTrace ?? ex.StackTrace ?? string.Empty)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Take(8);
            throw new InvalidOperationException(
                $"窓口応答の取得に失敗しました" +
                $"（{_settings.ResolvedModelProvider} / {_settings.ResolvedModelName}）: " +
                $"{ex.GetType().Name}: {ex.Message}" +
                $" [最内: {innermost.GetType().Name}: {innermost.Message}]" +
                $" [{string.Join(" <- ", frames)}]",
                ex);
        }
    }
}

internal sealed class ReportDeliveryMiddleware(FrontDeskSessions sessions, IAgentCallObserver observer)
    : ITurnMiddleware<FrontReportContext, FrontDeskReply?>
{
    public async Task<FrontDeskReply?> InvokeAsync(
        FrontReportContext context, TurnDelegate<FrontReportContext, FrontDeskReply?> next,
        CancellationToken cancellationToken)
    {
        context.Prompt = FrontDeskPrompts.BuildReport(context.Request);
        try
        {
            var reply = await sessions.Conversations.RunTurnAsync(
                context.Request.Conversation.ConversationKey, _ => next(context, cancellationToken),
                cancellationToken, ephemeral: true);
            return string.IsNullOrWhiteSpace(reply?.Text) ? null : reply with { Text = reply.Text.Trim() };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 使い捨てセッションのため、通常会話の履歴には触らない
            observer.OnDiagnosticLog(
                $"配達文の生成に失敗したため、決定的な報告文へフォールバックします: {ex.Message}");
            return null;
        }
    }
}
