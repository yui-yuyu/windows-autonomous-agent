using System.IO;
using System.Text.RegularExpressions;

namespace Agent.App;

/// <summary>セッションログとは別に、画面の例外を記録する。</summary>
internal static class DiagnosticLog
{
    public static string? Write(string operation, Exception exception, string? directory = null)
    {
        try
        {
            // 起動中の例外では .env を再度読み込まないよう AgentSettings を生成しない。
            directory ??= Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "WindowsAutonomousAgent", "logs");
            var path = Path.Combine(directory, "diagnostics.log");
            var details = MaskSecrets(exception.ToString());
            Directory.CreateDirectory(directory);
            File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {operation}\n{details}\n\n");
            return path;
        }
        catch
        {
            // ログ出力の失敗で元の例外の通知を妨げない。
            return null;
        }
    }

    private static string MaskSecrets(string details)
    {
        // 内部例外を含め、メッセージに値だけが埋め込まれた場合も伏せる。
        foreach (string name in Environment.GetEnvironmentVariables().Keys)
        {
            if (Regex.IsMatch(name, "KEY|TOKEN|SECRET|PASSWORD|HEADERS|QUERY|PROXY|CONNECTION_STRING",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                && Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
            {
                details = details.Replace(value, "********", StringComparison.Ordinal);
            }
        }
        // ヘッダーや URL のクエリは個々の値を判別せず、行末まで伏せる。
        return Regex.Replace(details,
            @"(api[_-]?key|authorization|bearer\s|password|secret|token\s*[:=]|https?://)[^\r\n]*",
            "********", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
