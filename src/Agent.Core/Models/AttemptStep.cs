namespace Agent.Core.Models;

/// <summary>
/// 試行（Execute）中のツール呼び出し1件のトレース記録。
/// ワーカーの動きを後からツリー表示・逸脱検知に使えるよう、ツール名・引数の要約・
/// 結果の要約・成否・時刻・所要時間を構造化して残す（生の入出力は残さない）。
/// 要約は StepRecorder 側で数百字に切り詰められ、1試行あたりの件数にも上限がある
/// （state.json の肥大化防止）。旧 state.json には存在しないため、その場合は空になる。
/// </summary>
public sealed class AttemptStep
{
    /// <summary>試行内での連番（1始まり）。</summary>
    public int Sequence { get; set; }
    /// <summary>モデルへ公開した関数名（file_read / file_write / tool_＜id＞ など）。</summary>
    public string ToolName { get; set; } = string.Empty;
    /// <summary>引数の要約（切り詰め済み）。</summary>
    public string ArgumentsSummary { get; set; } = string.Empty;
    /// <summary>結果の要約（切り詰め済み）。失敗時はエラー内容。</summary>
    public string ResultSummary { get; set; } = string.Empty;
    /// <summary>ツール呼び出しが成功したか。</summary>
    public bool Succeeded { get; set; }
    /// <summary>呼び出し開始時刻。</summary>
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>所要時間（ミリ秒）。</summary>
    public double DurationMilliseconds { get; set; }
}
