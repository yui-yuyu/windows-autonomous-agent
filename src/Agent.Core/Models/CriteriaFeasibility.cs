namespace Agent.Core.Models;

/// <summary>
/// ワーカーによる「検証基準の実現可能性」申告1件（Issue #27）。
/// 実行冒頭で、与えられたツール（スキルで絞られたCLIツール＋ファイル基本ツール）では
/// 満たせない・証拠を作れない基準がある場合に、作業を始める前に申告する。
/// 申告は自己申告であり、そのまま鵜呑みにはしない。プランナーが判断して
/// 基準修正／スキル（ツール）変更／申告の却下のいずれかを決める。
/// </summary>
public sealed class CriteriaInfeasibilityDeclaration
{
    /// <summary>実現できないと申告された検証基準の文面（固定済み基準のいずれか）。</summary>
    public string Criterion { get; set; } = string.Empty;
    /// <summary>なぜ与えられたツールでは満たせないのかの理由。</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>実現可能性の申告に対するプランナーの判断。</summary>
public enum CriteriaFeasibilityDecision
{
    /// <summary>基準を修正して実行させる（作業開始前の是正）。</summary>
    RevisedCriteria,
    /// <summary>スキル（＝使えるCLIツール）を追加・変更して実行させる。</summary>
    ChangedSkill,
    /// <summary>申告を退けて、基準もスキルも変えずにそのまま実行させる。</summary>
    Rejected,
    /// <summary>申告→判断の往復上限に達し、判断せず確認待ち（提案形式）へ回した。</summary>
    Escalated,
}

/// <summary>
/// 実現可能性の申告→プランナー判断の往復1回分の記録（Issue #27）。
/// 基準修正は「作業開始前の是正」として扱い、修正前後の基準と理由を残す。
/// 検証リトライ中の基準緩和には使わない（申告が効くのは実行冒頭のみ）。
/// 短期ゴールとサイクル報告の両方に残し、報告詳細とゴールツリーで見えるようにする。
/// この記録より前に保存された旧 state.json では空になる。
/// </summary>
public sealed class CriteriaFeasibilityRecord
{
    /// <summary>申告→判断の往復の回数（1始まり）。</summary>
    public int Round { get; set; }
    /// <summary>申告を受けた時刻。</summary>
    public DateTimeOffset DeclaredAt { get; set; } = DateTimeOffset.Now;
    /// <summary>ワーカーの申告（実現できない基準と理由）。</summary>
    public List<CriteriaInfeasibilityDeclaration> Declarations { get; set; } = new();
    /// <summary>プランナーの判断。</summary>
    public CriteriaFeasibilityDecision Decision { get; set; }
    /// <summary>判断の理由（プランナーの説明）。</summary>
    public string DecisionReason { get; set; } = string.Empty;
    /// <summary>判断前の検証基準（修正前）。</summary>
    public List<string> CriteriaBefore { get; set; } = new();
    /// <summary>判断後の検証基準（修正後。却下・スキル変更では判断前と同じ）。</summary>
    public List<string> CriteriaAfter { get; set; } = new();
    /// <summary>判断前のスキル名（未指定なら null）。</summary>
    public string? SkillBefore { get; set; }
    /// <summary>判断後のスキル名（未指定なら null）。</summary>
    public string? SkillAfter { get; set; }
}
