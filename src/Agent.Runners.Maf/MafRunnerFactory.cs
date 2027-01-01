using System.ClientModel.Primitives;
using Agent.Core.Engine.Runners;
using Agent.Core.Engine.Runners.Shared;
using Agent.Core.Knowledge;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Agent.Runners.Maf.Curator;
using Agent.Runners.Maf.FrontDesk;
using Agent.Runners.Maf.Planner;
using Agent.Runners.Maf.Shared;
using Agent.Runners.Maf.Verifier;
using Agent.Runners.Maf.Worker;

namespace Agent.Runners.Maf;

/// <summary>
/// Microsoft Agent Framework（MAF）用の組み立て専用 Factory（Issue #4）。
/// Azure OpenAI（既定）または Meta Model API（Issue #46）の Responses
/// クライアントをエージェント化して使う。履歴管理は store=false の
/// クライアント側方式に統一する。
///
/// 生成はこの Factory、保持は RunnerSet、実行は役割別 Runner が担う（Issue #53）。
/// - MafChatClientFactory / MafAgentFactory: クライアントとエージェントの生成
/// - MafOneShotRunner: 新規セッションでの単発実行
/// - KnowledgeDistributor: 共有ナレッジ配布
///   計測の段取りは AgentCallExecutor、途中経過の通知先は組み立て側から
///   注入される IAgentCallObserver（既定は RunnerEventHub）が担う
/// - PlannerRunner / WorkerRunner: 枠組みごとのインスタンス。
///   継続セッションの管理（PlannerSession / WorkerSession）は Runner では
///   なく組み立て側（レジストリ）が所有し、セッションと Runner の組を
///   生成して Runner へ注入する。アーカイブ時の破棄は
///   レジストリ経由でセッション側へ届く。中止・エラー時は履歴を保存
///   しないことで最後に保存できた状態が残る（無効化は無い）
/// - FrontDeskRunner: 窓口会話と報告配達文生成。会話ごとの継続セッションは
///   FrontDeskSessions が所有し、ここ（組み立て側）で作って注入する
/// - VerifierRunner: 方向確認（独立セッション、ツールなし）
/// - CuratorRunner: ナレッジ整理（手動トリガー）
/// 文面（指示文とターンプロンプト）は Runners 配下の各役割フォルダに
/// 置く（ワーカーは WorkerPrompts。Issue #53 続き）。
/// </summary>
public static class MafRunnerFactory
{
    public static RunnerSet Create(
        AgentSettings settings, IAgentCallObserver observer,
        PipelineTransport? transport = null, ToolSetup? toolSetup = null,
        KnowledgeStore? knowledgeStore = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(observer);
        var safeObserver = new SafeAgentCallObserver(observer);
        var knowledge = knowledgeStore ?? new KnowledgeStore(settings.ResolvedKnowledgeRoot);
        var executor = new AgentCallExecutor(settings, safeObserver);
        var distributor = new KnowledgeDistributor(knowledge, safeObserver);
        var chatClients = new MafChatClientFactory(settings, transport);
        var agents = new MafAgentFactory(settings, chatClients);
        var oneShot = new MafOneShotRunner(agents, executor);
        var frameworkRunners = new FrameworkRunnerRegistry<
            PlannerRunner, PlannerSession, WorkerRunner, WorkerSession>(
            framework =>
            {
                var session = new PlannerSession(settings, knowledge, safeObserver, agents, framework);
                return (PlannerTurnPipelineFactory.Create(settings, toolSetup, safeObserver, executor, distributor, oneShot, framework, session), session);
            },
            framework =>
            {
                var agentFactory = new WorkerAgentFactory(settings, toolSetup, knowledge, agents, framework);
                var session = new WorkerSession(settings, safeObserver, framework, agentFactory);
                var runner = WorkerTurnPipelineFactory.Create(
                    settings, framework, safeObserver, executor, distributor, agentFactory, session);
                return (runner, session);
            },
            // インスタンスが無い枠組みのアーカイブでは、ランナーを作らず
            // ワーカーセッションの保存ファイルだけを消す
            (frameworkId, _) =>
            {
                WorkerSessionFiles.Delete(
                    settings, frameworkId,
                    safeObserver.OnDiagnosticLog);
                return Task.CompletedTask;
            });
        var verifier = new VerifierRunner(settings, distributor, oneShot);
        var curator = new CuratorRunner(settings, knowledge, distributor, oneShot);
        return new RunnerSet(
            frameworkRunners, verifier, curator,
            actions => FrontDeskTurnPipelineFactory.Create(
                settings, safeObserver, executor, distributor,
                new FrontDeskSessions(settings, knowledge, safeObserver, agents, actions)));
    }
}
