using System.Text.Json;
using System.Text.Json.Nodes;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Tools;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>窓口（会話と報告配達文生成）の MAF 実装。</summary>
internal sealed class FrontDeskRunner : IFrontDeskRunner
{
    private readonly MafAgentRuntime _runtime;

    internal FrontDeskRunner(MafAgentRuntime runtime) => _runtime = runtime;

    // 窓口の継続セッション（Phase C、会話層の分離は Issue #33）。
    // セッションは入口・相手（会話キー）ごとに分けて文脈を混ぜない。
    // 人格（persona.md、無ければ既定）と共有ナレッジは入口によらず共通で、
    // 使えるツールだけ入口設定で絞る。保存ファイルも会話ごとに分け、
    // 画面チャット分は従来の front-session.json を引き継ぐ。
    // チャットはサイクル実行中にも呼ばれるため、プランナーとは別のセマフォで直列化する。
    private readonly SemaphoreSlim _frontLock = new(1, 1);
    private readonly Dictionary<string, (AIAgent Agent, AgentSession Session)> _frontSessions = new();

    /// <summary>
    /// 窓口セッション保存形式の版。指示文やプロンプト構成を大きく変えたら
    /// 上げ、古い履歴（状況報告モードに寄った文脈等）を引き継がないようにする。
    /// </summary>
    // 版3: 状態スナップショットの常時差し込みを廃止（Issue #43 追加修正）。
    // 版2までの履歴にはスナップショット全文が積み上がっており、そのまま
    // 引き継ぐと状況説明モードが残るため、新規セッションで始める
    private const int FrontSessionVersion = 3;

    /// <summary>
    /// 窓口の関数ツールの作用先（枠組みへのブリッジ）。アプリ側がエンジン生成後に
    /// 設定する。設定されている場合だけ窓口セッションへツール一式を渡す。
    /// 未設定の場合は会話のみ（作用系ツールなし）で動作する。
    /// </summary>
    public IFrontDeskActions? FrontDeskActions { get; set; }

    // ===== 窓口の継続セッション（Phase C / Issue #13） =====

