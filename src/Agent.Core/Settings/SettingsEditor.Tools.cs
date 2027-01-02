using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Core.Tools;

namespace Agent.Core.Settings;

// 数値に変換できない入力も、別の行を選択した際に失わないよう文字列で保持する。
public sealed class ToolEditItem : INotifyPropertyChanged
{
    public string Id
    {
        get;
        set
        {
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Id)));
            PropertyChanged?.Invoke(this, new(nameof(ListLabel)));
        }
    } = "";
    public string ListLabel => string.IsNullOrWhiteSpace(Id) ? "（ID 未入力）" : Id;
    public string DisplayName { get; set; } = "";
    public string Path { get; set; } = "";
    public string Description { get; set; } = "";
    public string AllowedArguments { get; set; } = "";
    public string VersionArgs { get; set; } = "";
    public string TimeoutSeconds { get; set; } = "60";
    public bool RequiresApproval { get; set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    private List<string> _originalAllowedArguments = [];
    private List<string> _originalVersionArgs = [];

    internal static ToolEditItem FromDefinition(ToolDefinition tool) => new()
    {
        Id = tool.Id,
        DisplayName = tool.DisplayName,
        Path = tool.Path,
        Description = tool.Description,
        _originalAllowedArguments = tool.AllowedArguments,
        AllowedArguments = DisplayLines(tool.AllowedArguments),
        _originalVersionArgs = tool.VersionArgs,
        VersionArgs = DisplayLines(tool.VersionArgs),
        TimeoutSeconds = tool.TimeoutSeconds.ToString(),
        RequiresApproval = tool.RequiresApproval,
    };

    internal ToolDefinition ToDefinition(int row, HashSet<string> ids)
    {
        var id = Id.Trim();
        if (id.Length == 0)
            throw new ArgumentException($"{row} 件目の ID を入力してください。");
        if (!ids.Add(id))
            throw new ArgumentException($"{row} 件目の ID「{id}」が重複しています。");
        if (string.IsNullOrWhiteSpace(Path))
            throw new ArgumentException($"{row} 件目（{id}）の exe パスを入力してください。");
        if (!int.TryParse(TimeoutSeconds, out var seconds) || seconds is < 1 or > ProcessExecutor.MaxTimeoutSeconds)
            throw new ArgumentException($"{row} 件目（{id}）のタイムアウトは1 ～ {ProcessExecutor.MaxTimeoutSeconds} 秒の整数で入力してください。");

        return new ToolDefinition
        {
            Id = id,
            DisplayName = DisplayName,
            Path = Path.Trim(),
            Description = Description,
            AllowedArguments = Lines(AllowedArguments, _originalAllowedArguments),
            VersionArgs = Lines(VersionArgs, _originalVersionArgs),
            TimeoutSeconds = seconds,
            RequiresApproval = RequiresApproval,
        };
    }

    private static string DisplayLines(List<string> args) =>
        string.Join(Environment.NewLine, args).ReplaceLineEndings();

    private static List<string> Lines(string text, List<string> original)
    {
        // 行表示では空引数と引数内の改行を区別できないため、未編集の欄は元の配列を使う。
        if (text.ReplaceLineEndings() == DisplayLines(original))
            return original;

        return text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
    }
}

public sealed partial class SettingsEditor
{
    private static readonly JsonSerializerOptions ToolJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        RespectNullableAnnotations = true,
    };

    private sealed class EditableCatalog
    {
        [JsonRequired]
        public List<ToolDefinition> Tools { get; init; } = [];
    }

    public string ToolsPath => Path.Combine(_directories.BaseDirectory, "config", "tools.json");

    public (string? SourcePath, IReadOnlyList<ToolEditItem> Entries, bool ReadFailed) LoadToolsForEditing()
    {
        var path = new[] { ToolsPath, _directories.DataPath("tools.json") }.FirstOrDefault(File.Exists);
        if (path is null)
            return (null, [], false);

        try
        {
            var catalog = JsonSerializer.Deserialize<EditableCatalog>(File.ReadAllText(path), ToolJson);
            if (catalog is null || catalog.Tools.Any(t => t is null ||
                t.AllowedArguments.Contains(null!) || t.VersionArgs.Contains(null!)))
                return (path, [], true);

            return (path, catalog.Tools.Select(ToolEditItem.FromDefinition).ToList(), false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (path, [], true);
        }
    }

    public void SaveTools(IEnumerable<ToolEditItem> entries)
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tools = entries.Select((item, i) => item.ToDefinition(i + 1, ids)).ToList();
        var json = JsonSerializer.Serialize(new ToolCatalog { Tools = tools }, ToolJson);
        Directory.CreateDirectory(Path.GetDirectoryName(ToolsPath)!);
        File.WriteAllText(ToolsPath, json);
    }
}
