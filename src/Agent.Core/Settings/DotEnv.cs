namespace Agent.Core.Settings;

/// <summary>
/// 軽量な .env ローダ。実環境変数が未設定の項目を補うためだけに使う（優先順位: 実環境変数 > .env）。
/// 探索順は「アプリ実行ファイルの隣（AppContext.BaseDirectory）→ カレントディレクトリ →
/// %AppData%\WindowsAutonomousAgent\.env」で、最初に見つかった1ファイルだけを読む。
/// 形式は KEY=VALUE のみ（# コメント行・空行は無視、値の前後の空白と引用符は除去）。
/// 読み込んだ値をログ等に出してはいけない（キー等の秘密情報を含み得るため）。
/// </summary>
internal static class DotEnv
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Cache = new(Load);

    /// <summary>AgentSettings の初期化時に .env を読み込ませるための入口。</summary>
    internal static void EnsureLoaded() => _ = Cache.Value;

    /// <summary>.env に定義された値を返す（無ければ null）。</summary>
    internal static string? Get(string name) =>
        Cache.Value.TryGetValue(name, out var value) ? value : null;

    private static IReadOnlyDictionary<string, string> Load()
    {
        foreach (var path in CandidatePaths())
        {
            if (File.Exists(path))
            {
                return Parse(path);
            }
        }
        return new Dictionary<string, string>();
    }

    private static IEnumerable<string> CandidatePaths()
    {
        yield return Path.Combine(AppContext.BaseDirectory, ".env");
        yield return Path.Combine(Directory.GetCurrentDirectory(), ".env");
        yield return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WindowsAutonomousAgent", ".env");
    }

    private static IReadOnlyDictionary<string, string> Parse(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }
            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }
            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (value.Length >= 2 &&
                ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
            {
                value = value[1..^1];
            }
            if (key.Length > 0)
            {
                values[key] = value;
            }
        }
        return values;
    }
}
