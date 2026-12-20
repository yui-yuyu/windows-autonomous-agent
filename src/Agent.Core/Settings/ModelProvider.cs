namespace Agent.Core.Settings;

/// <summary>
/// モデル接続先のプロバイダ（Issue #46）。
/// Azure OpenAI はデプロイ名を URL パスに入れる Azure 専用クライアント、
/// Meta Model API は OpenAI 互換エンドポイントへモデル名を本文で送る標準クライアントを使う。
/// どちらも Responses API＋store=false 構成で、役割ごとの reasoning effort は共通に効く。
/// </summary>
public enum ModelProvider
{
    /// <summary>Azure OpenAI（既定。従来動作）。</summary>
    AzureOpenAi,

    /// <summary>Meta Model API（https://api.meta.ai/v1、モデル名は META_MODEL_API_MODEL で明示指定が必須）。</summary>
    MetaModelApi,
}
