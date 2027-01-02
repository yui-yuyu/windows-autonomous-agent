using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.App;

public partial class MainWindow
{
    private bool _detached;

    private void SubscribeEvents()
    {
        Loaded += OnLoaded;
        StateChanged += Window_StateChanged;
        ReportsList.SelectionChanged += ReportsList_SelectionChanged;
        KnowledgeList.SelectionChanged += KnowledgeList_SelectionChanged;
        GoalTree.SelectedItemChanged += GoalTree_SelectedItemChanged;
        _elapsedTimer.Tick += OnTick;
        _runtime.ChatPosted += ChatPosted;
        _runtime.SaveFailed += SaveFailed;
        if (_runtime.Selection.UseMaf)
            _runtime.Observer.DiagnosticLog += ShowLog;
        _runtime.Observer.FrontDeskToolCalled += ToolCalled;
        _frontDesk.ReportDelivered += ReportDelivered;
        _engine.Log += ShowLog;
        _engine.ReportProduced += OnReportProduced;
        _engine.FrameworkChanged += FrameworkChanged;
        _engine.ScheduleChanged += ScheduleChanged;
        _engine.RunStateChanged += RunStateChanged;
        _engine.LoopFailed += LoopFailed;
        _engine.PhaseChanged += PhaseChanged;
        _engine.StepRecorded += StepRecorded;
        _engine.PhaseRecorded += PhaseRecorded;
        _engine.TokenUsageUpdated += TokenUsageUpdated;
        _engine.CompactionRecorded += CompactionRecorded;
        _engine.KnowledgeDistributed += KnowledgeDistributed;
    }

    private void UnsubscribeEvents()
    {
        _detached = true;
        Loaded -= OnLoaded;
        StateChanged -= Window_StateChanged;
        ReportsList.SelectionChanged -= ReportsList_SelectionChanged;
        KnowledgeList.SelectionChanged -= KnowledgeList_SelectionChanged;
        GoalTree.SelectedItemChanged -= GoalTree_SelectedItemChanged;
        _elapsedTimer.Tick -= OnTick;
        _runtime.ChatPosted -= ChatPosted;
        _runtime.SaveFailed -= SaveFailed;
        if (_runtime.Selection.UseMaf)
            _runtime.Observer.DiagnosticLog -= ShowLog;
        _runtime.Observer.FrontDeskToolCalled -= ToolCalled;
        _frontDesk.ReportDelivered -= ReportDelivered;
        _engine.Log -= ShowLog;
        _engine.ReportProduced -= OnReportProduced;
        _engine.FrameworkChanged -= FrameworkChanged;
        _engine.ScheduleChanged -= ScheduleChanged;
        _engine.RunStateChanged -= RunStateChanged;
        _engine.LoopFailed -= LoopFailed;
        _engine.PhaseChanged -= PhaseChanged;
        _engine.StepRecorded -= StepRecorded;
        _engine.PhaseRecorded -= PhaseRecorded;
        _engine.TokenUsageUpdated -= TokenUsageUpdated;
        _engine.CompactionRecorded -= CompactionRecorded;
        _engine.KnowledgeDistributed -= KnowledgeDistributed;
    }

    // 表示の失敗は診断ログと画面に残す。保存やエンジン操作はこの境界に含めない。
    private void TryRefresh(Action refresh)
    {
        if (_detached) return;
        try
        {
            refresh();
        }
        catch (Exception ex)
        {
            var path = DiagnosticLog.Write("メイン画面の更新", ex, _settings.LogDirectory);
            var note = path is null ? "診断ログを保存できませんでした。" : $"診断ログ: {path}";
            StatusText.Text = $"状態: 表示の更新に失敗しました - {ex.Message}（{note}）";
        }
    }

    private void InvokeDisplay(Action refresh) => Dispatcher.Invoke(() => TryRefresh(refresh));
    private void PostDisplay(Action refresh) => Dispatcher.BeginInvoke(() => TryRefresh(refresh));

    private void ShowLog(string message) => InvokeDisplay(() => StatusText.Text = $"状態: {message}");
    private void SaveFailed(string message) => ShowLog($"状態の保存に失敗しました - {message}");
    private void ChatPosted() => PostDisplay(RefreshChatList);
    private void ToolCalled(FrontDeskToolCallInfo info) => PostDisplay(() => OnFrontDeskToolCalled(info));
    private void FrameworkChanged() => PostDisplay(RefreshFrameworkViews);
    private void RunStateChanged(EngineRunState _) => PostDisplay(UpdateRunStateText);
    private void PhaseChanged(PhaseChangedInfo info) => PostDisplay(() => OnPhaseChanged(info));
    private void StepRecorded(StepRecordedInfo info) => PostDisplay(() => OnLiveStepRecorded(info));
    private void PhaseRecorded(PhaseRecordedInfo info) => PostDisplay(() => OnPhaseRecorded(info));
    private void TokenUsageUpdated(TokenUsageProgressInfo info) => PostDisplay(() => OnTokenUsageProgress(info));
    private void CompactionRecorded(CompactionEvent info) => PostDisplay(() => OnCompactionRecorded(info));
    private void KnowledgeDistributed(KnowledgeDistributionInfo info) => PostDisplay(() => OnKnowledgeDistributed(info));

    private void LoopFailed(string message) => PostDisplay(() =>
    {
        UpdateRunStateText();
        StatusText.Text = $"状態: エラーで停止しました - {message}" +
                          "（窓口チャットで再開を指示すると再起動します）";
        _trayIcon?.ShowBalloonTip(5000, "エラーで停止しました",
            $"{message}（窓口チャットで再開を指示してください）",
            System.Windows.Forms.ToolTipIcon.Error);
    });

    private void OnTick(object? sender, EventArgs e) => TryRefresh(() =>
    {
        if (_liveCycleActive)
        {
            UpdateLiveStatusText();
        }
        if (_chatPlaceholderVisible)
        {
            UpdateChatPlaceholder();
        }
    });

    private void ScheduleChanged() => PostDisplay(RefreshScheduleViews);

    private void ReportDelivered(DeliveredReport delivered) => PostDisplay(() =>
    {
        RefreshChatList();
        StatusText.Text = delivered.Kind switch
        {
            ReportDeliveryKind.Completed =>
                $"状態: 『{delivered.Framework?.Goal.Title}』が完了し、窓口へ報告しました",
            ReportDeliveryKind.AttentionRequired =>
                $"状態: 確認待ち - {delivered.Report?.EscalationReason}",
            _ => StatusText.Text,
        };
    });
}
