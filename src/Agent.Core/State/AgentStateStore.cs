using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Core.Models;

namespace Agent.Core.State;

/// <summary>
/// AgentState の JSON 永続化。終了・クラッシュ後もサイクルを再開できるようにする。
/// </summary>
public sealed class AgentStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // 日本語を \uXXXX にエスケープせず、そのまま読める形で書く
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    public AgentStateStore(string filePath)
    {
        _filePath = filePath;
    }

    public async Task<AgentState> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            return new AgentState();
        }
        var text = await File.ReadAllTextAsync(_filePath, cancellationToken);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new AgentState();
        }
        // 登録簿を必須とし、共通項目だけを復元した状態で上書きしないようにする。
        var state = JsonSerializer.Deserialize<AgentState>(text, JsonOptions);
        return state?.Frameworks is null
            ? throw new JsonException("状態ファイルに登録簿がありません。")
            : state;
    }

    public async Task SaveAsync(AgentState state, CancellationToken cancellationToken = default)
    {
        // 受信箱・送信箱の遷移保存と画面・サイクル保存が重なっても
        // 同じファイルを同時に書かない（Issue #41）
        await _saveLock.WaitAsync(cancellationToken);
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            MailboxState.EnsureLists(state);
            MailboxState.Prune(state);
            state.LastUpdatedAt = DateTimeOffset.Now;
            // 一時ファイルへ書いてから置き換え、保存途中の終了で
            // state.json 本体が壊れないようにする
            var tempPath = _filePath + ".tmp";
            await using (var stream = File.Create(tempPath))
            {
                await JsonSerializer.SerializeAsync(
                    stream, state, JsonOptions, cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }
            File.Move(tempPath, _filePath, overwrite: true);
        }
        finally
        {
            _saveLock.Release();
        }
    }
}
