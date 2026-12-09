using System.ComponentModel;
using System.Text.Json;
using Agent.Core.Engine;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.State;
using Agent.Core.Tools;

namespace Agent.App;

public partial class MainWindow : System.Windows.Window
{
    private readonly AgentSettings _settings = new();
    private readonly AgentStateStore _store;
    private readonly AgentState _state = new();
    private readonly ToolSetup _toolSetup;
    private readonly GoalCycleEngine _engine;
    private readonly string _runnerName;
    private readonly System.Windows.Forms.NotifyIcon _trayIcon;
    private CancellationTokenSource? _runCts;
    private bool _exitRequested;
    private bool _stateCorrupted;
    private bool _stateRestored;

    public MainWindow()
    {
        InitializeComponent();

        _store = new AgentStateStore(_settings.StateFilePath);
        // ツール台帳（tools.json）を読み込む。検証は OnLoaded で非同期に行い、
        // ランナーは実行時点の検証結果を参照する（検証OKなツールだけが渡る）
        _toolSetup = ToolSetup.Load();
        // Azure 設定が揃っていれば MAF 実装、無ければダミーにフォールバックする
        IAgentRunner runner = _settings.HasAzureConfiguration
            ? new MafAgentRunner(_settings, toolSetup: _toolSetup)
            : new DummyAgentRunner();
        _runnerName = runner is MafAgentRunner ? "MAF（Azure OpenAI）" : "ダミー";
        _engine = new GoalCycleEngine(runner, _state);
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

        Loaded += OnLoaded;
    }

    /// <summary>起動時に前回の状態を復元する。壊れていても新規状態で起動し、落とさない。</summary>
    private async void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        // ツールの起動時検証（存在チェック＋バージョン確認）。失敗しても起動は継続する
        try
        {
            await _toolSetup.ValidateAsync();
        }
        catch (Exception ex)
        {
            ToolsStatusText.Text = $"ツール: 検証に失敗しました - {ex.Message}";
        }
        RefreshToolsStatus();

