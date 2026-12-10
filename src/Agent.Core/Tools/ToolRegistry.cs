using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agent.Core.Tools;

/// <summary>ツール台帳の1エントリ。台帳に無いexeは実行できない。</summary>
public sealed class ToolDefinition
{
    public string Id { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    /// <summary>
    /// exe のパス。ファイル名だけでもよく、その場合は実行ファイルのフォルダと
    /// 環境変数 PATH から探す（絶対パス指定も可）。台帳には読み込み時に
    /// 解決済みのフルパスが入る。
    /// </summary>
    public string Path { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    /// <summary>
    /// 許可する第1引数（サブコマンド／スイッチ）の一覧。空なら引数制限なし。
    /// </summary>
    public List<string> AllowedArguments { get; set; } = new();
    /// <summary>
    /// 起動時検証で疎通確認に使う引数（例: ["--version"]）。任意項目。
    /// 指定があれば短いタイムアウトで実行し、終了コード 0 をもって検証OKとする。
    /// </summary>
    public List<string> VersionArgs { get; set; } = new();
    public int TimeoutSeconds { get; set; } = 60;
    /// <summary>true の場合、実行前に上司役の承認が必須。</summary>
    public bool RequiresApproval { get; set; }
}

/// <summary>tools.json のルート。</summary>
public sealed class ToolCatalog
{
    public List<ToolDefinition> Tools { get; set; } = new();
}

/// <summary>CLIツールの共通台帳（tools.json を読み込む）。</summary>
public sealed class ToolRegistry
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Dictionary<string, ToolDefinition> _tools;

    public ToolRegistry(IEnumerable<ToolDefinition> tools)
    {
        _tools = tools.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<ToolDefinition> All => _tools.Values;

    public bool TryGet(string id, out ToolDefinition definition) =>
        _tools.TryGetValue(id, out definition!);

    /// <summary>未登録のexe実行を構造的に防ぐための取得（無ければ例外）。</summary>
    public ToolDefinition GetRequired(string id) =>
        TryGet(id, out var def)
            ? def
            : throw new InvalidOperationException($"ツール '{id}' は台帳に登録されていません。登録外のexeは実行できません。");

    public static ToolRegistry LoadFromFile(string path)
    {
        var json = File.ReadAllText(path);
        return FromJson(json);
    }

    public static ToolRegistry FromJson(string json)
    {
        var catalog = JsonSerializer.Deserialize<ToolCatalog>(json, JsonOptions)
                      ?? throw new InvalidOperationException("tools.json の解析に失敗しました。");
        return new ToolRegistry(catalog.Tools);
    }
}
