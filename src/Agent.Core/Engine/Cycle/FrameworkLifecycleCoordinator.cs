using Agent.Core.Models;
using Agent.Core.Tools;
using CycleExecutionContext = Agent.Core.Engine.Cycle.GoalCycleEngine.CycleExecutionContext;

namespace Agent.Core.Engine.Cycle;

/// <summary>
/// 枠組みの選択とサイクル開始を同じ境界で確定する。変更予約中も進行中の
/// サイクルは終了できる。中止要求・待機・通知・セッション破棄はエンジン側で行う。
/// </summary>
internal sealed class FrameworkLifecycleCoordinator(AgentState state)
{
    private readonly AgentState _state = state;
    internal object Gate { get; } = new();
    private Reservation? _reservation;
    private volatile CycleExecutionContext? _cycle;
    internal CycleExecutionContext? Cycle => _cycle;

    internal enum Change { Switch, Archive, Reopen }

    internal Reservation ReserveChange(string key, Change change)
    {
        lock (Gate)
        {
            EnsureAvailable();
            var target = FindFramework(key)
                ?? throw new InvalidOperationException($"枠組みが見つかりません: {key}");
            if (change == Change.Switch && target.Status == GoalFrameworkStatus.Archived)
                throw new InvalidOperationException(
                    $"枠組み『{target.Goal.Title}』はアーカイブ済みのため、切り替えられません。");
            if (change == Change.Reopen) ValidateReopen(target);
            return _reservation = new Reservation(this, target, change);
        }
    }

    private void ValidateReopen(GoalFramework target)
    {
        if (target.ScheduleId is not null)
        {
            throw new InvalidOperationException(
                $"枠組み『{target.Goal.Title}』は定時実行のため再開・版上げできません。" +
                "内容を変えたい場合はスケジュールを取り消してから通常ゴールとして登録してください。");
        }
        if (_cycle?.Framework.Id == target.Id)
        {
            throw new InvalidOperationException(
                $"枠組み『{target.Goal.Title}』は現在実行中のため、再開・版上げはできません。" +
                "追加の指示は inject_directive で差し込んでください。");
        }
    }

    internal sealed class Reservation(FrameworkLifecycleCoordinator owner, GoalFramework target, Change change)
        : IDisposable
    {
        internal GoalFramework Target { get; } = target;
        internal Change Kind { get; } = change;

        public void Dispose()
        {
            lock (owner.Gate)
            {
                if (owner._reservation == this) owner._reservation = null;
            }
        }
    }

    private GoalFramework ValidateCommit(Reservation reservation, Change change)
    {
        var target = reservation.Target;
        if (_reservation != reservation || reservation.Kind != change
            || _state.FindFramework(target.Id) != target
            || (_cycle != null && (change != Change.Archive || _cycle.Framework == target)))
            throw new InvalidOperationException("枠組みの変更を確定できません。");
        return target;
    }

    private void EnsureAvailable()
    {
        if (_reservation != null)
            throw new InvalidOperationException("枠組みの変更中です。完了後にもう一度お試しください。");
    }

    internal CycleExecutionContext? BeginCycle(CancellationToken token, bool fromLoop,
        out CancellationToken cycleToken)
    {
        lock (Gate)
        {
            cycleToken = default;
            if (fromLoop && (_reservation != null || _cycle != null || !HasRunnableFramework()
                || _state.ActiveFramework?.PendingAttentionCycleNumber != null))
                return null;

            EnsureAvailable();
            if (_cycle != null)
                throw new InvalidOperationException("既にサイクルを実行中です。");

            var framework = PrepareCycleFramework();
            var source = CancellationTokenSource.CreateLinkedTokenSource(token);
            cycleToken = source.Token;
            return _cycle = new CycleExecutionContext(framework, source);
        }
    }

    internal void EndCycle()
    {
        lock (Gate) _cycle = null;
    }

    internal bool Register(GoalFramework framework, GoalSchedule? schedule = null)
    {
        lock (Gate)
        {
            EnsureAvailable();
            var activate = schedule is null && CanActivateNewFramework();
            _state.Frameworks.Add(framework);
            if (schedule != null) _state.Schedules.Add(schedule);
            if (activate) Select(framework);
            return activate;
        }
    }

    internal void Achieve(GoalFramework framework)
    {
        lock (Gate)
        {
            framework.Goal.Status = LongTermGoalStatus.Achieved;
            framework.Goal.UpdatedAt = DateTimeOffset.Now;
            framework.Status = GoalFrameworkStatus.Achieved;
            framework.UpdatedAt = DateTimeOffset.Now;
        }
    }

    internal GoalFramework? Switch(Reservation reservation)
    {
        lock (Gate)
        {
            var target = ValidateCommit(reservation, Change.Switch);
            if (target.Status == GoalFrameworkStatus.Archived)
            {
                throw new InvalidOperationException(
                    $"枠組み『{target.Goal.Title}』はアーカイブ済みのため、切り替えられません。");
            }
            return Select(target);
        }
    }

