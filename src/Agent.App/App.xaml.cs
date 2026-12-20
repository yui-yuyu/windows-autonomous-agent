using Agent.Core.Settings;

namespace Agent.App;

/// <summary>
/// トレイ常駐のため、終了は明示的（閉じるボタンの確認後、または
/// トレイメニューの「終了」）のみ。最小化ボタンでトレイに格納する。
/// </summary>
public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        // 起動の最初に .env をプロセス環境変数へ適用し、プログラム全体で有効にする。
        // HttpClient.DefaultProxy が https_proxy 等を拾うのは初回 HTTP 利用時なので、
        // AgentSettings の解決や通信が始まる前にここで適用する。
        // 実環境変数が優先され、.env の値で上書きされることはない。
        DotEnv.ApplyToProcessEnvironment();
        base.OnStartup(e);
    }
}
