using System.ClientModel;
using System.ClientModel.Primitives;
using Agent.Core.Engine.Cycle;
using Agent.Core.Engine.Transport;
using Agent.Core.Knowledge;
using Agent.Core.Models;
using Agent.Core.Settings;
using Agent.Core.Tools;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace Agent.Core.Engine.Runners.Maf;

/// <summary>
/// MAF 実装の共有基盤（Issue #53）。プロバイダのクライアント生成、
/// store=false 構成のエージェント生成、単発実行、共有ナレッジの配布、
/// イベント発火を担い、役割別ランナー（プランナー／ワーカー／窓口／
/// 検証者／整理役）が共通で使う。役割ごとのセッションと指示文は
/// 各ランナー側に置く。
/// </summary>
internal sealed class MafAgentRuntime
{
    internal AgentSettings Settings { get; }
    private readonly PipelineTransport? _transport;
    internal ToolSetup? ToolSetup { get; }
    internal KnowledgeStore Knowledge { get; }

    // 継続セッションへ配布済みの共有ナレッジの指紋（セッションキーごと）。
    // 内容が変わったときだけ全文を配り、変更が無ければ短い注記にするための変更検知。
    // 窓口チャットはサイクルと並行しうるため、ロックで守る。
    private readonly Dictionary<string, string> _knowledgeHashes = new();
    private readonly object _knowledgeHashLock = new();
    private readonly Lazy<OpenAIClient> _client;

    /// <summary>
    /// プランナーの継続セッションに関する診断通知（復元失敗、フォールバック等）。
    /// サイクルを止めない代わりに、ここで利用側へ分かるようにする。
    /// </summary>
    public event Action<string>? DiagnosticLog;

    /// <summary>Execute 中にツール呼び出しが記録されるたびに発火する（ライブ更新用）。</summary>
    public event Action<AttemptStep>? StepRecorded;

    /// <summary>API 呼び出しが1回終わるたびに、その呼び出しの使用量で発火する（ライブ更新用）。</summary>
    public event Action<TokenUsage>? ApiCallCompleted;

    /// <summary>API 呼び出し1回分の計測が確定するたびに発火する（Issue #42）。</summary>
    public event Action<ApiCallTiming>? ApiCallMeasured;

    /// <summary>継続セッションの呼び出し中に文脈圧縮が発動したときに発火する（圧縮の可視化用）。</summary>
    public event Action<CompactionDetectedInfo>? CompactionDetected;

    /// <summary>役割へ共有ナレッジが配布されたときに発火する（可視化用）。</summary>
    public event Action<KnowledgeDistributionInfo>? KnowledgeDistributed;

    /// <summary>窓口が枠組みツール／ナレッジツールを呼び出したときに発火する（窓口チャットのライブ更新用）。</summary>
    public event Action<FrontDeskToolCallInfo>? FrontDeskToolCalled;