        try
        {
            var loaded = await _store.LoadAsync();
            CopyStateInto(_state, loaded);
            _stateRestored = loaded.CurrentGoal is not null
                             || loaded.CycleCount > 0
                             || loaded.Reports.Count > 0;
        }
        catch (JsonException)
        {
            // 状態ファイルが壊れている場合は新規状態のまま起動する
            _stateCorrupted = true;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"状態: 状態ファイルの読み込みに失敗しました（新規状態で起動） - {ex.Message}";
            return;
        }
        RefreshFromState();
    }

    private static void CopyStateInto(AgentState target, AgentState source)
    {
        target.CurrentGoal = source.CurrentGoal;
        target.ShortTermGoals.Clear();
        target.ShortTermGoals.AddRange(source.ShortTermGoals);
        target.Backlog.Clear();
        target.Backlog.AddRange(source.Backlog);
        target.Reports.Clear();
        target.Reports.AddRange(source.Reports);
        target.CycleCount = source.CycleCount;
        target.TotalInputTokens = source.TotalInputTokens;
        target.TotalOutputTokens = source.TotalOutputTokens;
        target.TotalTokens = source.TotalTokens;
        target.TotalCachedReadTokens = source.TotalCachedReadTokens;
        target.TotalCacheWriteTokens = source.TotalCacheWriteTokens;
        target.Lessons.Clear();
        target.Lessons.AddRange(source.Lessons);
        target.LastUpdatedAt = source.LastUpdatedAt;
    }

    /// <summary>復元した状態を画面に反映する（長期ゴール、報告履歴、復元した旨の表示）。</summary>
    private void RefreshFromState()
    {
        if (_state.CurrentGoal is not null)
        {
            GoalTitleBox.Text = _state.CurrentGoal.Title;
        }
        ReportsList.Items.Clear();
        foreach (var report in _state.Reports)
        {
            ReportsList.Items.Insert(0, FormatReportLine(report));
        }
        UpdateTokenUsageDisplay();

        StatusText.Text = _stateCorrupted
            ? "状態: 状態ファイルが壊れていたため、新規状態で起動しました"
            : _stateRestored
                ? $"状態: 前回の状態を復元しました（完了サイクル {_state.CycleCount} 件、最終更新 {_state.LastUpdatedAt:yyyy/MM/dd HH:mm}）／ ランナー: {_runnerName}"
                : $"状態: 停止中 ／ ランナー: {_runnerName}";
    }

    private static string FormatReportLine(CycleReport report)
    {
        var mark = report.NeedsSupervisorAttention ? "【確認待ち】" : "【報告】";
        var cache = report.CachedReadTokens > 0 || report.CacheWriteTokens > 0
            ? $"（読 {report.CachedReadTokens:N0}／書 {report.CacheWriteTokens:N0}）"
            : string.Empty;
        var tokens = report.TotalTokens > 0
            ? $"（トークン 入力 {report.InputTokens:N0}{cache} / 出力 {report.OutputTokens:N0} / 合計 {report.TotalTokens:N0}）"
            : string.Empty;
        return $"#{report.CycleNumber} {mark} {report.ShortTermGoalTitle} - {report.CompletedSummary}{tokens}";
    }

    /// <summary>ツール台帳の検証結果をステータス付近に小さく表示する。</summary>
    private void RefreshToolsStatus()
    {
        if (_toolSetup.LoadError is not null)
        {
            ToolsStatusText.Text = $"ツール: {_toolSetup.LoadError}（ツール無しで動作）";
            return;
        }
        if (_toolSetup.ConfigPath is null)
        {
            ToolsStatusText.Text = "ツール: tools.json が見つかりません（ツール無しで動作）";
            return;
        }
        var parts = _toolSetup.AllStatuses.Select(s => s.Status switch
        {
            ToolStatus.Ok => $"{s.ToolId} OK",
            ToolStatus.Missing => $"{s.ToolId} 未配置",
            ToolStatus.Error => $"{s.ToolId} エラー（{s.Detail}）",
            _ => $"{s.ToolId} 未検証",
        });
        ToolsStatusText.Text = "ツール: " + string.Join(" / ", parts);
    }

    /// <summary>累計トークン消費をステータス付近に小さく表示する。</summary>
    private void UpdateTokenUsageDisplay()
    {
        TokenUsageText.Text =
            $"累計トークン: 入力 {_state.TotalInputTokens:N0}（読 {_state.TotalCachedReadTokens:N0}／書 {_state.TotalCacheWriteTokens:N0}）" +
            $" / 出力 {_state.TotalOutputTokens:N0} / 合計 {_state.TotalTokens:N0}";
    }

    /// <summary>状態を保存する。失敗してもアプリは落とさず、ステータスに表示する。</summary>
    private async Task SaveStateAsync()
    {
        try
        {
            await _store.SaveAsync(_state);
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() => StatusText.Text = $"状態: 状態の保存に失敗しました - {ex.Message}");
        }
    }

    private async void StartButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        _state.CurrentGoal = new LongTermGoal
        {
            Title = GoalTitleBox.Text.Trim(),
            Status = LongTermGoalStatus.Active,
        };
        await SaveStateAsync();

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
        catch (Exception ex)
        {
            StatusText.Text = $"状態: エラーで停止しました - {ex.Message}";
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

    private async void OnReportProduced(CycleReport report)
    {
        Dispatcher.Invoke(() =>
        {
            ReportsList.Items.Insert(0, FormatReportLine(report));
            UpdateTokenUsageDisplay();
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
        // サイクル完了ごとに状態を保存する
        await SaveStateAsync();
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

    private async void ExitFromTray()
    {
        _exitRequested = true;
        _runCts?.Cancel();
        // 終了前に状態を保存する
        await SaveStateAsync();
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        System.Windows.Application.Current.Shutdown();
    }
}