    // 待機前の参照を使わず、確定時の選択を休止する。
    private GoalFramework? Select(GoalFramework target, bool restart = false)
    {
        var previous = _state.ActiveFramework;
        if (previous != target && previous?.Status == GoalFrameworkStatus.Active)
        {
            previous.Status = GoalFrameworkStatus.Suspended;
            if (previous.Goal.Status == LongTermGoalStatus.Active)
            {
                previous.Goal.Status = LongTermGoalStatus.Suspended;
                previous.Goal.UpdatedAt = DateTimeOffset.Now;
            }
            previous.UpdatedAt = DateTimeOffset.Now;
        }
        ActivateFramework(target, restart);
        return previous;
    }

    internal GoalFramework? Reopen(Reservation reservation, string? newTitle, string? newDescription,
        string? reason, GoalPurpose? purposeUpdate, ConversationOrigin? origin)
    {
        lock (Gate)
        {
            var target = ValidateCommit(reservation, Change.Reopen);
            var goal = target.Goal;
            var fromVersion = goal.Version;
            if (!string.IsNullOrWhiteSpace(newTitle))
            {
                goal.Title = newTitle.Trim();
            }
            if (!string.IsNullOrWhiteSpace(newDescription))
            {
                goal.Description = newDescription.Trim();
            }
            goal.Version = fromVersion + 1;
            goal.ChangeHistory.Add(new GoalChangeRecord
            {
                ChangedAt = DateTimeOffset.Now,
                FromVersion = fromVersion,
                ToVersion = goal.Version,
                Reason = string.IsNullOrWhiteSpace(reason)
                    ? "追加の依頼による再開・版上げ"
                    : reason.Trim(),
                ApprovedBy = "上司役",
            });
            // ロードマップと完了条件は作り直す。目的・報告・教訓・作業フォルダ・
            // セッション文脈は引き継ぐ（セッションは版が上がっても同じ枠組み分を
            // 復元する。Issue #35）
            target.Roadmap = null;
            goal.CompletionCriteria = new List<string>();
            target.PendingAttentionCycleNumber = null;
            target.PendingRetryGoalId = null;
            if (purposeUpdate is not null)
            {
                target.Purpose.MergeFrom(purposeUpdate);
            }
            if (origin is not null)
            {
                target.Origin = origin.Clone();
            }
            FrameworkWorkspace.EnsureFolderName(target);
            return Select(target, restart: true);
        }
    }

    internal void Archive(Reservation reservation, DateTimeOffset now)
    {
        lock (Gate)
        {
            var target = ValidateCommit(reservation, Change.Archive);
            target.Status = GoalFrameworkStatus.Archived;
            if (target.Goal.Status == LongTermGoalStatus.Active)
            {
                target.Goal.Status = LongTermGoalStatus.Suspended;
                target.Goal.UpdatedAt = DateTimeOffset.Now;
            }
            // 定時実行の枠組みをアーカイブしたら、スケジュールも止めて
            // 実行待ち分を取り除く（記録は残る）
            if (target.ScheduleId is { } scheduleId
                && _state.FindSchedule(scheduleId) is { } schedule)
            {
                schedule.Enabled = false;
                schedule.CancelledAt ??= now;
                _state.ScheduleQueue.RemoveAll(q => q.ScheduleId == scheduleId);
                MailboxState.MarkScheduleFailed(
                    _state, scheduleId, null, "枠組みのアーカイブにより実行しません。");
                target.CurrentScheduleRunNumber = null;
                target.CurrentScheduleRunScheduledFor = null;
            }
            target.UpdatedAt = DateTimeOffset.Now;
            if (_state.ActiveFrameworkId == target.Id)
            {
                _state.ActiveFrameworkId = null;
            }
        }
    }

    /// <summary>Id の完全一致、次にタイトルの完全一致で枠組みを探す（無ければ null）。</summary>
    internal GoalFramework? FindFramework(string? frameworkIdOrTitle)
    {
        if (string.IsNullOrWhiteSpace(frameworkIdOrTitle))
        {
            return null;
        }
        var key = frameworkIdOrTitle.Trim();
        return _state.Frameworks.FirstOrDefault(f => f.Id == key)
               ?? _state.Frameworks.FirstOrDefault(f => f.Goal.Title == key);
    }

    /// <summary>
    /// 新規・派生枠組みをそのまま開始してよいか。アクティブな枠組みが無い場合に
    /// 加え、達成済み・アーカイブ済みだけがアクティブに残っている場合も開始する
    /// （達成後もアクティブポインタは残るため、null 判定だけだと新規依頼が
    /// 下書きになって切り替え指示なしに始まらない）。作業中（未完了）の
    /// 枠組みがある場合は従来どおり下書きとして積む。
    /// </summary>
    private bool CanActivateNewFramework()
    {
        var active = _state.ActiveFramework;
        return active is null
               || active.Status is GoalFrameworkStatus.Achieved or GoalFrameworkStatus.Archived
               || active.Goal.Status == LongTermGoalStatus.Achieved;
    }

