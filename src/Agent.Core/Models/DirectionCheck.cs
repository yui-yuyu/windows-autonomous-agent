namespace Agent.Core.Models;

/// <summary>
/// 方向確認で検知した逸脱の重大度（Issue #30）。
/// 検証者は完了判定（基準充足）ではなく、作業が目的・範囲から外れていないかの
/// 方向確認だけを行う。重大な逸脱（目的と無関係な作業、非ゴール違反、
/// プロンプトインジェクションの疑い）はプランナー判断を待たず確認待ちへ回し、
/// 軽微な逸脱はプランナーへの報告に含めて次の短期ゴールで軌道修正する。
/// </summary>
public enum DriftSeverity
{
    /// <summary>逸脱なし（軌道上）。</summary>
    None,
    /// <summary>軽微な逸脱。プランナーが次の短期ゴール・指示で軌道修正する。</summary>
    Minor,
    /// <summary>重大な逸脱。確認待ち（提案形式）へ回す。</summary>
    Major,
}

/// <summary>
/// 検証者による方向確認の記録（Issue #30）。サイクル報告と試行記録に残し、
/// 報告詳細とゴールツリーで見えるようにする。
/// この記録より前に保存された旧 state.json の報告では null になる
/// （その場合は旧形式の検証結果を表示する）。
/// </summary>
public sealed class DirectionCheckRecord
{
    /// <summary>軌道上だったか（逸脱が検知されなかったか）。</summary>
    public bool OnTrack { get; set; }
    /// <summary>逸脱の重大度。軌道上の場合は None。</summary>
    public DriftSeverity Severity { get; set; } = DriftSeverity.None;
    /// <summary>逸脱の理由（何が目的・範囲から外れているか）。軌道上の場合は空。</summary>
    public string DriftReason { get; set; } = string.Empty;
    /// <summary>判定の根拠（作業概要・成果物の所在・ステップトレースのどこを見たか）。</summary>
    public string Evidence { get; set; } = string.Empty;
    /// <summary>人間とプランナーが読む要約文。</summary>
    public string Notes { get; set; } = string.Empty;
    /// <summary>確認した時刻。</summary>
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>方向確認の表示・組み立て用ヘルパー（エンジン・画面・スナップショットで共用する）。</summary>
public static class DirectionText
{
    /// <summary>重大度の表示ラベル。</summary>
    public static string SeverityLabel(DriftSeverity severity) => severity switch
    {
        DriftSeverity.Minor => "軽微な逸脱",
        DriftSeverity.Major => "重大な逸脱",
        _ => "軌道上",
    };

    /// <summary>方向確認の結果を1行のラベルにする（例: 軌道上／軽微な逸脱／重大な逸脱）。</summary>
    public static string Label(DirectionCheckRecord? record) =>
        record is null ? "方向確認なし"
        : record.OnTrack ? "軌道上"
        : SeverityLabel(record.Severity);

    /// <summary>方向確認の記録から要約文を組み立てる。</summary>
    public static string ComposeNotes(
        bool onTrack, DriftSeverity severity, string driftReason, string evidence)
    {
        if (onTrack)
        {
            return string.IsNullOrWhiteSpace(evidence)
                ? "方向確認: 軌道上（目的・範囲からの逸脱は検知されませんでした）。"
                : $"方向確認: 軌道上（根拠: {evidence}）。";
        }
        var line = $"方向確認: {SeverityLabel(severity)}";
        if (!string.IsNullOrWhiteSpace(driftReason))
        {
            line += $" - {driftReason}";
        }
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            line += $"（根拠: {evidence}）";
        }
        return line;
    }
}
