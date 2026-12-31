namespace Agent.Core.Tools;

internal static class ToolNotification
{
    internal static void Notify(Action<string>? onToolCalled, string toolName)
    {
        try
        {
            onToolCalled?.Invoke(toolName);
        }
        catch
        {
            // 通知の失敗でツール呼び出しを止めない
        }
    }
}
