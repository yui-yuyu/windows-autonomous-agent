using System.Text.Json;

namespace Agent.Core.Settings;

/// <summary>作業フォルダのアクセス可否。</summary>
public enum WorkFolderMode
{
    /// <summary>読み取りのみ。書き込みはコードで遮断する。</summary>
    ReadOnly,

    /// <summary>読み書き可。</summary>
    ReadWrite,
}

/// <summary>作業対象フォルダ1件（絶対パス＋モード）。</summary>
public sealed record WorkFolder(string Path, WorkFolderMode Mode)
{
    public bool IsReadWrite => Mode == WorkFolderMode.ReadWrite;

    /// <summary>プロンプト・画面表示用の短い表記。</summary>
    public string Describe() =>
        $"{Path}（{(IsReadWrite ? "読み書き" : "読み取りのみ")}）";
}

/// <summary>
/// 作業対象フォルダの解決結果。
/// folders.json があればそれが正（AGENT_WORK_ROOT と併用しない）。
/// 無ければ従来の作業ルート単一フォルダとして扱う（FromFoldersJson=false。
/// この場合の共有領域の扱いは従来どおり読み取り＋書き込み振り替え）。
/// </summary>
public sealed class WorkFoldersConfig
{
    public required IReadOnlyList<WorkFolder> Folders { get; init; }

    /// <summary>folders.json から読んだ場合のそのパス（無ければ null）。</summary>
    public string? SourcePath { get; init; }

    /// <summary>不正な項目・フォールバック等の警告（起動は止めない）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public bool FromFoldersJson => SourcePath is not null;

    /// <summary>
    /// folders.json の有効な項目が実際に効いているか。
    /// 不正・全滅で従来作業ルートへフォールバックした場合は false で、
    /// 共有領域の扱いも従来どおり（読み取り＋書き込み振り替え）になる。
    /// </summary>
    public bool UseExplicitFolders { get; init; }

    /// <summary>
    /// 主フォルダ（相対パスの基準・CLI の作業ディレクトリ）。
    /// 先頭の読み書きフォルダ、無ければ先頭。
    /// </summary>
    public WorkFolder Primary =>
        Folders.FirstOrDefault(f => f.IsReadWrite) ?? Folders[0];

    /// <summary>画面ステータス用の要約（どちらが効いているか分かる形）。</summary>
    public string Summary => UseExplicitFolders
        ? $"対象フォルダ: folders.json（{SourcePath}）: " +
          string.Join(" / ", Folders.Select(f => f.Describe()))
        : FromFoldersJson
            ? $"対象フォルダ: {Primary.Path}（作業ルート。folders.json は無効のため未使用）"
            : $"対象フォルダ: {Primary.Path}（作業ルート。folders.json なし）";

    /// <summary>
    /// プロンプトへ入れる対象フォルダの説明（短く）。
    /// folders.json が無い場合は従来の作業ルート1行に倒す。
    /// </summary>
    public string PromptLine() => UseExplicitFolders
        ? "- 対象フォルダ（folders.json）: " +
          string.Join(" / ", Folders.Select(f => f.Describe())) +
          $"。相対パスは主フォルダ {Primary.Path} 基準。" +
          "読み取りのみのフォルダへは書き込めない。" +
          "中間ファイルと成果物は専用の作業フォルダへ置く"
        : $"- 作業ルート: {Primary.Path}（入力文書の共有領域。読み取りのみ。" +
          "相対パスは作業ルート基準。中間ファイルと成果物は専用の作業フォルダへ置く）";
}

/// <summary>
/// folders.json の読み込み。正の置き場所は実行ファイル（exe）と同じフォルダで、
/// 探索順は .env と同じ「exe と同じフォルダ → %AppData%\WindowsAutonomousAgent\」。
/// 最初に見つかった1ファイルだけ使う。カレントディレクトリは起動方法で変わる
/// （作業フォルダ等）ため見ない。
/// 形式: [{ "path": "C:\\...", "mode": "readwrite" }, { "path": "...", "mode": "readonly" }]
/// path は %VAR% 形式の環境変数と先頭の ~（ホームフォルダ）を展開する。
/// mode 省略時は readonly（安全側）。不正な JSON・存在しないパス・不正な mode・
/// 展開できない環境変数は
/// 警告を出して該当項目を無効化し、全滅なら従来の作業ルートへフォールバックする。
/// </summary>
/// <summary>
/// folders.json の項目1件（未展開の生パス＋モード）。
/// 設定画面の編集用で、%VAR% や ~ を含むパスをそのまま保持する。
/// </summary>
public sealed record WorkFolderEntry(string Path, WorkFolderMode Mode)
{
    public string ModeText => Mode == WorkFolderMode.ReadWrite ? "readwrite" : "readonly";
}

public static class WorkFolders
{
    public const string FileName = "folders.json";

