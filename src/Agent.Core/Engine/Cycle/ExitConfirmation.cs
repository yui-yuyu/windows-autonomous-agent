namespace Agent.Core.Engine.Cycle;

/// <summary>
/// アプリ終了確認の判定と文言（画面の閉じるボタン用）。
/// 閉じるボタンは確認ダイアログを経て完全終了し、最小化ボタンが
/// トレイ格納を担う。文言生成を画面から切り離して単体確認できるようにする。
/// </summary>
public static class ExitConfirmation
{
    /// <summary>
    /// 終了時に中断される作業があるか。サイクル実行中（稼働状態・ライブ表示）と
    /// 窓口チャットの応答待ちを作業中とみなす。一時停止・確認待ち・待機中は
    /// 状態が保存済みで、終了しても失われる作業は無い。
    /// </summary>
    public static bool IsWorkInProgress(
        EngineRunState runState, bool cycleActive, bool chatSending) =>
        runState == EngineRunState.Running || cycleActive || chatSending;

    /// <summary>
    /// 確認ダイアログの本文。作業中でも終了はでき、状態は保存されて
    /// 再起動後に再開できることを伝える。常駐を続けたい場合の導線
    /// （最小化ボタンでトレイ格納）も併せて示す。
    /// </summary>
    public static string BuildMessage(bool workInProgress, string? goalTitle)
    {
        if (!workInProgress)
        {
            return "Windows Autonomous Agent を終了しますか？\n\n" +
                   "トレイに格納して常駐を続けたい場合は、キャンセルして" +
                   "最小化ボタンを使ってください。";
        }

        var target = string.IsNullOrWhiteSpace(goalTitle)
            ? "実行中の作業"
            : $"実行中の作業（『{goalTitle.Trim()}』）";
        return $"{target}があります。終了しますか？\n\n" +
               "状態は保存されるので、再起動後に再開できます。" +
               "作業を続けたい場合はキャンセルして、最小化ボタンで" +
               "トレイに格納してください。";
    }
}
