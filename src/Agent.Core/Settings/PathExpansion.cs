using System.Text.RegularExpressions;

namespace Agent.Core.Settings;

/// <summary>
/// パス設定の展開。先頭の ~（ホームフォルダ）と %VAR% 形式の環境変数を
/// 解決する。folders.json の path と AGENT_WORK_ROOT 等のパス設定で共通に使う。
/// </summary>
public static partial class PathExpansion
{
    /// <summary>
    /// ~ と %VAR% を展開する。未定義の環境変数はそのまま残し、
    /// <paramref name="unresolvedVariables"/> に名前を返す（呼び出し側で
    /// 警告・無効化の判断に使う）。
    /// </summary>
    public static string Expand(string path, out IReadOnlyList<string> unresolvedVariables)
        => Expand(path, out unresolvedVariables, Environment.GetEnvironmentVariable);

    internal static string Expand(string path, out IReadOnlyList<string> unresolvedVariables,
        Func<string, string?> variable)
    {
        var unresolved = new List<string>();
        var result = path.Trim();

        // 先頭の ~ はホームフォルダ。~ 単独、~/...、~\... のみ対象
        // （~user 形式は扱わない）
        if (result == "~" || result.StartsWith("~/", StringComparison.Ordinal)
            || result.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(home))
            {
                home = variable("HOME") ?? string.Empty;
            }
            if (!string.IsNullOrEmpty(home))
            {
                result = result.Length == 1
                    ? home
                    : Path.Combine(home, result[2..]);
            }
        }

        result = VariablePattern().Replace(result, match =>
        {
            var name = match.Groups[1].Value;
            var value = variable(name);
            if (value is null)
            {
                if (!unresolved.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    unresolved.Add(name);
                }
                return match.Value;
            }
            return value;
        });

        unresolvedVariables = unresolved;
        return result;
    }

    /// <summary>展開して絶対パスへ正規化する（未定義変数はそのまま残る）。</summary>
    public static string ExpandToFullPath(string path) =>
        Path.GetFullPath(Expand(path, out _));

    [GeneratedRegex("%([^%]+)%")]
    private static partial Regex VariablePattern();
}
