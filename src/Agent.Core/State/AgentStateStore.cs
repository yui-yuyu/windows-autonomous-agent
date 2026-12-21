using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agent.Core.Models;

namespace Agent.Core.State;

/// <summary>
/// AgentState の JSON 永続化。終了・クラッシュ後もサイクルを再開できるようにする。
/// 枠組みの一般化（登録簿形式）より前の旧形式（単一ゴール）の state.json は、
/// 読み込み時に枠組み1件の登録簿へ移行する。保存は常に新形式で書く。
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
        // 新形式（登録簿）かどうかは frameworks プロパティの有無で判定する。
        // 旧形式には frameworks が無く、currentGoal 等の単一ゴール項目が並ぶ。
        var node = JsonNode.Parse(text) as JsonObject;
        if (node is not null && node.ContainsKey("frameworks"))
        {
            return JsonSerializer.Deserialize<AgentState>(text, JsonOptions)
                   ?? new AgentState();
        }
        var legacy = JsonSerializer.Deserialize<LegacyAgentState>(text, JsonOptions)
                     ?? new LegacyAgentState();
        return MigrateLegacy(legacy);
    }

    /// <summary>
    /// 旧形式（単一ゴール）の状態を、枠組み1件の登録簿へ移行する。
    /// 報告・教訓・ロードマップ・トークン累計・確認待ち等はすべてその枠組みへ移し、
    /// 全体の累計と窓口の会話履歴はそのまま引き継ぐ。目的は旧形式に無いため空で始まる。
    /// ゴール未設定で枠組みに属するデータも無い場合は、登録簿が空の状態にする。
    /// </summary>
    private static AgentState MigrateLegacy(LegacyAgentState legacy)
    {
        var state = new AgentState
        {
            TotalInputTokens = legacy.TotalInputTokens,
            TotalOutputTokens = legacy.TotalOutputTokens,
            TotalTokens = legacy.TotalTokens,
            TotalCachedReadTokens = legacy.TotalCachedReadTokens,
            TotalCacheWriteTokens = legacy.TotalCacheWriteTokens,
            ChatHistory = legacy.ChatHistory,
            LastUpdatedAt = legacy.LastUpdatedAt,
        };
        var hasScopedData = legacy.CurrentGoal is not null
                            || legacy.Roadmap is not null
                            || legacy.ShortTermGoals.Count > 0
                            || legacy.Backlog.Count > 0
                            || legacy.Reports.Count > 0
                            || legacy.CycleCount > 0
                            || legacy.Lessons.Count > 0
                            || legacy.SupervisorInstructions.Count > 0
                            || legacy.Interventions.Count > 0
                            || legacy.CompactionEvents.Count > 0;
        if (!hasScopedData)
        {
            return state;
        }
        var goal = legacy.CurrentGoal ?? new LongTermGoal
        {
            Title = "（長期ゴール未設定）",
            Status = LongTermGoalStatus.Suspended,
        };
        var framework = new GoalFramework
        {
            // 枠組み Id は長期ゴール Id と同じにし、プランナー／ワーカーの
            // セッションファイルの紐づけをそのまま引き継げるようにする
            Id = goal.Id,
            Goal = goal,
            Purpose = new GoalPurpose(),
            Status = goal.Status switch
            {
                LongTermGoalStatus.Active => GoalFrameworkStatus.Active,
                LongTermGoalStatus.Achieved => GoalFrameworkStatus.Achieved,
                LongTermGoalStatus.Suspended => GoalFrameworkStatus.Suspended,
                _ => GoalFrameworkStatus.Draft,
            },
            Roadmap = legacy.Roadmap,
            ShortTermGoals = legacy.ShortTermGoals,
            Backlog = legacy.Backlog,
            Reports = legacy.Reports,
            CycleCount = legacy.CycleCount,
            // 単一ゴール時代の累計は、そのままこの枠組みの累計として引き継ぐ
            TotalInputTokens = legacy.TotalInputTokens,
            TotalOutputTokens = legacy.TotalOutputTokens,
            TotalTokens = legacy.TotalTokens,
            TotalCachedReadTokens = legacy.TotalCachedReadTokens,
            TotalCacheWriteTokens = legacy.TotalCacheWriteTokens,
            PendingAttentionCycleNumber = legacy.PendingAttentionCycleNumber,
            PendingRetryGoalId = legacy.PendingRetryGoalId,
            Lessons = legacy.Lessons,
            SupervisorInstructions = legacy.SupervisorInstructions,
            Interventions = legacy.Interventions,
            CompactionEvents = legacy.CompactionEvents,
            CreatedAt = goal.CreatedAt,
            UpdatedAt = legacy.LastUpdatedAt,
        };
        state.Frameworks.Add(framework);
        state.ActiveFrameworkId = framework.Id;
        return state;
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

    /// <summary>
    /// 枠組みの一般化より前の単一ゴール形式の状態（移行専用）。
    /// フィールド構成は旧 AgentState と同じで、読み込み時にだけ使う。
    /// </summary>
    private sealed class LegacyAgentState
    {
        public LongTermGoal? CurrentGoal { get; set; }
        public Roadmap? Roadmap { get; set; }
        public List<ShortTermGoal> ShortTermGoals { get; set; } = new();
        public List<BacklogItem> Backlog { get; set; } = new();
        public List<CycleReport> Reports { get; set; } = new();
        public int CycleCount { get; set; }
        public long TotalInputTokens { get; set; }
        public long TotalOutputTokens { get; set; }
        public long TotalTokens { get; set; }
        public long TotalCachedReadTokens { get; set; }
        public long TotalCacheWriteTokens { get; set; }
        public int? PendingAttentionCycleNumber { get; set; }
        public string? PendingRetryGoalId { get; set; }
        public List<string> Lessons { get; set; } = new();
        public List<ChatMessageRecord> ChatHistory { get; set; } = new();
        public List<SupervisorInstruction> SupervisorInstructions { get; set; } = new();
        public List<SupervisorIntervention> Interventions { get; set; } = new();
        public List<CompactionEvent> CompactionEvents { get; set; } = new();
        public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.Now;
    }
}