    /// <summary>診断通知を安全に発火する（購読側の例外で本体を止めない）。</summary>
    internal void RaiseDiagnosticLog(string message)
    {
        try
        {
            DiagnosticLog?.Invoke(message);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>窓口ツール呼び出しの通知（ツールホストからのコールバック。例外は飲み込む）。</summary>
    internal void RaiseFrontDeskToolCalled(string toolName)
    {
        try
        {
            FrontDeskToolCalled?.Invoke(new FrontDeskToolCallInfo(toolName));
        }
        catch
        {
            // 通知の失敗でツール呼び出しを止めない
        }
    }

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    internal void RaiseCompactionDetected(CompactionRole role, SessionLog log)
    {
        try
        {
            CompactionDetected?.Invoke(new CompactionDetectedInfo(
                role,
                log.CompactionSummaryUsage?.InputTokens,
                log.PostCompactionInputTokens));
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    internal void RaiseStepRecorded(AttemptStep step)
    {
        try
        {
            StepRecorded?.Invoke(step);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    internal void RaiseApiCallCompleted(TokenUsage usage)
    {
        try
        {
            ApiCallCompleted?.Invoke(usage);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>
    /// セッションログに溜まった計測記録を、イベント通知と計測ログ
    /// （logs/timing-*.jsonl）へ流す（Issue #42）。失敗しても本体は止めない。
    /// </summary>
    internal void EmitTimings(SessionLog log)
    {
        try
        {
            var timings = log.Timings;
            if (timings.Count == 0)
            {
                return;
            }
            TimingLog.AppendAll(Settings.LogDirectory, timings);
            foreach (var timing in timings)
            {
                try
                {
                    ApiCallMeasured?.Invoke(timing);
                }
                catch
                {
                    // 通知の失敗で実行を止めない
                }
            }
        }
        catch
        {
            // 計測の失敗で実行を止めない
        }
    }

    /// <summary>今回ターンのプロンプト文字数を計測スコープへ申告する。</summary>
    internal static void DeclarePromptChars(string prompt)
    {
        if (TimingScope.Current is { } scope)
        {
            scope.PromptChars = prompt.Length;
        }
    }

    /// <summary>購読側の例外で本体の処理を止めないための安全な発火。</summary>
    internal void RaiseKnowledgeDistributed(KnowledgeDistributionInfo info)
    {
        try
        {
            KnowledgeDistributed?.Invoke(info);
        }
        catch
        {
            // 通知の失敗で実行を止めない
        }
    }

    /// <summary>
    /// 役割へ渡す共有ナレッジの節を組み立てる。タグの合う分類だけを含め
    /// （検証者は環境系のみ。更新履歴は決して含めない）、配布を通知する。
    /// 継続セッション（sessionKey が安定している呼び出し）では、前回配布から
    /// 内容が変わっていなければ全文の代わりに短い注記だけを渡す
    /// （同じナレッジを毎ターン履歴へ積んで文脈とトークンを圧迫しないため）。
    /// 単発セッションでは sessionKey に一意な値を渡し、常に全文を配る。
    /// ナレッジの読み込みに失敗しても本体の処理は止めず、配布なしで続行する。
    /// </summary>
    internal string KnowledgeSectionFor(
        KnowledgeRole role, string sessionKey, bool includeIndex = false,
        bool indexOnly = false)
    {
        KnowledgeDistribution distribution;
        try
        {
            distribution = Knowledge.BuildDistribution(role, includeIndex, indexOnly);
        }
        catch (Exception ex)
        {
            RaiseDiagnosticLog($"共有ナレッジの読み込みに失敗したため、配布なしで続行します: {ex.Message}");
            return string.Empty;
        }
        if (distribution.CategoryTitles.Count == 0 && !includeIndex)
        {
            return string.Empty;
        }
        bool unchanged;
        lock (_knowledgeHashLock)
        {
            unchanged = _knowledgeHashes.TryGetValue(sessionKey, out var previous)
                        && previous == distribution.ContentHash;
            _knowledgeHashes[sessionKey] = distribution.ContentHash;
        }
        RaiseKnowledgeDistributed(new KnowledgeDistributionInfo(
            role, distribution.CategoryTitles, unchanged, DateTimeOffset.Now));
        if (!unchanged)
        {
            TimingScope.AddPart("共有ナレッジ", distribution.Section.Length);
            return distribution.Section;
        }
        var titles = distribution.CategoryTitles.Count == 0
            ? "（本文のある分類なし）"
            : string.Join("、", distribution.CategoryTitles);
        var unchangedNote = $"【共有ナレッジ】前回配布から変更なし（分類: {titles}）。" +
                            "文脈内の前回配布分を参照してください。";
        TimingScope.AddPart("共有ナレッジ", unchangedNote.Length);
        return unchangedNote;
    }

    /// <summary>単発セッション用の配布キー（毎回一意＝常に全文を配る）。</summary>
    internal static string OneShotKnowledgeKey() => "oneshot:" + Guid.NewGuid().ToString("N");

    /// <summary>プロンプト本文へ共有ナレッジの節を添える（節が空なら本文のまま）。</summary>
    internal static string WithKnowledge(string body, string knowledgeSection) =>
        string.IsNullOrWhiteSpace(knowledgeSection)
            ? body
            : body + "\n\n" + knowledgeSection;

    /// <summary>
    /// 配布済み指紋を破棄し、次回は全文を配り直す。セッションの無効化や
    /// 文脈圧縮（要約でナレッジ本文が失われうる）の後に呼ぶ。
    /// </summary>
    internal void ForgetKnowledgeDistribution(string sessionKeyPrefix)
    {
        lock (_knowledgeHashLock)
        {
            foreach (var key in _knowledgeHashes.Keys
                         .Where(k => k.StartsWith(sessionKeyPrefix, StringComparison.Ordinal))
                         .ToList())
            {
                _knowledgeHashes.Remove(key);
            }
        }
    }

    internal MafAgentRuntime(
        AgentSettings settings, PipelineTransport? transport = null, ToolSetup? toolSetup = null,
        KnowledgeStore? knowledgeStore = null)
    {
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _transport = transport;
        ToolSetup = toolSetup;
        Knowledge = knowledgeStore ?? new KnowledgeStore(Settings.ResolvedKnowledgeRoot);
        _client = new Lazy<OpenAIClient>(CreateClient);
    }

    /// <summary>
    /// 選択中プロバイダのクライアントを作る（Issue #46）。
    /// Azure は従来どおり AzureOpenAIClient（デプロイ名が URL パスに入る）。
    /// Meta Model API は OpenAI 互換のため標準 OpenAIClient を
    /// https://api.meta.ai/v1 へ向け、モデル名はリクエスト本文で送る
    /// （AsIChatClientWithStoredOutputDisabled へ渡すモデル名がそのまま本文に入る）。
    /// どちらも OpenAIClient として扱えるので、Responses＋store=false の
    /// 後段（CreateStoreDisabledChatClient）と reasoning effort 適用は共通。
    /// </summary>
    private OpenAIClient CreateClient()
    {
        // 設定不備（Meta 選択時のキー欠落等）は、暗号めいた接続エラーではなく
        // 何を設定すればよいか分かる例外で知らせる
        if (Settings.ModelConfigurationError is { } configurationError)
        {
            throw new InvalidOperationException(configurationError);
        }
        return Settings.ResolvedModelProvider switch
        {
            ModelProvider.MetaModelApi => CreateMetaClient(),
            _ => CreateAzureClient(),
        };
    }

    private AzureOpenAIClient CreateAzureClient()
    {
        var endpoint = new Uri(Settings.ResolvedAzureEndpoint);
        var options = new AzureOpenAIClientOptions();
        // 追加ヘッダ／クエリ（api-version 含む）をリクエスト直前に付与する。
        // BeforeTransport なので Responses サブクライアントにも同じパイプラインが効く。
        options.AddPolicy(
            new RequestSettingsPolicy(
                Settings.ResolvedAzureHeaders, Settings.ResolvedAzureQueryParameters),
            PipelinePosition.BeforeTransport);
        // セッションログ記録は設定付与の後ろに差し込み、最終形のリクエストを残す。
        options.AddPolicy(new SessionLogPolicy(), PipelinePosition.BeforeTransport);
        if (_transport is not null)
        {
            // テスト／検証用にトランスポートを差し替えられるようにする（通常は null）
            options.Transport = _transport;
        }
        var apiKey = Settings.ResolvedAzureApiKey;
        return string.IsNullOrWhiteSpace(apiKey)
            ? new AzureOpenAIClient(endpoint, new DefaultAzureCredential(), options)
            : new AzureOpenAIClient(endpoint, new ApiKeyCredential(apiKey), options);
    }

    private OpenAIClient CreateMetaClient()
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(Settings.ResolvedMetaEndpoint),
        };
        // セッションログ記録を差し込み、最終形のリクエストを残す（Azure 経路と同じ）。
        // Azure 用の追加ヘッダ／クエリ（api-version 等）は Meta へは付けない。
        options.AddPolicy(new SessionLogPolicy(), PipelinePosition.BeforeTransport);
        // Meta のレスポンス形式差（複合形式の reasoning id 等）を SDK が読む前に
        // 正規化する HTTP ハンドラを噛ませる。セッションログは正規化後の本文を
        // 記録する（生の形式差は MetaResponseNormalizingHandler の注記参照）。
        options.Transport = _transport ?? new HttpClientPipelineTransport(
            new HttpClient(new MetaResponseNormalizingHandler(new HttpClientHandler())));
        // キーの存在は CreateClient の ModelConfigurationError チェックで保証済み。
        // ApiKeyCredential が Authorization: Bearer を付与する。
        return new OpenAIClient(new ApiKeyCredential(Settings.ResolvedMetaApiKey!), options);
    }

    /// <summary>
    /// store=false（クライアント側履歴管理）構成のエージェントを作る。
    /// 履歴をサーバー側に任せないという Namiki の決定により、Propose / Execute /
    /// Verify の全セッションでこの生成方法に統一する（2026-12-10）。
    /// AsIChatClientWithStoredOutputDisabled がリクエストへ "store":false と
    /// reasoning の暗号化コンテンツ同梱を付け、履歴は InMemoryChatHistoryProvider が
    /// セッション内に保持して毎ターン再送する（previous_response_id は使わない）。
    /// 履歴がクライアント側に残るため、将来の文脈圧縮（CompactionProvider）の
    /// 適用対象にもなる。セッションの永続化は Phase A（Issue #11）で別途行う。
    /// </summary>
    internal AIAgent CreateAgent(
        string name, string instructions, IList<AITool>? tools, string reasoningEffort)
    {
        var options = new ChatClientAgentOptions
        {
            Name = name,
            ChatOptions = new ChatOptions
            {
                Instructions = instructions,
                Tools = tools,
                RawRepresentationFactory = CreateReasoningFactory(reasoningEffort),
            },
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
        };
        return CreateStoreDisabledChatClient().AsAIAgent(options);
    }

    /// <summary>
    /// 役割の推論 effort（reasoning effort）を Responses リクエストへ載せるための
    /// RawRepresentationFactory を作る。Microsoft.Extensions.AI の ReasoningEffort 列挙には
    /// minimal が無いため、ChatOptions.Reasoning では全段階を表現できない。代わりに
    /// OpenAI SDK の CreateResponseOptions を土台として渡し、ReasoningOptions だけを
    /// 設定する方式にする（入力・モデル・ツール・store=false はクライアント側が
    /// その土台へ上書き／合成するため、既存の構成と競合しないことをワイヤー実測で確認済み）。
    /// </summary>
    internal static Func<IChatClient, object?> CreateReasoningFactory(string canonicalEffort) =>
        _ => CreateResponseOptionsWithReasoning(canonicalEffort);

    // CreateResponseOptions / ResponseReasoningOptions / ResponseReasoningEffortLevel は
    // OpenAI SDK 2.15 では実験的 API（OPENAI001）。署名にも現れるため、ヘルパー2つを
    // まとめて局所抑止の範囲に入れる。
#pragma warning disable OPENAI001
    /// <summary>正規化済み effort 文字列から CreateResponseOptions を作る。</summary>
    private static CreateResponseOptions CreateResponseOptionsWithReasoning(string canonicalEffort) =>
        new()
        {
            ReasoningOptions = new ResponseReasoningOptions
            {
                ReasoningEffortLevel = ToEffortLevel(canonicalEffort),
            },
        };

    /// <summary>正規化済み effort 文字列を OpenAI SDK の段階値へ対応付ける。未知の値は xhigh に倒す。</summary>
    private static ResponseReasoningEffortLevel ToEffortLevel(string canonicalEffort) =>
        canonicalEffort switch
        {
            "none" => ResponseReasoningEffortLevel.None,
            "minimal" => ResponseReasoningEffortLevel.Minimal,
            "low" => ResponseReasoningEffortLevel.Low,
            "medium" => ResponseReasoningEffortLevel.Medium,
            "high" => ResponseReasoningEffortLevel.High,
            _ => ResponseReasoningEffortLevel.ExtraHigh,
        };
#pragma warning restore OPENAI001

    /// <summary>store=false 構成の IChatClient を作る（CreateAgent のコメント参照）。</summary>
    internal IChatClient CreateStoreDisabledChatClient()
    {
        // GetResponsesClient（OPENAI001）と AsIChatClientWithStoredOutputDisabled
        // （MAAI001）はどちらも実験的 API。Azure.AI.OpenAI 2.1.0 に Responses 専用
        // クライアントは無く、store=false 化にはこの経路が公式パターンになる。
#pragma warning disable OPENAI001, MAAI001
        return _client.Value
            .GetResponsesClient()
            .AsIChatClientWithStoredOutputDisabled(
                Settings.ResolvedModelName,
                includeReasoningEncryptedContent: true);
#pragma warning restore OPENAI001, MAAI001
    }

    /// <summary>
    /// 役割ごとのエージェントを作り、新規セッションで1回だけ実行して
    /// 応答テキストとトークン使用量を返す。実行中はセッションログを開く。
    /// tools が指定された場合、そのセッションにだけそのツール群を渡す（Execute 専用）。
    /// </summary>
    internal async Task<(string Text, TokenUsage Usage)> RunOnceAsync(
        string sessionKind, string name, string instructions, string prompt,
        CancellationToken cancellationToken, string reasoningEffort, IList<AITool>? tools = null)
    {
        AIAgent agent = CreateAgent(name, instructions, tools, reasoningEffort);
        using var log = SessionLog.Begin(
            Settings.LogDirectory, sessionKind, name, Settings.ResolvedModelName);
        var session = await agent.CreateSessionAsync(cancellationToken);
        DeclarePromptChars(prompt);
        AgentResponse response;
        try
        {
            response = await agent.RunAsync(prompt, session, cancellationToken: cancellationToken);
        }
        finally
        {
            EmitTimings(log);
        }
        var usage = ResolveUsage(response.Usage, log);
        RaiseApiCallCompleted(usage);
        return (AgentResponseText.ExtractFinalText(response), usage);
    }

    /// <summary>
    /// 応答の UsageDetails とセッションログ（ボディ由来）の usage を突き合わせて確定する。
    /// UsageDetails が取れなければボディ由来の合計を使い、取れていても
    /// キャッシュ内訳の欠けた項目はボディ由来の値で補う（キャッシュライト対策）。
    ///
    /// includeScopeTotal（プランナー／窓口の継続セッション用）: 応答の UsageDetails は
    /// エージェント自身の呼び出し（ツール往復を含む）を合算して返るが、CompactionProvider が
    /// 裏側で別途に行う要約生成の呼び出しは含まれない（モック実測で確認済み）。一方、
    /// セッションログはトランスポート層でスコープ内の全応答を記録するため、その合計には
    /// 要約呼び出しも含まれる。そこで、usage を取得できた応答が複数ある場合は、
    /// ログ合計と項目ごとの max を取って確定する。加算にしないのは、キャッシュライトの
    /// ように FillCacheFrom 経由で既にログ由来の値が混ざっている項目があり、
    /// 足すと二重計上になるため。単発セッションは従来どおり（対象外）。
    /// </summary>
    internal static TokenUsage ResolveUsage(
        Microsoft.Extensions.AI.UsageDetails? details, SessionLog log, bool includeScopeTotal = false)
    {
        var usage = FromUsageDetails(details);
        if (usage is null)
        {
            return log.TotalUsage.Normalized();
        }
        usage = usage.FillCacheFrom(log.TotalUsage);
        if (includeScopeTotal && log.UsageResponseCount >= 2)
        {
            usage = usage.MaxWith(log.TotalUsage);
        }
        return usage.Normalized();
    }

    /// <summary>
    /// 文脈圧縮プロバイダを作る。要約戦略を主とし、トリガーはトークン数ベース
    /// （AgentSettings の ResolvedPlannerCompactionTriggerTokens / TargetTokens。
    /// プランナーと窓口で共用する）。要約生成にも同じ store=false クライアントを使う。
    /// 実験的 API のため MAAI001 を抑止する。
    /// </summary>
#pragma warning disable MAAI001
    internal CompactionProvider CreateCompactionProvider(
        IChatClient chatClient, string summarizationPrompt)
    {
        var triggerTokens = Math.Max(10, Settings.ResolvedPlannerCompactionTriggerTokens);
        var targetTokens = Math.Clamp(Settings.ResolvedPlannerCompactionTargetTokens, 5, triggerTokens - 1);
        var strategy = new SummarizationCompactionStrategy(
            chatClient,
            CompactionTriggers.TokensExceed(triggerTokens),
            minimumPreservedGroups: 10,
            summarizationPrompt: summarizationPrompt,
            target: CompactionTriggers.TokensBelow(targetTokens));
        return new CompactionProvider(strategy);
    }
#pragma warning restore MAAI001

    /// <summary>
    /// MAF の UsageDetails を TokenUsage に変換する。全て未設定なら null。
    /// キャッシュリードは CachedInputTokenCount（Responses の cached_tokens 由来）。
    /// キャッシュライトは専用プロパティが無いため AdditionalCounts の候補キーを探し、
    /// 無ければ 0 のままにして呼び出し側でボディ由来の値にフォールバックさせる。
    /// </summary>
    private static TokenUsage? FromUsageDetails(Microsoft.Extensions.AI.UsageDetails? usage)
    {
        if (usage is null)
        {
            return null;
        }
        long cacheWrite = 0;
        if (usage.AdditionalCounts is not null)
        {
            foreach (var key in new[]
                     {
                         "CacheWriteTokenCount", "CacheWriteTokens", "cache_write_tokens",
                         "CacheWriteInputTokenCount",
                     })
            {
                if (usage.AdditionalCounts.TryGetValue(key, out var value) && value > 0)
                {
                    cacheWrite = value;
                    break;
                }
            }
        }
        var result = new TokenUsage(
            usage.InputTokenCount ?? 0,
            usage.OutputTokenCount ?? 0,
            usage.TotalTokenCount ?? 0,
            usage.CachedInputTokenCount ?? 0,
            cacheWrite).Normalized();
        return result.InputTokens == 0 && result.OutputTokens == 0 && result.TotalTokens == 0
            ? null
            : result;
    }
}
