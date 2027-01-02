using Agent.Core.Engine.FrontDesk;

namespace Agent.Tests;

internal static class TransferApproval
{
    public static ToolApprovalService Approve()
    {
        var service = new ToolApprovalService();
        service.Changed += () =>
        {
            foreach (var request in service.Requests)
                service.Respond(request.Id, ApprovalResponse.Approve);
        };
        return service;
    }
}
