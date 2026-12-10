namespace Agent.Core.Engine;

/// <summary>
/// 窓口エージェントが「長期ゴールの枠組み」へ作用するためのツールブリッジ。
/// 窓口セッションの関数ツール（get_status／inject_directive／
/// cancel_current_activity／pause_framework／resume_framework／
/// respond_attention）はこのインターフェース越しにだけ状態へ作用し、
/// 実装側はすべての作用をエンジン／状態ストア経由で行う
/// （窓口が状態を直接書き換えることはない）。
/// 各メソッドは、ツール結果としてモデルへ返す短い結果文を返す。
/// </summary>
public interface IFrontDeskActions
{
    /// <summary>現在の状態スナップショットを取得する（読み取り専用）。</summary>
    Task<string> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>上司指示を枠組みへ差し込む（状態ストアへ記録し、プランナーが参照する）。</summary>
    Task<string> InjectDirectiveAsync(string directive, CancellationToken cancellationToken);

    /// <summary>実行中のサイクル／短期ゴールを協調的に中止する。実行中でなければ何もしない。</summary>
    Task<string> CancelCurrentActivityAsync(string reason, CancellationToken cancellationToken);

    /// <summary>フレームワークを一時停止する。</summary>
    Task<string> PauseFrameworkAsync(CancellationToken cancellationToken);

    /// <summary>フレームワークを再開する。</summary>
    Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken);

    /// <summary>
    /// 確認待ちへの応答を適用する。action は approve／redirect／retry／update_goal。
    /// 前提条件（確認待ちがあること、update_goal は変更提案があること）を満たさない
    /// 場合は適用せず、その旨の結果文を返す。
    /// </summary>
    Task<string> RespondAttentionAsync(string action, string? note, CancellationToken cancellationToken);
}
