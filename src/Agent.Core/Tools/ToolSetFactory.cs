using Agent.Core.Knowledge;
using Microsoft.Extensions.AI;

namespace Agent.Core.Tools;

internal static class ToolSetFactory
{
    public static List<AITool> Build(ToolExecutionContext context, IEnumerable<ToolDescriptor>? selectedCli = null)
    {
        var tools = new List<AITool>();
        if (!context.IncludeTools)
        {
            return tools;
        }

        // 役割ごとの既定ツールに、明示的に選択されたツールを追加する。役割とチャネルの制限は両方に適用する。
        void Add(IEnumerable<ToolDescriptor> descriptors, bool selected = false)
        {
            foreach (var tool in descriptors)
            {
                if (!tool.AllowedRoles.Contains(context.Role)
                    || (!selected && !tool.DefaultRoles.Contains(context.Role))
                    || context.Channel?.IsToolAllowed(tool.Id) == false)
                {
                    continue;
                }
                tools.Add(ToolFunctionFactory.Create(tool, context));
            }
        }

        // ワーカーの CLI はファイルと共有ナレッジの間。窓口は Actions 未設定でも
        // チャネルが許可するナレッジを利用できる。
        Add(StaticToolRegistry.Files);
        if (context.Role == KnowledgeRole.Worker && selectedCli is not null)
        {
            Add(selectedCli, selected: true);
        }
        if (context.Actions is not null)
        {
            Add(StaticToolRegistry.FrontDesk);
        }
        Add(StaticToolRegistry.Knowledge);
        Add(StaticToolRegistry.Framework);
        return tools;
    }
}
