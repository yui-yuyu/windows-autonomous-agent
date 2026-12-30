namespace Agent.Core.Engine.Runners;

/// <summary>
/// LLM／エージェント実行の境界（組み立て側が受け取る複合。Issue #53）。
/// プランナー／ワーカーは枠組みごとのインスタンスのため、この複合自体は
/// 役割インターフェースを実装せず、レジストリ（IFrameworkRunnerRegistry）
/// として枠組みごとのランナーを配る。検証者・窓口・整理役・イベントは
/// 枠組みに依らないため直接実装する。利用側（エンジン・窓口サービス・
/// ブリッジ）へは必要な役割別インターフェースだけを渡す。
/// </summary>
public interface IAgentRunner
    : IFrameworkRunnerRegistry, IVerifierRunner, IFrontDeskRunner,
      ICuratorRunner, IRunnerEvents
{
}
