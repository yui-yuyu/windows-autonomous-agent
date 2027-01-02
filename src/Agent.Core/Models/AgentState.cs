using System.Text.Json.Serialization;

namespace Agent.Core.Models;

/// <summary>
/// 状態ファイル用DTO。%AppData% 配下にJSONで保存し、終了・クラッシュ後も再開できるようにする。
/// 枠組みの一般化により、状態は「枠組み（長期ゴール1つ分の束）の登録簿＋
/// アクティブな枠組み＋枠組み横断のもの（全体のトークン累計、窓口の会話履歴）」で持つ。
/// </summary>
public sealed class AgentState
{
    /// <summary>枠組みの登録簿。長期ゴール1つに枠組み1つ。</summary>
    [JsonRequired]
    public List<GoalFramework> Frameworks { get; set; } = new();

    /// <summary>エンジンが現在作業する枠組みの Id。登録が無ければ null。</summary>
    public string? ActiveFrameworkId { get; set; }

    private readonly Lock _usageLock = new();
    private TokenUsage _usage = TokenUsage.Zero;

    /// <summary>全体の累計トークン消費（入力）。枠組み横断で数える。再起動後も引き継ぐ。</summary>
    public long TotalInputTokens
    {
        get => GetUsageSnapshot().InputTokens;
        set { lock (_usageLock) _usage = _usage with { InputTokens = value }; }
    }
    /// <summary>全体の累計トークン消費（出力）。</summary>
    public long TotalOutputTokens
    {
        get => GetUsageSnapshot().OutputTokens;
        set { lock (_usageLock) _usage = _usage with { OutputTokens = value }; }
    }
    /// <summary>全体の累計トークン消費（合計）。</summary>
    public long TotalTokens
    {
        get => GetUsageSnapshot().TotalTokens;
        set { lock (_usageLock) _usage = _usage with { TotalTokens = value }; }
    }
    /// <summary>全体の累計のうちキャッシュから読まれたトークン（入力の内訳）。</summary>
    public long TotalCachedReadTokens
    {
        get => GetUsageSnapshot().CachedReadTokens;
        set { lock (_usageLock) _usage = _usage with { CachedReadTokens = value }; }
    }
    /// <summary>全体の累計のうちキャッシュへ書かれたトークン（入力の内訳）。</summary>
    public long TotalCacheWriteTokens
    {
        get => GetUsageSnapshot().CacheWriteTokens;
        set { lock (_usageLock) _usage = _usage with { CacheWriteTokens = value }; }
    }

    /// <summary>
    /// 窓口チャットの会話履歴。窓口は枠組み横断で1つのため、会話も枠組みに分けず
    /// ここに持つ（切り替えで会話が消えない）。再起動後も画面に残るよう状態に保存する。
    /// 件数上限つき（FrontDeskService が古いものから落とす）。
    /// </summary>
    public List<ChatMessageRecord> ChatHistory { get; set; } = new();

    /// <summary>
    /// 会話の入口（チャンネル）設定の一覧（Issue #33）。発信者の許可リストと
    /// 使えるツールの絞り込みを入口ごとに持つ。画面チャットは未登録でも
    /// 既定設定で使える。
    /// </summary>
    public List<ConversationChannelConfig> ConversationChannels { get; set; } = new();

    public DateTimeOffset LastUpdatedAt
    {
        get { lock (_usageLock) return field; }
        set { lock (_usageLock) field = value; }
    } = DateTimeOffset.Now;

    /// <summary>
    /// 一時停止中かどうか（Issue #31）。ループはアプリ起動時から常駐し、
    /// 未完了ゴールがあれば自動で回るため、止める意思は状態に保存して
    /// 再起動後も維持する（勝手に再開してトークンを燃やさない）。
    /// 制御は窓口の pause_framework／resume_framework 経由に一本化する。
    /// </summary>
    public bool IsPaused { get; set; }

    /// <summary>
    /// 定時実行のスケジュール一覧（Issue #32）。スケジュール1つに枠組み1つで、
    /// 時刻になったら常駐ループが実行キューへ入れる。
    /// </summary>
    public List<GoalSchedule> Schedules { get; set; } = new();

    /// <summary>
    /// 発火済みで実行待ちの定時実行キュー（Issue #32）。作業中・一時停止中・
    /// 確認待ち中はここに溜まり、条件が解けたら先頭から順番に実行される
    /// （並列実行はしない）。同じスケジュールの分は1件に集約する。
    /// </summary>
    public List<ScheduledRunQueueItem> ScheduleQueue { get; set; } = new();

    /// <summary>
    /// 永続化された共通受信箱（Issue #41）。画面・外部アダプタ・報告配達・
    /// 定時実行発火などの起動要因をまずここへ記録し、単一ワーカーで処理する。
    /// 終端状態は保持上限で整理する。
    /// </summary>
    [JsonRequired]
    public List<InboxEvent> InboxEvents { get; set => field = value ?? []; } = [];

    /// <summary>
    /// 永続化された共通送信箱（Issue #41）。窓口返答と完了・確認待ち・
    /// エラー報告はここを経由して入口へ配達し、未配達は再起動後に再送する。
    /// 終端状態は保持上限で整理する。
    /// </summary>
    [JsonRequired]
    public List<OutboxMessage> OutboxMessages { get; set => field = value ?? []; } = [];

    /// <summary>枠組みに紐づくスケジュール（無ければ null）。</summary>
    public GoalSchedule? FindScheduleForFramework(string frameworkId) =>
        Schedules.FirstOrDefault(s => s.FrameworkId == frameworkId);

    /// <summary>Id でスケジュールを探す（無ければ null）。</summary>
    public GoalSchedule? FindSchedule(string? scheduleId) =>
        scheduleId is null
            ? null
            : Schedules.FirstOrDefault(s => s.Id == scheduleId);

    /// <summary>アクティブな枠組み（無ければ null）。</summary>
    [JsonIgnore]
    public GoalFramework? ActiveFramework =>
        ActiveFrameworkId is null
            ? null
            : Frameworks.FirstOrDefault(f => f.Id == ActiveFrameworkId);

    /// <summary>Id で枠組みを探す（無ければ null）。</summary>
    public GoalFramework? FindFramework(string? frameworkId) =>
        frameworkId is null
            ? null
            : Frameworks.FirstOrDefault(f => f.Id == frameworkId);

    /// <summary>消費を全体の累計へ積む（枠組み側の累計は GoalFramework.AddUsage で別に積む）。</summary>
    public void AddUsage(TokenUsage usage)
    {
        var normalized = usage.Normalized();
        lock (_usageLock)
        {
            _usage = _usage.Add(normalized);
            LastUpdatedAt = DateTimeOffset.Now;
        }
    }

    /// <summary>全体の累計5項目を同じ時点で取得する。個別プロパティはJSON互換用。</summary>
    public TokenUsage GetUsageSnapshot()
    {
        lock (_usageLock) return _usage;
    }

    internal void RestoreUsage(TokenUsage usage)
    {
        lock (_usageLock) _usage = usage;
    }

    // 保存中に累計が進んでも5項目が混在しないようにする。リストは従来どおり共有する。
    internal AgentState ShallowCopyForSave()
    {
        lock (_usageLock) return (AgentState)MemberwiseClone();
    }
}
