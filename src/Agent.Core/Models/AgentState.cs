using System.Text.Json.Serialization;

namespace Agent.Core.Models;

/// <summary>
/// 状態ファイル用DTO。%AppData% 配下にJSONで保存し、終了・クラッシュ後も再開できるようにする。
/// 枠組みの一般化により、状態は「枠組み（長期ゴール1つ分の束）の登録簿＋
/// アクティブな枠組み＋枠組み横断のもの（全体のトークン累計、窓口の会話履歴）」で持つ。
/// 旧形式（単一ゴール）の state.json は AgentStateStore が読み込み時に
/// 枠組み1件の登録簿へ移行する。
/// </summary>
public sealed class AgentState
{
    /// <summary>枠組みの登録簿。長期ゴール1つに枠組み1つ。</summary>
    public List<GoalFramework> Frameworks { get; set; } = new();

    /// <summary>エンジンが現在作業する枠組みの Id。登録が無ければ null。</summary>
    public string? ActiveFrameworkId { get; set; }

    /// <summary>全体の累計トークン消費（入力）。枠組み横断で数える。再起動後も引き継ぐ。</summary>
    public long TotalInputTokens { get; set; }
    /// <summary>全体の累計トークン消費（出力）。</summary>
    public long TotalOutputTokens { get; set; }
    /// <summary>全体の累計トークン消費（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>全体の累計のうちキャッシュから読まれたトークン（入力の内訳）。</summary>
    public long TotalCachedReadTokens { get; set; }
    /// <summary>全体の累計のうちキャッシュへ書かれたトークン（入力の内訳）。</summary>
    public long TotalCacheWriteTokens { get; set; }

    /// <summary>
    /// 窓口チャットの会話履歴。窓口は枠組み横断で1つのため、会話も枠組みに分けず
    /// ここに持つ（切り替えで会話が消えない）。再起動後も画面に残るよう状態に保存する。
    /// 件数上限つき（FrontDeskService が古いものから落とす）。
    /// </summary>
    public List<ChatMessageRecord> ChatHistory { get; set; } = new();

    public DateTimeOffset LastUpdatedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>
    /// 一時停止中かどうか（Issue #31）。ループはアプリ起動時から常駐し、
    /// 未完了ゴールがあれば自動で回るため、止める意思は状態に保存して
    /// 再起動後も維持する（勝手に再開してトークンを燃やさない）。
    /// 旧 state.json（この項目が無い）は稼働状態（false）として読む。
    /// 制御は窓口の pause_framework／resume_framework 経由に一本化する。
    /// </summary>
    public bool IsPaused { get; set; }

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
        TotalInputTokens += normalized.InputTokens;
        TotalOutputTokens += normalized.OutputTokens;
        TotalTokens += normalized.TotalTokens;
        TotalCachedReadTokens += normalized.CachedReadTokens;
        TotalCacheWriteTokens += normalized.CacheWriteTokens;
        LastUpdatedAt = DateTimeOffset.Now;
    }
}
