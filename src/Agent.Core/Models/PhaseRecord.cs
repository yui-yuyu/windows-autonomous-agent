namespace Agent.Core.Models;

/// <summary>サイクル内のフェーズ／作業の種別（ゴールツリーのフェーズノードの分類）。</summary>
public enum CyclePhaseKind
{
    /// <summary>現状把握（エンジン側の確認のみ。AI 呼び出しは無くトークンは 0）。</summary>
    Assessing,
    /// <summary>ロードマップ生成（プランナー）。</summary>
    RoadmapCreation,
    /// <summary>短期ゴールの提案（プランナー）。やり直しのサイクルでは省略の記録になる。</summary>
    Proposing,
    /// <summary>短期ゴールの実行（ワーカー）。試行ごとに1件。</summary>
    Executing,
    /// <summary>旧形式の自己検証（検証者）。旧 state.json の表示互換のため残す。</summary>
    Verifying,
    /// <summary>旧形式のエスカレーション要約。旧 state.json の表示互換のため残す。</summary>
    EscalationSummary,
    /// <summary>方向確認（検証者。Issue #30）。実行の後に1件。</summary>
    DirectionCheck,
    /// <summary>ロードマップ評価（プランナー。ステップ状態の更新と達成判定）。</summary>
    RoadmapEvaluation,
    /// <summary>サイクル結果のプランナーへの報告（文脈への蓄積）。</summary>
    CycleResultReport,
    /// <summary>
    /// ゴールの実現可能性の確認（Issue #27、#30 で再定義）。ワーカーの申告ターンと、
    /// プランナーの判断（ゴール修正／スキル変更／却下）をそれぞれ1件として記録する。
    /// </summary>
    FeasibilityCheck,
}

/// <summary>
/// サイクル内のフェーズ／作業1件の記録。ワーカーの実行だけでなく、提案・検証・
/// 振り返りなど他フェーズの挙動と作業単位のトークン消費をゴールツリーと報告詳細で
/// 見えるようにするために、エンジンが各ランナー呼び出しの前後で作って報告へ残す。
/// フェーズ記録のトークン合計は、報告のサイクル合計と一致する（二重計上しない）。
/// この記録より前に保存された旧 state.json の報告では空になる（画面は従来表示に倒す）。
/// </summary>
public sealed class PhaseRecord
{
    public CyclePhaseKind Kind { get; set; }
    /// <summary>表示名（例: 提案／実行／検証）。</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>担当の役割（例: プランナー／ワーカー／検証／エンジン）。</summary>
    public string Role { get; set; } = string.Empty;
    /// <summary>フェーズの開始時刻。</summary>
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>フェーズの所要時間（ミリ秒）。</summary>
    public double DurationMilliseconds { get; set; }
    /// <summary>実行／方向確認フェーズでの試行番号。それ以外では null。</summary>
    public int? AttemptNumber { get; set; }
    /// <summary>結果の短い要約（例: 提案＝採用したゴール件名と候補数）。</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>
    /// このフェーズの役割へ渡した共有ナレッジの分類（表示名）。
    /// 継続セッションへ「変更なし」の注記だけを渡した場合は「分類名（変更なし）」と記す。
    /// どの役割にどのナレッジが渡ったか画面で見えるようにするための記録（Issue #25）。
    /// この記録より前に保存された旧 state.json の報告では空になる。
    /// </summary>
    public List<string> KnowledgeCategories { get; set; } = new();

    /// <summary>このフェーズで消費したトークン（入力）。</summary>
    public long InputTokens { get; set; }
    /// <summary>このフェーズで消費したトークン（出力）。</summary>
    public long OutputTokens { get; set; }
    /// <summary>このフェーズで消費したトークン（合計）。</summary>
    public long TotalTokens { get; set; }
    /// <summary>入力のうちキャッシュから読まれたトークン。</summary>
    public long CachedReadTokens { get; set; }
    /// <summary>入力のうちキャッシュへ書かれたトークン。</summary>
    public long CacheWriteTokens { get; set; }

    /// <summary>
    /// このフェーズ中の API 呼び出しごとの計測（Issue #42）。LLM待ち時間・
    /// トークン・リクエスト本文の大きさと文脈内訳を持つ。計測導入前に
    /// 保存された旧 state.json の報告では空になる。
    /// </summary>
    public List<ApiCallTiming> ApiCalls { get; set; } = new();

    /// <summary>このフェーズの LLM待ち時間の合計（ミリ秒。ApiCalls の所要時間の合計）。</summary>
    public double LlmWaitMilliseconds { get; set; }

    /// <summary>
    /// このフェーズのツール実行時間の合計（ミリ秒）。ワーカーの実行フェーズでは
    /// ステップトレース（AttemptStep）の所要時間の合計。それ以外のフェーズでは
    /// ツール時間を個別に測っていないため 0 で、残りは「その他」として扱う。
    /// </summary>
    public double ToolMilliseconds { get; set; }

    /// <summary>トークン使用量を TokenUsage として取り出す（合算チェック用）。</summary>
    public TokenUsage Usage => new(
        InputTokens, OutputTokens, TotalTokens, CachedReadTokens, CacheWriteTokens);
}
