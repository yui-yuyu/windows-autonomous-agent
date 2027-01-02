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
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 起動の最初に .env をプロセス環境変数へ適用し、プログラム全体で有効にする。
        // HttpClient.DefaultProxy が https_proxy 等を拾うのは初回 HTTP 利用時なので、
        // AgentSettings の解決や通信が始まる前にここで適用する。
        // 実環境変数が優先され、.env の値で上書きされることはない。
        DotEnv.ApplyToProcessEnvironment();
        base.OnStartup(e);
        MainWindow = new MainWindow(new AppRuntime());
        MainWindow.Show();
    }

    private void OnDispatcherUnhandledException(
        object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        var path = DiagnosticLog.Write("UI スレッドの未処理例外", e.Exception);
        var location = path is null ? "診断ログを保存できませんでした。" : $"診断ログ: {path}";
        System.Windows.MessageBox.Show(
            $"予期しないエラーが発生しました。\n{e.Exception.GetBaseException().Message}\n\n{location}",
            "WindowsAutonomousAgent",
            System.Windows.MessageBoxButton.OK,
            System.Windows.MessageBoxImage.Error);
        // 状態の整合性を保証できないため、Handled は変更せず WPF の既定の終了処理に委ねる。
    }
}
