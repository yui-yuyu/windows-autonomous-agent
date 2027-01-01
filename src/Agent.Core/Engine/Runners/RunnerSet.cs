using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Curator;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Verifier;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// 組み立て時にだけ使う。生成は Factory、保持は RunnerSet、実行は役割別 Runner が担う。
/// 生成順序の都合で、窓口だけは <see cref="IFrontDeskActions"/> を受け取って生成する。
/// </summary>
public sealed record RunnerSet(
    IFrameworkRunnerRegistry FrameworkRunners,
    IVerifierRunner Verifier,
    ICuratorRunner Curator,
    Func<IFrontDeskActions, IFrontDeskRunner> CreateFrontDesk);