    /// <summary>探索で最初に見つかった folders.json のパス（無ければ null）。</summary>
    public static string? FindExistingPath() =>
        CandidatePaths().FirstOrDefault(File.Exists);

    /// <summary>
    /// folders.json の正の置き場所（exe と同じフォルダ）。
    /// 設定画面からの保存先もここで、既存ファイルが %AppData% 側にあっても
    /// 保存時にこちらへ寄せる（探索で exe 側が優先されるため矛盾しない。
    /// 旧ファイルは残るが読まれなくなる）。
    /// </summary>
    public static string CanonicalPath => Path.Combine(AppContext.BaseDirectory, FileName);

    /// <summary>設定画面から保存する場合の保存先（exe と同じフォルダ）。</summary>
    public static string DefaultSavePath => CanonicalPath;

    /// <summary>
    /// folders.json の項目を生パスのまま読む（設定画面の編集用）。
    /// 読めない・形式が違う場合は空一覧を返す（警告は Load 側が出す）。
    /// </summary>
    public static IReadOnlyList<WorkFolderEntry> LoadRawEntries(string foldersJsonPath) =>
        LoadRawEntries(foldersJsonPath, out _);

    internal static IReadOnlyList<WorkFolderEntry> LoadRawEntries(string foldersJsonPath, out bool failed)
    {
        failed = false;
        var entries = new List<WorkFolderEntry>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(foldersJsonPath));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                failed = true;
                return entries;
            }
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("path", out var pathElement)
                    || pathElement.ValueKind != JsonValueKind.String
                    || string.IsNullOrWhiteSpace(pathElement.GetString()))
                {
                    continue;
                }
                var mode = WorkFolderMode.ReadOnly;
                if (entry.TryGetProperty("mode", out var modeElement)
                    && modeElement.ValueKind == JsonValueKind.String)
                {
                    var rawMode = modeElement.GetString()?.Trim().ToLowerInvariant()
                        .Replace("-", "").Replace("_", "").Replace(" ", "");
                    if (rawMode is "readwrite" or "rw")
                    {
                        mode = WorkFolderMode.ReadWrite;
                    }
                }
                entries.Add(new WorkFolderEntry(pathElement.GetString()!.Trim(), mode));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException
                                   or UnauthorizedAccessException)
        {
            failed = true;
            return Array.Empty<WorkFolderEntry>();
        }
        return entries;
    }

    /// <summary>
    /// 項目一覧を folders.json 形式で書き出す（設定画面の保存用）。
    /// 生パスをそのまま保存し、展開は読み込み側に任せる。
    /// </summary>
    public static void Save(string foldersJsonPath, IReadOnlyList<WorkFolderEntry> entries)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(foldersJsonPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
        var payload = entries.Select(e => new Dictionary<string, string>
        {
            ["path"] = e.Path.Trim(),
            ["mode"] = e.ModeText,
        }).ToList();
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(foldersJsonPath, json + Environment.NewLine);
    }

    /// <summary>
    /// 保存前の確認。展開できない環境変数・存在しないフォルダ・空項目・重複を
    /// 警告として返す（保存自体は止めない。呼び出し側で確認を挟む）。
    /// </summary>
    public static IReadOnlyList<string> ValidateEntries(IReadOnlyList<WorkFolderEntry> entries)
    {
        var warnings = new List<string>();
        if (entries.Count == 0)
        {
            warnings.Add("対象フォルダが1件もありません。保存すると従来の作業ルートへフォールバックします。");
            return warnings;
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            var rawPath = entry.Path.Trim();
            if (rawPath.Length == 0)
            {
                warnings.Add("空のパスがあります。");
                continue;
            }
            var expanded = PathExpansion.Expand(rawPath, out var unresolved);
            if (unresolved.Count > 0)
            {
                warnings.Add(
                    $"'{rawPath}' の環境変数 " +
                    string.Join("、", unresolved.Select(name => $"%{name}%")) +
                    " を展開できません。");
                continue;
            }
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(expanded);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                       or PathTooLongException)
            {
                warnings.Add($"'{rawPath}' を解釈できません。");
                continue;
            }
            if (!seen.Add(fullPath))
            {
                warnings.Add($"同じフォルダが重複しています: {rawPath}");
            }
            if (!Directory.Exists(fullPath))
            {
                warnings.Add($"フォルダが存在しません: {rawPath}");
            }
        }
        return warnings;
    }

    /// <summary>
    /// 対象フォルダを解決する。folders.json が無ければ fallbackWorkRoot
    /// （AGENT_WORK_ROOT 解決済みの従来作業ルート）を単一フォルダとして返す。
    /// </summary>
    public static WorkFoldersConfig Load(string fallbackWorkRoot) =>
        LoadFrom(CandidatePaths().FirstOrDefault(File.Exists), fallbackWorkRoot);

    internal static IEnumerable<string> CandidatePaths() => CandidatePaths(
        AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>探索候補（exe と同じフォルダ → %AppData% 配下）。テスト用の口も兼ねる。</summary>
    internal static IEnumerable<string> CandidatePaths(string baseDirectory, string appDataDirectory)
    {
        yield return Path.Combine(baseDirectory, FileName);
        yield return Path.Combine(appDataDirectory, "WindowsAutonomousAgent", FileName);
    }

    /// <summary>指定パスの folders.json を読む（null なら従来動作）。テスト用の口も兼ねる。</summary>
    internal static WorkFoldersConfig LoadFrom(string? foldersJsonPath, string fallbackWorkRoot,
        Func<string, string?>? variable = null)
    {
        var fallback = new WorkFolder(Path.GetFullPath(fallbackWorkRoot), WorkFolderMode.ReadWrite);
        if (foldersJsonPath is null)
        {
            return new WorkFoldersConfig { Folders = Array.AsReadOnly(new[] { fallback }) };
        }

        var warnings = new List<string>();
        var folders = new List<WorkFolder>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(foldersJsonPath));
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                warnings.Add(
                    $"folders.json（{foldersJsonPath}）は配列形式ではありません。" +
                    "従来の作業ルートで動作します。");
            }
            else
            {
                foreach (var entry in document.RootElement.EnumerateArray())
                {
                    var folder = ParseEntry(entry, warnings, variable ?? Environment.GetEnvironmentVariable);
                    if (folder is not null
                        && !folders.Any(f => string.Equals(
                            f.Path, folder.Path, StringComparison.OrdinalIgnoreCase)))
                    {
                        folders.Add(folder);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            warnings.Add(
                $"folders.json（{foldersJsonPath}）を読めませんでした: {ex.Message}。" +
                "従来の作業ルートで動作します。");
        }

        if (folders.Count == 0)
        {
            if (warnings.Count == 0)
            {
                warnings.Add(
                    $"folders.json（{foldersJsonPath}）に有効なフォルダがありません。" +
                    "従来の作業ルートで動作します。");
            }
            return new WorkFoldersConfig
            {
                Folders = Array.AsReadOnly(new[] { fallback }),
                SourcePath = foldersJsonPath,
                Warnings = warnings.AsReadOnly(),
            };
        }
        return new WorkFoldersConfig
        {
            Folders = folders.AsReadOnly(),
            SourcePath = foldersJsonPath,
            Warnings = warnings.AsReadOnly(),
            UseExplicitFolders = true,
        };
    }

    private static WorkFolder? ParseEntry(JsonElement entry, List<string> warnings,
        Func<string, string?> variable)
    {
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("path", out var pathElement)
            || pathElement.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(pathElement.GetString()))
        {
            warnings.Add("folders.json の項目に path が無いため無効化しました。");
            return null;
        }
        var rawPath = pathElement.GetString()!.Trim();

        // mode 省略時は readonly（安全側）。不正な値は項目ごと無効化する
        var mode = WorkFolderMode.ReadOnly;
        if (entry.TryGetProperty("mode", out var modeElement)
            && modeElement.ValueKind != JsonValueKind.Null)
        {
            var rawMode = modeElement.ValueKind == JsonValueKind.String
                ? modeElement.GetString()?.Trim().ToLowerInvariant()
                    .Replace("-", "").Replace("_", "").Replace(" ", "")
                : null;
            switch (rawMode)
            {
                case "readwrite" or "rw":
                    mode = WorkFolderMode.ReadWrite;
                    break;
                case "readonly" or "ro" or "":
                    mode = WorkFolderMode.ReadOnly;
                    break;
                default:
                    warnings.Add(
                        $"folders.json の mode '{modeElement}' を解釈できないため" +
                        $"項目（{rawPath}）を無効化しました。" +
                        "\"readwrite\" か \"readonly\" を指定してください。");
                    return null;
            }
        }

        var expanded = PathExpansion.Expand(rawPath, out var unresolved, variable);
        if (unresolved.Count > 0)
        {
            warnings.Add(
                $"folders.json の path '{rawPath}' の環境変数 " +
                string.Join("、", unresolved.Select(name => $"%{name}%")) +
                " を展開できないため無効化しました" +
                "（環境変数を設定してから再起動してください）。");
            return null;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                   or PathTooLongException)
        {
            warnings.Add(
                $"folders.json の path '{rawPath}' を解釈できないため無効化しました。");
            return null;
        }
        if (!Directory.Exists(fullPath))
        {
            warnings.Add(
                $"folders.json のフォルダが存在しないため無効化しました: {rawPath}" +
                "（フォルダを作成してから再起動してください）");
            return null;
        }
        return new WorkFolder(fullPath, mode);
    }
}
