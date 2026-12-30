namespace Agent.Core.Engine.Runners;

/// <summary>
/// LLM／エージェント実行の境界（全役割の複合。Issue #53）。
/// 実装（MAF／Dummy）の組み立て側はこの複合で受け取り、利用側
/// （エンジン・窓口サービス・ブリッジ）へは役割別インターフェース
/// （IPlannerRunner／IWorkerRunner／IVerifierRunner／IFrontDeskRunner／
/// ICuratorRunner／IRunnerEvents）だけを渡す。
/// </summary>
public interface IAgentRunner
    : IPlannerRunner, IWorkerRunner, IVerifierRunner, IFrontDeskRunner,
      ICuratorRunner, IRunnerEvents
{
}
