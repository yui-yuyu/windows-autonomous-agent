using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Core.Models;

namespace Agent.Core.State;

/// <summary>AgentState の JSON 永続化。終了・クラッシュ後もサイクルを再開できるようにする。</summary>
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
        await using var stream = File.OpenRead(_filePath);
        return await JsonSerializer.DeserializeAsync<AgentState>(stream, JsonOptions, cancellationToken)
               ?? new AgentState();
    }

    public async Task SaveAsync(AgentState state, CancellationToken cancellationToken = default)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        state.LastUpdatedAt = DateTimeOffset.Now;
        await using var stream = File.Create(_filePath);
        await JsonSerializer.SerializeAsync(stream, state, JsonOptions, cancellationToken);
    }
}
