using Agent.Core.Engine.Runners.Curator;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Verifier;

namespace Agent.Core.Engine.Runners;

/// <summary>
/// LLM／エージェント実行の境界（組み立て側が受け取る複合。Issue #53）。
/// プランナー／ワーカーは枠組みごとのインスタンスのため、この複合自体は
/// 役割インターフェースを実装せず、レジストリ（IFrameworkRunnerRegistry）
/// として枠組みごとのランナーを配る。検証者・窓口・整理役は枠組みに
/// 依らないため直接実装する。利用側（エンジン・窓口サービス・ブリッジ）へは
/// 必要な役割別インターフェースだけを渡す。途中経過の通知はこの複合には
/// 含めず、組み立て側が IAgentCallObserver（既定は RunnerEventHub）を
/// 生成して注入し、購読もそちらで行う（Issue #53 続き）。
/// </summary>
public interface IAgentRunner
    : IFrameworkRunnerRegistry, IVerifierRunner, IFrontDeskRunner,
      ICuratorRunner
{
}
