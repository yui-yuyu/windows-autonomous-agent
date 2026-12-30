using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.FrontDesk;
using Agent.Core.Engine.Runners.Maf.Sessions;
using Agent.Core.Engine.Runners.Prompts;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Microsoft.Agents.AI;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// 窓口（会話と報告配達文生成）の MAF 実装。継続セッションの管理
/// （会話ごとの保存・復元・無効化、エージェント生成）は所有者である
/// 組み立て側（MafAgentRunner）が作った FrontDeskSessions が担い、
/// ここへ注入される（Issue #53 続き）。Runner は実行のたびに
/// セッション集まりのリースを借りて「用意して」と頼み、プロンプト
/// 組み立て・応答解釈だけを行う。
/// </summary>
internal sealed class FrontDeskRunner : IFrontDeskRunner
{
    private readonly MafAgentRuntime _runtime;
    private readonly FrontDeskSessions _sessions;

    internal FrontDeskRunner(MafAgentRuntime runtime, FrontDeskSessions sessions)
    {
        _runtime = runtime;
        _sessions = sessions;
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
        using var lease = await _sessions.AcquireAsync(cancellationToken);
        // 配達文生成（Issue #38）は使い捨てセッションで回す。報告文を書く
        // 往復を通常会話のセッション履歴に残すと、窓口が状況報告モードに
        // 寄って依頼に応答しなくなるため（Issue #43）。依頼時の会話文脈は
        // プロンプト内の直近履歴で渡し、配達文自体は状態側の会話履歴へ
        // 追加されるため、報告済みであることはそちらで担保される
        var (sessionAgent, session) = ephemeralSession
            ? (agentOverride!, await agentOverride!.CreateSessionAsync(cancellationToken))
            : await lease.EnsureAsync(conversation, cancellationToken);
        var agent = agentOverride ?? sessionAgent;
        var run = await _runtime.Executor.RunObservedAsync(
            agent, session, prompt, logKind, "FrontDesk",
            FrontDeskPrompts.FrontCompactionMarker,
            // 使い捨てセッションでは圧縮検出を通知しない（従来どおり）
            ephemeralSession ? null : CompactionRole.FrontDesk,
            includeScopeTotal: true, cancellationToken,
            onCompactionDetected: _ => _runtime.ForgetKnowledgeDistribution(
                $"front:{conversation.ConversationKey}"));
        if (!ephemeralSession)
        {
            await lease.SaveAsync(conversation.ConversationKey, cancellationToken);
        }
        return (AgentResponseText.ExtractFinalText(run.Response), run.Usage);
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
            _sessions.Invalidate(conversation.ConversationKey);
            _runtime.Observer.OnDiagnosticLog(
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
            var agent = _sessions.CreateAgent(request.Conversation.Channel, includeTools: false);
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
            _runtime.Observer.OnDiagnosticLog(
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
