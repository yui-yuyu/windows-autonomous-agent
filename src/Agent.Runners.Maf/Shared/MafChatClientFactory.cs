using System.ClientModel;
using System.ClientModel.Primitives;
using Agent.Core.Settings;
using Agent.Runners.Maf.Diagnostics;
using Agent.Runners.Maf.Transport;
using Azure.AI.OpenAI;
using Azure.Identity;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;

namespace Agent.Runners.Maf.Shared;

/// <summary>プロバイダの SDK クライアントを共有し、store=false のチャットクライアントを作る。</summary>
internal sealed class MafChatClientFactory
{
    private readonly AgentSettings _settings;
    private readonly PipelineTransport? _transport;
    private readonly Lazy<OpenAIClient> _client;

    internal MafChatClientFactory(AgentSettings settings, PipelineTransport? transport)
    {
        _settings = settings;
        _transport = transport;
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
        if (_settings.ModelConfigurationError is { } configurationError)
        {
            throw new InvalidOperationException(configurationError);
        }
        return _settings.ResolvedModelProvider switch
        {
            ModelProvider.MetaModelApi => CreateMetaClient(),
            _ => CreateAzureClient(),
        };
    }

    private AzureOpenAIClient CreateAzureClient()
    {
        var endpoint = new Uri(_settings.ResolvedAzureEndpoint);
        var options = new AzureOpenAIClientOptions();
        // 追加ヘッダ／クエリ（api-version 含む）をリクエスト直前に付与する。
        // BeforeTransport なので Responses サブクライアントにも同じパイプラインが効く。
        options.AddPolicy(
            new RequestSettingsPolicy(
                _settings.ResolvedAzureHeaders, _settings.ResolvedAzureQueryParameters),
            PipelinePosition.BeforeTransport);
        // セッションログ記録は設定付与の後ろに差し込み、最終形のリクエストを残す。
        options.AddPolicy(new SessionLogPolicy(), PipelinePosition.BeforeTransport);
        if (_transport is not null)
        {
            // テスト／検証用にトランスポートを差し替えられるようにする（通常は null）
            options.Transport = _transport;
        }
        var apiKey = _settings.ResolvedAzureApiKey;
        return string.IsNullOrWhiteSpace(apiKey)
            ? new AzureOpenAIClient(endpoint, new DefaultAzureCredential(), options)
            : new AzureOpenAIClient(endpoint, new ApiKeyCredential(apiKey), options);
    }

    private OpenAIClient CreateMetaClient()
    {
        var options = new OpenAIClientOptions
        {
            Endpoint = new Uri(_settings.ResolvedMetaEndpoint),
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
        return new OpenAIClient(new ApiKeyCredential(_settings.ResolvedMetaApiKey!), options);
    }

    /// <summary>store=false 構成の IChatClient を作る。</summary>
    internal IChatClient CreateStoreDisabledChatClient()
    {
        // GetResponsesClient（OPENAI001）と AsIChatClientWithStoredOutputDisabled
        // （MAAI001）はどちらも実験的 API。Azure.AI.OpenAI 2.1.0 に Responses 専用
        // クライアントは無く、store=false 化にはこの経路が公式パターンになる。
#pragma warning disable OPENAI001, MAAI001
        return _client.Value
            .GetResponsesClient()
            .AsIChatClientWithStoredOutputDisabled(
                _settings.ResolvedModelName,
                includeReasoningEncryptedContent: true);
#pragma warning restore OPENAI001, MAAI001
    }
}
