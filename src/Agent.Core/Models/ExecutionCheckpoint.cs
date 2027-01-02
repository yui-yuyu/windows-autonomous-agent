namespace Agent.Core.Models;

public enum ExecutionStage { Planned = 1, Executing, DirectionChecking, Evaluating, Reporting, Published }
public enum ExecutionStatus { Running, Interrupted, Completed, Cancelled, Failed }

/// <summary>枠組みの直近の実行。ツール単位の記録がないため実行開始後は自動再送しない。</summary>
public sealed record ExecutionCheckpoint(
    string FrameworkId, int GoalVersion, string GoalId, int CycleNumber,
    Guid RunId, Guid AttemptId, int? ScheduleRunNumber, ExecutionStage Stage,
    ExecutionStatus Status, bool OutcomeUnknown = false,
    string? BlockedRevision = null, string? RevisionNote = null);
