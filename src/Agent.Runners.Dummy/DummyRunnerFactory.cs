using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.FrontDesk;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Agent.Runners.Dummy.Curator;
using Agent.Runners.Dummy.FrontDesk;
using Agent.Runners.Dummy.Planner;
using Agent.Runners.Dummy.Shared;
using Agent.Runners.Dummy.Verifier;
using Agent.Runners.Dummy.Worker;

namespace Agent.Runners.Dummy;

/// <summary>
/// ダミー実装の組み立て専用 Factory。MAF／Azure 接続前の配線確認に使う。
/// 決定的な再現ルール:
/// - 3の倍数のサイクルでは長期ゴール変更提案を出し、確認型報告（確認待ち）を再現する。
/// - ロードマップは固定の3ステップを返し、評価は「そのサイクルの短期ゴールが紐づく
///   ステップを、方向確認が軌道上なら完了、軽微な逸脱なら進行中のままにする」規則で
///   進める。そのため素直に回すと4サイクル目（3サイクル目の確認待ちへ承認で応答した後）に
///   長期ゴール達成まで届く。
/// - 方向確認（Issue #30）: 短期ゴールのタイトル／期待成果物に「（重大な逸脱）」が
///   あれば重大な逸脱（確認待ち）、「（逸脱）」があれば軽微な逸脱（プランナー報告で
///   軌道修正）として決定的に再現する。それ以外は軌道上。
/// - ゴールの実現可能性（Issue #27、#30 で再定義）: 短期ゴールのタイトル／期待成果物に
///   マーカーがある場合に決定的に再現する。「（ツールで実現不可能）」は実行冒頭に
///   申告され、プランナー判断で実現可能なゴールへ修正されて完了まで進む。
///   「（申告を退ける）」は申告が却下され、そのまま実行して完了する。
///   「（往復上限）」は修正後もマーカーが残るため申告が繰り返され、往復上限で
///   確認待ちになる。
/// - 共有ナレッジ（Issue #25）: KnowledgeStore が渡された場合、MAF と同じ対象・文面で
///   配布イベントを発火する（窓口は目次のみ、整理役は全分類。フェーズ記録と
///   画面の可視化の配線確認用）。窓口キーワード「ナレッジ追記: 分類 | 内容」で追記、
///   「ナレッジ一覧」で目次を返す。整理役は重複行の除去を決定的に行う。
///   ストアが渡されない場合はナレッジ関連の動作を一切しない。
/// - 停滞検知（Issue #37）: 長期ゴールのタイトルに「（停滞）」があれば、評価で
///   ステップを完了にせず進行中のままにし、3の倍数サイクルの変更提案も出さない。
///   完了ステップ数が増えないまま回り続け、エンジンの停滞検知（既定5サイクル）で
///   確認待ちになる様子を決定的に再現する。
/// - 枠組みメモ（Issue #44）: 実行のたびに記録を枠組みメモへ追記し、
///   framework_note_append のステップとして残す（作業ログファイルは作らない）。
/// - ワーカー文脈の維持（Issue #29）: 実際の文脈は持たないが、枠組み＋長期ゴールの
///   版に紐づく継続状態（新規／同一ゴール継続／前ゴールから引き継ぎ）を追跡し、
///   実行サマリーに明記する。版上げは次ゴール扱い、破棄後は新規に戻り、
///   中止時は保存しないため最後に保存できた継続状態が残る。
///
/// 生成はこの Factory、保持は RunnerSet、実行は役割別 Runner が担う（Issue #53）。
/// 計測は DummyCallMeasurement、役割別実装は DummyPlannerRunner /
/// DummyWorkerRunner（枠組みごとのインスタンス。文脈管理は
/// DummyPlannerSession / DummyWorkerSession が担い、レジストリが
/// セッションと Runner の組を生成・保持して注入する）/
/// DummyFrontDeskRunner / DummyVerifierRunner / DummyCuratorRunner。
/// </summary>
public static class DummyRunnerFactory
{
    public static RunnerSet Create(
        IAgentCallObserver observer, KnowledgeStore? knowledgeStore = null,
        AgentSettings? settings = null, ToolSetup? toolSetup = null)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var safeObserver = new SafeAgentCallObserver(observer);
        var measurement = new DummyCallMeasurement(safeObserver);
        var distributor = new KnowledgeDistributor(knowledgeStore, safeObserver);
        // ダミーはセッション保存ファイルを持たないため、アーカイブ時の
        // ファイル削除コールバックは不要（インスタンスを外すだけ）
        var frameworkRunners = new FrameworkRunnerRegistry<
            DummyPlannerRunner, DummyPlannerSession,
            DummyWorkerRunner, DummyWorkerSession>(
            framework =>
            {
                var session = new DummyPlannerSession(framework);
                return (DummyPlannerTurnPipelineFactory.Create(distributor, measurement, framework, session), session);
            },
            framework =>
            {
                var session = new DummyWorkerSession(framework);
                var runner = DummyWorkerTurnPipelineFactory.Create(
                    settings ?? new AgentSettings(), framework, safeObserver, measurement,
                    distributor, toolSetup, session);
                return (runner, session);
            });
        var verifier = new DummyVerifierRunner(distributor, measurement);
        var curator = new DummyCuratorRunner(knowledgeStore, distributor, measurement);
        return new RunnerSet(
            frameworkRunners, verifier, curator,
            actions => DummyFrontDeskTurnPipelineFactory.Create(
                knowledgeStore, safeObserver, distributor, measurement, new ConversationSessions(), actions));
    }
}
