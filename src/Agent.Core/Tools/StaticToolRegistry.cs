using System.Reflection;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

/// <summary>グループ内の登録順が公開順。実行インスタンスは登録時に保持しない。</summary>
internal static class StaticToolRegistry
{
    internal static readonly ToolDescriptor[] Files =
    [
        Register(c => new FileListTool(c.Files!, c.Recorder), t => t.ListFiles),
        Register(c => new FileReadTool(c.Files!, c.Recorder), t => t.ReadTextAsync),
        Register(c => new FileWriteTool(c.Files!, c.Recorder), t => t.WriteTextAsync),
        Register(c => new FileCopyTool(c.Files!, c.Recorder, c.Approvals), t => t.CopyFile),
        Register(c => new FileReplaceRegexTool(c.Files!, c.Recorder), t => t.ReplaceRegexAsync),
        Register(c => new FileMoveTool(c.Files!, c.Recorder, c.Approvals), t => t.MoveFile),
    ];

    internal static readonly ToolDescriptor[] FrontDesk =
    [
        Register(c => new GetStatusTool(c.Actions!, c.OnToolCalled), t => t.GetStatusAsync),
        Register(c => new ListGoalsTool(c.Actions!, c.OnToolCalled), t => t.ListGoalsAsync),
        Register(c => new GetFrameworkReportTool(c.Actions!, c.OnToolCalled), t => t.GetFrameworkReportAsync),
        Register(c => new AddGoalTool(c.Actions!, c.OnToolCalled), t => t.AddGoalAsync),
        Register(c => new ReopenGoalTool(c.Actions!, c.OnToolCalled), t => t.ReopenGoalAsync),
        Register(c => new DeriveGoalTool(c.Actions!, c.OnToolCalled), t => t.DeriveGoalAsync),
        Register(c => new SwitchGoalTool(c.Actions!, c.OnToolCalled), t => t.SwitchGoalAsync),
        Register(c => new ArchiveGoalTool(c.Actions!, c.OnToolCalled), t => t.ArchiveGoalAsync),
        Register(c => new UpdateGoalPurposeTool(c.Actions!, c.OnToolCalled), t => t.UpdateGoalPurposeAsync),
        Register(c => new InjectDirectiveTool(c.Actions!, c.OnToolCalled), t => t.InjectDirectiveAsync),
        Register(c => new CancelCurrentActivityTool(c.Actions!, c.OnToolCalled), t => t.CancelCurrentActivityAsync),
        Register(c => new PauseFrameworkTool(c.Actions!, c.OnToolCalled), t => t.PauseFrameworkAsync),
        Register(c => new ResumeFrameworkTool(c.Actions!, c.OnToolCalled), t => t.ResumeFrameworkAsync),
        Register(c => new AddScheduleTool(c.Actions!, c.OnToolCalled), t => t.AddScheduleAsync),
        Register(c => new ListSchedulesTool(c.Actions!, c.OnToolCalled), t => t.ListSchedulesAsync),
        Register(c => new CancelScheduleTool(c.Actions!, c.OnToolCalled), t => t.CancelScheduleAsync),
        Register(c => new RespondAttentionTool(c.Actions!, c.OnToolCalled), t => t.RespondAttentionAsync),
    ];

    internal static readonly ToolDescriptor[] Knowledge =
    [
        Register(c => new KnowledgeReadTool(c.Knowledge, c.OnToolCalled), t => t.ReadKnowledge),
        Register(c => new KnowledgeAppendTool(c.Knowledge, c.Role, c.Recorder, c.OnToolCalled), t => t.AppendKnowledge),
        Register(c => new KnowledgeUpdateTool(c.Knowledge, c.Role, c.Recorder, c.OnToolCalled), t => t.UpdateKnowledge),
        Register(c => new KnowledgeCreateCategoryTool(c.Knowledge, c.Role), t => t.CreateKnowledgeCategory),
    ];

    internal static readonly ToolDescriptor[] Framework =
    [
        Register(c => new FrameworkNoteAppendTool(c.Framework!, KnowledgeRoles.Label(c.Role), c.Recorder), t => t.AppendFrameworkNote),
    ];

    private static ToolDescriptor Register<T>(Func<ToolExecutionContext, T> create, Func<T, Delegate> bind)
    {
        var tool = typeof(T).GetCustomAttribute<ToolAttribute>()
            ?? throw new InvalidOperationException($"{typeof(T).Name} に Tool 属性がありません。");
        var overrides = typeof(T).GetCustomAttributes<ToolDescriptionAttribute>()
            .ToDictionary(a => a.Role, a => a.Description);
        return new(tool.Id, tool.Description, tool.AllowedRoles, tool.DefaultRoles,
            context => bind(create(context)), overrides, tool.CatalogSummary);
    }
}