    /// <summary>枠組みをアクティブにする（状態と長期ゴール側の状態を揃える）。</summary>
    private void ActivateFramework(GoalFramework framework, bool restart = false)
    {
        _state.ActiveFrameworkId = framework.Id;
        if (restart || framework.Status is GoalFrameworkStatus.Draft or GoalFrameworkStatus.Suspended)
        {
            framework.Status = GoalFrameworkStatus.Active;
        }
        if (restart || framework.Goal.Status is LongTermGoalStatus.Draft or LongTermGoalStatus.Suspended)
        {
            framework.Goal.Status = LongTermGoalStatus.Active;
            framework.Goal.UpdatedAt = DateTimeOffset.Now;
        }
        framework.UpdatedAt = DateTimeOffset.Now;
    }

    private GoalFramework PrepareCycleFramework()
    {
        // このサイクルの対象枠組みを捕捉する。途中で切り替えが起きても、
        // このサイクルの報告・進捗は捕捉した枠組みへ帰属する。
        var framework = _state.ActiveFramework
            ?? throw new InvalidOperationException(
                "アクティブな枠組み（長期ゴール）がありません。先にゴールを登録してください。");
        if (framework.Status == GoalFrameworkStatus.Archived)
        {
            throw new InvalidOperationException(
                $"枠組み『{framework.Goal.Title}』はアーカイブ済みのため、サイクルは実行しません。");
        }
        if (framework.Goal.Status == LongTermGoalStatus.Achieved
            || framework.Status == GoalFrameworkStatus.Achieved)
        {
            throw new InvalidOperationException("長期ゴールは達成済みです。これ以上サイクルは実行しません。");
        }
        if (framework.Status != GoalFrameworkStatus.Active)
        {
            // 下書き・休止中の枠組みがアクティブに指定されている場合は
            // 作業対象として有効化してから回す
            ActivateFramework(framework);
        }
        if (framework.PendingAttentionCycleNumber is not null)
        {
            throw new InvalidOperationException(
                $"サイクル {framework.PendingAttentionCycleNumber} の報告が確認待ちです。上司役の応答があるまで次サイクルへ進めません。");
        }

        return framework;
    }

    internal bool HasRunnableFramework()
    {
        var framework = _state.ActiveFramework;
        return framework is not null
               && framework.Status != GoalFrameworkStatus.Archived
               && framework.Status != GoalFrameworkStatus.Achieved
               && framework.Goal.Status != LongTermGoalStatus.Achieved
               && (framework.ScheduleId is null
                   || framework.CurrentScheduleRunNumber is not null);
    }

    internal bool TryStartNextQueuedRun(DateTimeOffset now, List<string> messages)
    {
        lock (Gate)
        {
            if (_reservation != null || _cycle != null || HasRunnableFramework()) return false;
            while (_state.ScheduleQueue.Count > 0)
            {
                var item = _state.ScheduleQueue[0];
                var schedule = _state.FindSchedule(item.ScheduleId);
                var framework = _state.FindFramework(item.FrameworkId);
                _state.ScheduleQueue.RemoveAt(0);
                if (schedule is null || framework is null
                    || framework.Status == GoalFrameworkStatus.Archived
                    || (!schedule.Enabled && schedule.CancelledAt is not null))
                {
                    MailboxState.MarkScheduleFailed(
                        _state, item.ScheduleId, item.ScheduledFor,
                        "スケジュール取消／枠組み不在のため実行しません。");
                    messages.Add($"実行キューの定時実行（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm}）は" +
                                "スケジュール取消／枠組み不在のため実行しません。");
                    continue;
                }
                StartScheduledRun(schedule, framework, item);
                _state.LastUpdatedAt = now;
                messages.Add($"定時実行 第{framework.CurrentScheduleRunNumber}回『{framework.Goal.Title}』を" +
                            $"開始します（予定 {item.ScheduledFor:yyyy/MM/dd HH:mm}）。" +
                            "ロードマップは今回分として作り直します。");
                return true;
            }
            return false;
        }
    }

    /// <summary>
    /// 定時実行の新しい実行回を開始する。実行回を数え上げ、ロードマップを
    /// 作り直せる状態（前回の達成を解く）にして枠組みをアクティブにする。
    /// ワーカー／プランナーの文脈は枠組み単位で維持されるため、回をまたいで
    /// 引き継がれる。一回限りは実行開始で無効化する。
    /// </summary>
    private void StartScheduledRun(
        GoalSchedule schedule, GoalFramework framework, ScheduledRunQueueItem item)
    {
        MailboxState.MarkScheduleStarted(
            _state, schedule.Id, item.ScheduledFor);
        framework.ScheduleRunCount++;
        framework.CurrentScheduleRunNumber = framework.ScheduleRunCount;
        framework.CurrentScheduleRunScheduledFor = item.ScheduledFor;
        framework.Roadmap = null;
        framework.PendingRetryGoalId = null;
        // 前回の落選候補は今回の計画へ持ち込まない
        framework.Backlog.RemoveAll(b => b.Status == BacklogItemStatus.Pending);
        Select(framework, restart: true);
        if (schedule.Recurrence == ScheduleRecurrence.Once)
        {
            schedule.Enabled = false;
        }
    }
}
