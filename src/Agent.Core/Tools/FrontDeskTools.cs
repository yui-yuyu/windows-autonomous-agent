using System.ComponentModel;
using Agent.Core.Engine;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

/// <summary>
/// 窓口エージェントの関数ツールのホスト。「長期ゴールの枠組み」への作用は
/// すべてここから IFrontDeskActions（ブリッジ）経由で行い、状態変更は
/// エンジン／状態ストアを通る。状況の質問応答は会話でよいが、状態に作用する
/// 操作は画面側の自由文解釈ではなく、このツール呼び出しとして実装する。
/// </summary>
public sealed class FrontDeskToolFunctions
{
    private readonly IFrontDeskActions _actions;

    public FrontDeskToolFunctions(IFrontDeskActions actions)
    {
        _actions = actions ?? throw new ArgumentNullException(nameof(actions));
    }

    [Description("現在の状態（長期ゴール、ロードマップ進捗、直近の報告、確認待ち、累計トークン、現在のフェーズ）を取得する。状況を正確に把握し直したいときに使う。")]
    public Task<string> GetStatusAsync(CancellationToken cancellationToken) =>
        _actions.GetStatusAsync(cancellationToken);

    [Description("上司役の指示（作業の進め方に関する自由文の指示）を枠組みへ差し込む。指示は状態ストアに記録され、プランナーが今後の提案で参照する。")]
    public Task<string> InjectDirectiveAsync(
        [Description("指示の内容（上司役の発話を短く要約したもの）")] string directive,
        CancellationToken cancellationToken) =>
        _actions.InjectDirectiveAsync(directive, cancellationToken);

    [Description("実行中のサイクル／短期ゴールを中止する（協調的キャンセル）。中止された短期ゴールは理由つきで記録され、そのサイクルの報告に介入として残る。実行中でなければ何もしない。")]
    public Task<string> CancelCurrentActivityAsync(
        [Description("中止の理由（上司役の発話から読み取れる理由）")] string reason,
        CancellationToken cancellationToken) =>
        _actions.CancelCurrentActivityAsync(reason, cancellationToken);

    [Description("フレームワークを一時停止する。現在のサイクルが終わったところで止まり、再開まで新しいサイクルは始まらない。")]
    public Task<string> PauseFrameworkAsync(CancellationToken cancellationToken) =>
        _actions.PauseFrameworkAsync(cancellationToken);

    [Description("一時停止中のフレームワークを再開する。")]
    public Task<string> ResumeFrameworkAsync(CancellationToken cancellationToken) =>
        _actions.ResumeFrameworkAsync(cancellationToken);

    [Description("確認待ちの報告へ上司役の応答を適用する。action は approve（承認）／redirect（方向修正）／retry（やり直し）／update_goal（ゴール更新）。方向修正の場合は note に修正内容を入れる。確認待ちが無い、または変更提案が無いのに update_goal を指定した場合は適用されない。")]
    public Task<string> RespondAttentionAsync(
        [Description("応答の種類: approve / redirect / retry / update_goal")] string action,
        [Description("方向修正の内容などの補足メモ（任意）")] string? note,
        CancellationToken cancellationToken) =>
        _actions.RespondAttentionAsync(action, note, cancellationToken);
}

/// <summary>窓口セッションへ渡す関数ツール一式を組み立てる。</summary>
public static class FrontDeskToolBuilder
{
    public static IList<AITool> Build(IFrontDeskActions actions)
    {
        var host = new FrontDeskToolFunctions(actions);
        return new List<AITool>
        {
            Create(host, nameof(FrontDeskToolFunctions.GetStatusAsync), "get_status",
                "現在の状態スナップショットを取得する（読み取り専用）。"),
            Create(host, nameof(FrontDeskToolFunctions.InjectDirectiveAsync), "inject_directive",
                "上司指示を枠組みへ差し込む。状態ストアに記録され、プランナーが参照する。"),
            Create(host, nameof(FrontDeskToolFunctions.CancelCurrentActivityAsync), "cancel_current_activity",
                "実行中のサイクル／短期ゴールを協調的に中止する。実行中でなければ何もしない。"),
            Create(host, nameof(FrontDeskToolFunctions.PauseFrameworkAsync), "pause_framework",
                "フレームワークを一時停止する。"),
            Create(host, nameof(FrontDeskToolFunctions.ResumeFrameworkAsync), "resume_framework",
                "フレームワークを再開する。"),
            Create(host, nameof(FrontDeskToolFunctions.RespondAttentionAsync), "respond_attention",
                "確認待ちへの応答（承認／方向修正／やり直し／ゴール更新）を適用する。"),
        };
    }

    private static AIFunction Create(object host, string methodName, string name, string description)
    {
        var method = host.GetType().GetMethod(methodName)
                     ?? throw new InvalidOperationException($"メソッド {methodName} が見つかりません。");
        return AIFunctionFactory.Create(method, host, new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
        });
    }
}
