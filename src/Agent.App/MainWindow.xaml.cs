using System.ComponentModel;
using Agent.Core.Engine;
using Agent.Core.Models;

namespace Agent.App;

public partial class MainWindow : System.Windows.Window
{
    private readonly AgentState _state = new();
    private readonly GoalCycleEngine _engine;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private CancellationTokenSource? _runCts;
    private bool _exitRequested;

    public MainWindow()
    {
        InitializeComponent();

        _engine = new GoalCycleEngine(new DummyAgentRunner(), _state);
        _engine.ReportProduced += OnReportProduced;
        _engine.Log += message => Dispatcher.Invoke(
            () => StatusText.Text = $"状態: {message}");

        // トレイ常駐の土台: 閉じる=トレイ格納、終了はトレイメニューからのみ
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Windows Autonomous Agent",
            Visible = true,
        };
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("開く", null, (_, _) => ShowFromTray());
        menu.Items.Add("終了", null, (_, _) => ExitFromTray());
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => ShowFromTray();
    }

    private async void StartButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _state.CurrentGoal = new LongTermGoal
        {
            Title = GoalTitleBox.Text.Trim(),
            Status = LongTermGoalStatus.Active,
        };

        StartButton.IsEnabled = false;
        PauseButton.IsEnabled = true;
        StatusText.Text = "状態: 稼働中";

        _runCts = new CancellationTokenSource();
        try
        {
            await _engine.RunContinuouslyAsync(_runCts.Token);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "状態: 停止中";
        }
        finally
        {
            StartButton.IsEnabled = true;
            PauseButton.IsEnabled = false;
        }
    }

    private void PauseButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _runCts?.Cancel();
        StatusText.Text = "状態: 一時停止";
    }

    private void OnReportProduced(CycleReport report)
    {
        Dispatcher.Invoke(() =>
        {
            var mark = report.NeedsSupervisorAttention ? "【確認待ち】" : "【報告】";
            ReportsList.Items.Insert(0,
                $"#{report.CycleNumber} {mark} {report.ShortTermGoalTitle} - {report.CompletedSummary}");
            StatusText.Text = report.NeedsSupervisorAttention
                ? $"状態: 確認待ち - {report.EscalationReason}"
                : $"状態: サイクル {report.CycleNumber} 完了";
            if (report.NeedsSupervisorAttention)
            {
                _trayIcon.ShowBalloonTip(5000, "確認が必要です",
                    report.EscalationReason ?? "サイクル報告を確認してください。",
                    System.Windows.Forms.ToolTipIcon.Warning);
            }
        });
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_exitRequested)
        {
            return;
        }
        // 閉じても終了せずトレイに格納し、エンジンは継続する
        e.Cancel = true;
        Hide();
        _trayIcon.ShowBalloonTip(3000, "Windows Autonomous Agent",
            "トレイに格納しました。処理は継続しています。",
            System.Windows.Forms.ToolTipIcon.Info);
    }

    private void ShowFromTray()
    {
        Show();
        WindowState = System.Windows.WindowState.Normal;
        Activate();
    }

    private void ExitFromTray()
    {
        _exitRequested = true;
        _runCts?.Cancel();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        System.Windows.Application.Current.Shutdown();
    }
}