    /// <summary>
    /// 窓口用エージェントを作る。store=false 構成＋CompactionProvider（要約圧縮）付き。
    /// 状態に作用する操作は、FrontDeskActions が設定されている場合に限り、
    /// 枠組みへの関数ツール（get_status／add_goal／list_goals／switch_goal／
    /// archive_goal／inject_directive／cancel_current_activity／pause_framework／
    /// resume_framework／respond_attention）として渡す。
    /// 作用はすべてブリッジ経由でエンジン／状態ストアを通る。
    /// 人格は persona.md（無ければ既定）、作法は FrontRules が定義する。
    /// </summary>
    private AIAgent CreateFrontAgent(
        ConversationChannelConfig channel, bool includeTools = true)
    {
        var chatClient = _runtime.CreateStoreDisabledChatClient();
        var options = new ChatClientAgentOptions
        {
            Name = "FrontDesk",
            ChatOptions = new ChatOptions
            {
                Instructions = FrontDeskPrompts.ComposeInstructions(_runtime.Settings.ResolvedFrontPersona.Text),
                // 入口ごとに使えるツールを絞る（Issue #33 の安全面）
                // 配達文生成（Issue #38）ではツールを持たせない。報告を書く
                // ターンで状態への作用が起きないようにするため
                Tools = !includeTools
                    ? new List<AITool>()
                    : (FrontDeskActions is null
                            ? new List<AITool>()
                            : FrontDeskToolBuilder.Build(
                                FrontDeskActions, _runtime.RaiseFrontDeskToolCalled, channel))
                        .Concat(KnowledgeToolBuilder.Build(
                                _runtime.Knowledge, KnowledgeRole.Front,
                                onToolCalled: _runtime.RaiseFrontDeskToolCalled,
                                // 本文は毎ターン配布せず目次だけ渡すため、
                                // 必要な分類は knowledge_read で引けるようにする
                                includeRead: true)
                            .Where(t => t is AIFunction function
                                        && channel.IsToolAllowed(function.Name)))
                        .ToList(),
                RawRepresentationFactory = MafAgentRuntime.CreateReasoningFactory(
                    _runtime.Settings.ResolvedReasoningEffortFront),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
            AIContextProviders = new AIContextProvider[]
            {
                _runtime.CreateCompactionProvider(chatClient, FrontDeskPrompts.FrontSummarizationPrompt),
            },
        };
        return chatClient.AsAIAgent(options);
    }

    /// <summary>
    /// 窓口セッションを用意する。窓口は枠組み横断で1つのため、ゴールには紐づけず、
    /// メモリ上にあればそれを使い、無ければ保存ファイルから復元する。
    /// 枠組みを切り替えても会話は消えない。
    /// </summary>
    private async Task<(AIAgent Agent, AgentSession Session)> EnsureFrontSessionAsync(
        ConversationContext conversation, CancellationToken cancellationToken)
    {
        if (_frontSessions.TryGetValue(conversation.ConversationKey, out var existing))
        {
            return existing;
        }
        var agent = CreateFrontAgent(conversation.Channel);
        var session = await TryRestoreFrontSessionAsync(
                          agent, conversation.ConversationKey, cancellationToken)
                      ?? await agent.CreateSessionAsync(cancellationToken);
        var entry = (agent, session);
        _frontSessions[conversation.ConversationKey] = entry;
        return entry;
    }

    /// <summary>
    /// 保存ファイルから窓口セッションを復元する。ファイルが無い、紐づけが違う、
    /// 壊れている場合は null を返し、呼び出し側が新規セッションで続行する（落とさない）。
    /// 会話の正本は状態ストアの会話履歴にあるため、復元できなくても業務は継続できる。
    /// </summary>
    private async Task<AgentSession?> TryRestoreFrontSessionAsync(
        AIAgent agent, string conversationKey, CancellationToken cancellationToken)
    {
        var path = _runtime.Settings.FrontSessionFilePathFor(conversationKey);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var text = await File.ReadAllTextAsync(path, cancellationToken);
            var wrapper = JsonNode.Parse(text) as JsonObject;
            // セッション形式の版が違う場合は引き継がない。配達ターン等で
            // 状況報告モードに寄った履歴を切り離すため（Issue #43）。
            // 会話履歴の表示は状態ストア側に残る
            if (wrapper?["version"]?.GetValue<int>() != FrontSessionVersion)
            {
                return null;
            }
            if (wrapper?["session"] is not JsonNode sessionNode)
            {
                return null;
            }
            var sessionJson = JsonDocument.Parse(sessionNode.ToJsonString()).RootElement;
            return await agent.DeserializeSessionAsync(
                sessionJson, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.RaiseDiagnosticLog(
                $"窓口セッションを復元できなかったため、新規セッションで続行します: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 窓口セッションをシリアライズしてファイルへ保存する（ゴールへの紐づけ付き）。
    /// 保存に失敗しても処理は止めず、診断として通知する（文脈はプロセス内では継続する）。
    /// </summary>
    private async Task SaveFrontSessionAsync(
        string conversationKey, CancellationToken cancellationToken)
    {
        if (!_frontSessions.TryGetValue(conversationKey, out var entry))
        {
            return;
        }
        try
        {
            var sessionJson = await entry.Agent.SerializeSessionAsync(
                entry.Session, null, cancellationToken);
            var wrapper = new JsonObject
            {
                ["version"] = FrontSessionVersion,
                ["savedAt"] = DateTimeOffset.Now.ToString("o"),
                ["session"] = JsonFormatting.ToFreshNode(sessionJson),
            };
            var path = _runtime.Settings.FrontSessionFilePathFor(conversationKey);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllTextAsync(
                path,
                wrapper.ToJsonString(JsonFormatting.ReadableOptions), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _runtime.RaiseDiagnosticLog(
                $"窓口セッションの保存に失敗しました（文脈はこのプロセス内でのみ継続します）: {ex.Message}");
        }
    }

    /// <summary>
    /// 継続セッションを無効化する。保存ファイルは最後に成功した状態のまま残るため、
    /// 次回はそこから復元して再開できる。
    /// </summary>
    private void InvalidateFrontSession(string conversationKey)
    {
        _runtime.ForgetKnowledgeDistribution($"front:{conversationKey}");
        _frontSessions.Remove(conversationKey);
    }

    /// <summary>
    /// 窓口の継続セッションで1ターン実行し、応答テキストとトークン使用量を返す。
    /// 実行後はセッションを保存する。セッションログの種別は front-chat とする。
    /// </summary>
    private async Task<(string Text, TokenUsage Usage)> RunFrontAsync(
        string prompt, ConversationContext conversation,
        CancellationToken cancellationToken,
        AIAgent? agentOverride = null, string logKind = "front-chat",
        bool ephemeralSession = false)
    {
        await _frontLock.WaitAsync(cancellationToken);
        try
        {
            // 配達文生成（Issue #38）は使い捨てセッションで回す。報告文を書く
            // 往復を通常会話のセッション履歴に残すと、窓口が状況報告モードに
            // 寄って依頼に応答しなくなるため（Issue #43）。依頼時の会話文脈は
            // プロンプト内の直近履歴で渡し、配達文自体は状態側の会話履歴へ
            // 追加されるため、報告済みであることはそちらで担保される
            var (sessionAgent, session) = ephemeralSession
                ? (agentOverride!, await agentOverride!.CreateSessionAsync(cancellationToken))
                : await EnsureFrontSessionAsync(conversation, cancellationToken);
            var agent = agentOverride ?? sessionAgent;
            using var log = SessionLog.Begin(
                _runtime.Settings.LogDirectory, logKind, "FrontDesk",
                _runtime.Settings.ResolvedModelName);
            log.CompactionMarker = FrontDeskPrompts.FrontCompactionMarker;
            MafAgentRuntime.DeclarePromptChars(prompt);
            AgentResponse response;
            try
            {
                response = await agent.RunAsync(
                    prompt, session, cancellationToken: cancellationToken);
            }
            finally
            {
                _runtime.EmitTimings(log);
            }
            // 圧縮の要約呼び出しも含めたスコープ合計で確定する
            var usage = MafAgentRuntime.ResolveUsage(response.Usage, log, includeScopeTotal: true);
            _runtime.RaiseApiCallCompleted(usage);
            if (log.CompactionDetected && !ephemeralSession)
            {
                _runtime.ForgetKnowledgeDistribution($"front:{conversation.ConversationKey}");
                _runtime.RaiseCompactionDetected(CompactionRole.FrontDesk, log);
            }
            if (!ephemeralSession)
            {
                await SaveFrontSessionAsync(conversation.ConversationKey, cancellationToken);
            }
            return (AgentResponseText.ExtractFinalText(response), usage);
        }
        finally
        {
            _frontLock.Release();
        }
    }

    /// <summary>
    /// 窓口エージェントと1ターン会話する。渡すのは上司役の発話と、状態の
    /// 1行メモと共有ナレッジ目次だけ（Issue #43）。状態スナップショット全文を
    /// 毎ターン差し込むと、窓口が依頼への応答ではなく状況説明を返してしまう
    /// ため、状態は get_status ツールで必要なときだけ引く形にした。
    /// 状態への作用は窓口セッションの関数ツール経由で行われるため、
    /// ここで返すのは返答文だけになる。
    /// 継続セッションが使えない場合は単発セッションへフォールバックして止めない。
    /// </summary>
    public async Task<FrontDeskReply> ChatWithFrontDeskAsync(
        AgentState state, string userMessage, CyclePhase currentPhase,
        EngineRunState runState, string? loopError,
        ConversationContext conversation,
        CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin("窓口", "窓口チャット");
        // 窓口は指示役兼任のため目次を配るが、本文は配布せず knowledge_read で
        // 引く形にする（継続セッションでは変更が無ければ短い注記になる）
        string BuildPrompt(string knowledgeSection)
        {
            var note = FrontStatusSnapshot.BuildOneLineNote(state, runState, loopError);
            TimingScope.AddPart("状態1行メモ", note.Length);
            // 発話そのものをプロンプトの主題とし、参考情報は末尾の1行と目次だけ
            return string.IsNullOrWhiteSpace(knowledgeSection)
                ? $"{userMessage}\n\n{note}"
                : $"{userMessage}\n\n{note}\n{knowledgeSection}";
        }
        var prompt = BuildPrompt(_runtime.KnowledgeSectionFor(
            KnowledgeRole.Front, $"front:{conversation.ConversationKey}",
            includeIndex: true, indexOnly: true));
        try
        {
            var (text, usage) = await RunFrontAsync(
                prompt, conversation, cancellationToken);
            return ParseFrontReply(text, usage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            InvalidateFrontSession(conversation.ConversationKey);
            _runtime.RaiseDiagnosticLog(
                $"窓口の継続セッションでエラーのため、この回は単発セッションで応答します: " +
                $"{ex.GetType().Name}: {ex.Message}");
            try
            {
                var (text, usage) = await _runtime.RunOnceAsync(
                    "front-chat", "FrontDesk", FrontDeskPrompts.ComposeInstructions(_runtime.Settings.ResolvedFrontPersona.Text),
                    BuildPrompt(_runtime.KnowledgeSectionFor(
                        KnowledgeRole.Front, MafAgentRuntime.OneShotKnowledgeKey(),
                        includeIndex: true, indexOnly: true)),
                    cancellationToken, _runtime.Settings.ResolvedReasoningEffortFront);
                return ParseFrontReply(text, usage);
            }
            catch (Exception fallbackEx) when (fallbackEx is not OperationCanceledException)
            {
                // 汎用メッセージだけでは切り分けられないため、プロバイダ・モデル・
                // 例外の種類と発生箇所（内側例外のスタック先頭数フレーム）を
                // 付けた例外に包んで返す。FormatException のように発生箇所が
                // メッセージに現れない例外でも一発で特定できるようにする
                var innermost = fallbackEx;
                while (innermost.InnerException is { } inner)
                {
                    innermost = inner;
                }
                var frames = (innermost.StackTrace ?? fallbackEx.StackTrace ?? string.Empty)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => line.Trim())
                    .Take(8);
                throw new InvalidOperationException(
                    $"窓口応答の取得に失敗しました" +
                    $"（{_runtime.Settings.ResolvedModelProvider} / {_runtime.Settings.ResolvedModelName}）: " +
                    $"{fallbackEx.GetType().Name}: {fallbackEx.Message}" +
                    $" [最内: {innermost.GetType().Name}: {innermost.Message}]" +
                    $" [{string.Join(" <- ", frames)}]",
                    fallbackEx);
            }
        }
    }

    /// <summary>
    /// 報告配達文を窓口に書かせる（Issue #38）。ツール無しの使い捨て
    /// セッションで1ターン回し（通常会話の履歴を汚さない。Issue #43）、
    /// 申し送り等の材料と依頼時の会話文脈から、
    /// 会話の続きとして自然な報告文を作る。失敗したら null を返し、
    /// 会話層が決定的な組み立て文へフォールバックする。
    /// </summary>
    public async Task<FrontDeskReply?> ComposeFrontReportAsync(
        FrontReportRequest request, CancellationToken cancellationToken)
    {
        using var timingScope = TimingScope.Begin("窓口", "報告配達文生成");
        var kindNote = request.Kind switch
        {
            ReportDeliveryKind.Completed =>
                "依頼されていた作業が完了しました。結果を伝えてください。",
            ReportDeliveryKind.AttentionRequired =>
                "確認をお願いしたい事項があります。何を確認してほしいかと、" +
                "応答の選択肢（承認／方向修正／やり直し／ゴール更新）を" +
                "自然に伝えてください。",
            _ =>
                "エラーで停止しました。理由と、再開を指示すれば再起動することを" +
                "伝えてください。",
        };
        var historySection = request.RecentHistoryLines.Count == 0
            ? "（直近の会話なし）"
            : string.Join("\n", request.RecentHistoryLines);
        var prompt = $"""
            【報告配達】
            あなたが受け付けた依頼の作業について、相手へ報告する文面を書いてください。
            {kindNote}
            これは新しい発話への返答ではなく、会話の続きとしてこちらから伝える
            報告です。事務的な報告書の体裁（枠組み名・サイクル番号・状態ラベルの
            羅列）にせず、依頼を受けたときの会話の流れに合う自然な文面に
            してください。内部の手続きや仕組みの言葉（枠組み、版上げ、登録、
            切り替え、v番号、ツール名など）は材料にあっても、相手が仕組みを
            聞いていない限り出さず、できたこと・確認してほしいこと・止まった
            理由など、相手にとっての結果に言い換えてください。同じ内容を
            繰り返さないでください。材料に無いことは推測で足さないでください。
            成果物のファイルパスは、材料に実際に作られたファイルとして
            ある場合だけそのまま含めてください。ファイルを作っていないのに
            記録先を案内しないでください。
            ツールは呼ばず、報告文だけを返してください。

            【直近の会話】
            {historySection}

            【報告の材料】
            {(string.IsNullOrWhiteSpace(request.FrameworkTitle) ? string.Empty : $"依頼: 『{request.FrameworkTitle}』\n")}{request.MaterialText}
            """;
        try
        {
            var agent = CreateFrontAgent(request.Conversation.Channel, includeTools: false);
            var (text, usage) = await RunFrontAsync(
                prompt, request.Conversation, cancellationToken,
                agentOverride: agent, logKind: "front-report",
                ephemeralSession: true);
            var reply = ParseFrontReply(text, usage);
            return string.IsNullOrWhiteSpace(reply.Text) ? null : reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 使い捨てセッションのため、通常会話のセッションは無効化しない
            _runtime.RaiseDiagnosticLog(
                $"配達文の生成に失敗したため、決定的な報告文へフォールバックします: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 窓口の応答を返答文として整える。作用系はツール呼び出しで処理されるため、
    /// ここではテキストをそのまま使う。旧形式の JSON（reply フィールド持ち）が
    /// 返ってきた場合だけ、その reply を取り出して互換を保つ。
    /// </summary>
    private static FrontDeskReply ParseFrontReply(string text, TokenUsage usage)
    {
        var trimmed = (text ?? string.Empty).Trim();
        var dto = MafJson.Parse<FrontReplyDto>(trimmed);
        if (dto is not null && !string.IsNullOrWhiteSpace(dto.Reply))
        {
            return new FrontDeskReply(dto.Reply.Trim(), usage);
        }
        return new FrontDeskReply(trimmed, usage);
    }

    /// <summary>窓口の応答（返答文＋確認応答の解釈＋上司指示の要約）。</summary>
    private sealed class FrontReplyDto
    {
        public string Reply { get; set; } = string.Empty;
        public string? ResponseAction { get; set; }
        public string? ResponseNote { get; set; }
        public string? Instruction { get; set; }
    }
}
