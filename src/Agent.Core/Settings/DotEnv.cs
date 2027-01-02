namespace Agent.Core.Settings;

/// <summary>
/// 軽量な .env ローダ。
/// 正の置き場所は実行ファイル（exe）と同じフォルダで、探索順は
/// 「exe と同じフォルダ（AppContext.BaseDirectory）→ %AppData%\WindowsAutonomousAgent\.env」。
/// 最初に見つかった1ファイルだけを読む。カレントディレクトリは起動方法で変わるため見ない。
/// 形式は KEY=VALUE のみ（# コメント行・空行は無視、値の前後の空白と引用符は除去）。
/// 読み込んだ値はログ等に出してはいけない（キー等の秘密情報を含み得るため）。
/// </summary>
public static class DotEnv
{
    private static readonly Lazy<IReadOnlyDictionary<string, string>> Cache = new(Load);
    private static string? _sourcePath;

    /// <summary>実際に読み込んだ .env のパス（見つからなければ null）。設定画面の表示用。</summary>
    public static string? SourcePath
    {
        get
        {
            _ = Cache.Value;
            return _sourcePath;
        }
    }

    /// <summary>AgentSettings の初期化時に .env を読み込ませるための入口。</summary>
    internal static void EnsureLoaded() => _ = Cache.Value;

    /// <summary>.env に定義された値を返す（無ければ null）。</summary>
    internal static string? Get(string name) =>
        Cache.Value.TryGetValue(name, out var value) ? value : null;

    /// <summary>
    /// .env の全キーをプロセス環境変数へ適用する（アプリ起動直後に1回だけ呼ぶ想定）。
    /// 実環境変数に同名キーが既にある場合は絶対に上書きしない（優先順位: 実環境変数 > .env）。
    /// 対象はプロセススコープのみで、ユーザー／マシンスコープには書き込まない。
    /// これにより AZURE_OPENAI_* に限らず https_proxy / http_proxy / no_proxy 等の任意のキーが
    /// プログラム全体で有効になる（HttpClient.DefaultProxy がプロキシ環境変数を拾うのは
    /// 初回 HTTP 利用時なので、起動の最初に適用することが重要）。
    /// 戻り値は適用したキー名の一覧（値そのものは返さない・出さない）。
    /// </summary>
    public static IReadOnlyList<string> ApplyToProcessEnvironment()
    {
        var applied = new List<string>();
        foreach (var (key, value) in Cache.Value)
        {
            if (Environment.GetEnvironmentVariable(key) is null)
            {
                Environment.SetEnvironmentVariable(key, value);
                applied.Add(key);
            }
        }
        return applied;
    }

    private static IReadOnlyDictionary<string, string> Load()
    {
        foreach (var path in CandidatePaths())
        {
            if (File.Exists(path))
            {
                _sourcePath = path;
                return Parse(path);
            }
        }
        return new Dictionary<string, string>();
    }

    internal static IEnumerable<string> CandidatePaths() => CandidatePaths(
        AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>探索候補（exe と同じフォルダ → %AppData% 配下）。テスト用の口も兼ねる。</summary>
    internal static IEnumerable<string> CandidatePaths(string baseDirectory, string appDataDirectory)
    {
        yield return Path.Combine(baseDirectory, ".env");
        yield return Path.Combine(appDataDirectory, "WindowsAutonomousAgent", ".env");
    }

    internal static IReadOnlyDictionary<string, string> Parse(string path)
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
