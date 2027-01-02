using System.Text.Json;
using System.Text.Json.Serialization;
using Agent.Core.Models;

namespace Agent.Core.State;

public enum StateSaveResult { Saved, Blocked, Failed }

public enum StateLoadStatus { Missing, Restored, Blank, Invalid, ReadFailed }

public sealed record StateLoadResult(
    StateLoadStatus Status, AgentState State, string? BackupPath = null, string? Error = null)
{
    public string? RecoveryNotice { get; init; }
}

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
    private readonly SemaphoreSlim _fileLock = new(1, 1);

    public AgentStateStore(string filePath)
    {
        _filePath = filePath;
    }

    // 起動中に終了処理が走っても、復元結果が確定するまで原本を上書きしない。
    private volatile bool _canSave;
    public bool CanSave => _canSave;

    public async Task<StateLoadResult> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            _canSave = false;
            var result = await ReadAsync(cancellationToken);
            if (result.Status == StateLoadStatus.Restored && ExecutionRecovery.Repair(result.State, out var changed) is { } notice)
            {
                try
                {
                    if (changed) await WriteAsync(result.State, cancellationToken);
                    result = result with { RecoveryNotice = notice };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    return result with { Error = ex.Message,
                        RecoveryNotice = $"中断状態を保存できないため実行を停止しました。{ex.Message}" };
                }
            }
            _canSave = result.Status is StateLoadStatus.Missing or StateLoadStatus.Restored
                || result.BackupPath is not null;
            return result;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task<StateLoadResult> ReadAsync(CancellationToken cancellationToken)
    {
        string text;
        try
        {
            // File.Exists はアクセス拒否などでも false を返すため、読み取り結果で判定する。
            text = await File.ReadAllTextAsync(_filePath, cancellationToken);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(StateLoadStatus.Missing, new());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(StateLoadStatus.ReadFailed, new(), Error: ex.Message);
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return BackupOriginal(StateLoadStatus.Blank);
        }
        try
        {
            var state = JsonSerializer.Deserialize<AgentState>(text, JsonOptions);
            return state?.Frameworks is null || state.Frameworks.Any(f => f?.Goal is null
                    || f.ShortTermGoals is null || f.ShortTermGoals.Any(g => g is null))
                || state.ChatHistory is null
                || state.ConversationChannels is null || state.Schedules is null || state.ScheduleQueue is null
                ? BackupOriginal(StateLoadStatus.Invalid)
                : new(StateLoadStatus.Restored, state);
        }
        catch (JsonException)
        {
            return BackupOriginal(StateLoadStatus.Invalid);
        }
    }

    private StateLoadResult BackupOriginal(StateLoadStatus status)
    {
        var path = $"{_filePath}.{status.ToString().ToLowerInvariant()}-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak";
        try
        {
            File.Copy(_filePath, path, overwrite: false);
            return new(status, new(), BackupPath: path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(status, new(), Error: ex.Message);
        }
    }

    public async Task<StateSaveResult> SaveAsync(AgentState state, CancellationToken cancellationToken = default)
    {
        // 受信箱・送信箱の遷移保存と画面・サイクル保存が重なっても
        // 同じファイルを同時に書かない（Issue #41）
        await _fileLock.WaitAsync(cancellationToken);
        try
        {
            // 起動時の未処理イベント再開や終了処理を中断させないため、
            // 保存保留中は例外を投げず、メモリ上の状態にも触れない。
            if (!_canSave)
            {
                return StateSaveResult.Blocked;
            }
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            MailboxState.Prune(state);
            await WriteAsync(state, cancellationToken);
            return StateSaveResult.Saved;
        }
        finally
        {
            _fileLock.Release();
        }
    }

    private async Task WriteAsync(AgentState state, CancellationToken cancellationToken)
    {
        state.LastUpdatedAt = DateTimeOffset.Now;
        // 一時ファイルへ書いてから置き換え、保存途中の終了で
        // state.json 本体が壊れないようにする
        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(
                stream, state.ShallowCopyForSave(), JsonOptions, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        File.Move(tempPath, _filePath, overwrite: true);
    }
}
