using Agent.Core.Engine.FrontDesk;
using Agent.Core.Knowledge;
using Agent.Core.Models;

namespace Agent.Core.Tools;

/// <summary>実行ごとの依存関係。個々のツールには必要なものだけを渡す。</summary>
internal sealed record ToolExecutionContext(
    KnowledgeRole Role,
    KnowledgeStore Knowledge,
    FileTools? Files = null,
    GoalFramework? Framework = null,
    StepRecorder? Recorder = null,
    IFrontDeskActions? Actions = null,
    Action<string>? OnToolCalled = null,
    ConversationChannelConfig? Channel = null,
    bool IncludeTools = true,
    ToolApprovalService? Approvals = null);
