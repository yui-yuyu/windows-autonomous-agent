namespace Agent.Core.Settings;

/// <summary>
/// 設定画面に表示する「現在の設定」の組み立て（読み取り専用表示用）。
/// .env 由来の値は表示のみで、キー類は伏せ字にする
/// （設定済みかどうかだけ分かる形。値そのものは出さない）。
/// </summary>
public static class SettingsReport
{
    /// <summary>秘密の値を伏せ字にする。未設定ならその旨を返す。</summary>
    public static string MaskSecret(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "（未設定）" : "********（設定済み）";

    /// <summary>
    /// 設定表示の本文を組み立てる。
    /// toolLines はツール配置状態の行（検証結果等）で、画面側が渡す。
    /// </summary>
    public static string Build(
        AgentSettings settings,
        string runnerName,
        IReadOnlyList<string> toolLines)
    {
        var lines = new List<string>();

        lines.Add("■ モデル接続");
        string providerText;
        try
        {
            providerText = settings.ResolvedModelProvider switch
            {
                ModelProvider.MetaModelApi => "Meta Model API",
                _ => "Azure OpenAI",
            };
        }
        catch (InvalidOperationException ex)
        {
            providerText = $"（解釈できません: {ex.Message}）";
        }
        lines.Add($"プロバイダ: {providerText}");
        lines.Add($"ランナー: {runnerName}");
        try
        {
            if (settings.ResolvedModelProvider == ModelProvider.MetaModelApi)
            {
                lines.Add($"モデル名: {settings.ResolvedMetaModel ?? "（未指定）"}");
                lines.Add($"エンドポイント: {settings.ResolvedMetaEndpoint}");
                lines.Add($"APIキー（MODEL_API_KEY）: {MaskSecret(settings.ResolvedMetaApiKey)}");
            }
            else
            {
                lines.Add($"デプロイ名: {settings.ResolvedAzureDeploymentName}");
                lines.Add($"エンドポイント: {settings.ResolvedAzureEndpoint}");
                lines.Add($"APIキー（AZURE_OPENAI_API_KEY）: {MaskSecret(settings.ResolvedAzureApiKey)}");
                lines.Add($"api-version: {settings.ResolvedAzureApiVersion ?? "（未指定）"}");
                lines.Add($"追加ヘッダ: {DescribePairs(settings.ResolvedAzureHeaders)}");
                lines.Add($"追加クエリ: {DescribePairs(settings.ResolvedAzureQueryParameters)}");
            }
        }
        catch (InvalidOperationException)
        {
            // プロバイダ値自体が不正な場合は上の表示で足りる
        }
        if (settings.ModelConfigurationError is { } configurationError)
        {
            lines.Add($"設定エラー: {configurationError}");
        }
        lines.Add("");

        lines.Add("■ 推論 effort");
        lines.Add($"全体: {settings.ResolvedReasoningEffort}");
        lines.Add($"プランナー: {settings.ResolvedReasoningEffortPlanner}");
        lines.Add($"ワーカー: {settings.ResolvedReasoningEffortWorker}");
        lines.Add($"検証者（方向確認）: {settings.ResolvedReasoningEffortVerify}");
        lines.Add($"窓口: {settings.ResolvedReasoningEffortFront}");
        lines.Add("");

        lines.Add("■ 設定ファイル");
        lines.Add($".env: {DotEnv.SourcePath ?? "（見つかりません。実環境変数と既定値で動作）"}");
        var folders = settings.ResolvedWorkFolders;
        lines.Add(folders.FromFoldersJson
            ? $"folders.json: {folders.SourcePath}" +
              (folders.UseExplicitFolders ? "（有効）" : "（無効のため従来の作業ルートで動作）")
            : "folders.json: （なし。従来の作業ルート単一フォルダで動作）");
        var persona = settings.ResolvedFrontPersona;
        lines.Add(persona.IsDefault
            ? "persona.md: （なし。既定の人格で動作）"
            : $"persona.md: {persona.SourcePath}（窓口の人格）");
        lines.Add("");

        lines.Add("■ 対象フォルダ");
        foreach (var folder in folders.Folders)
        {
            var primaryMark = folder == folders.Primary ? "（主フォルダ）" : string.Empty;
            lines.Add($"- {folder.Describe()}{primaryMark}");
        }
        lines.Add("");

        lines.Add("■ 保存パス");
        lines.Add($"作業ルート（主フォルダ）: {settings.ResolvedWorkRoot}");
        lines.Add($"枠組み専用フォルダ: {settings.ResolvedFrameworksRoot}");
        lines.Add($"共有ナレッジ: {settings.ResolvedKnowledgeRoot}");
        lines.Add($"状態ファイル: {settings.StateFilePath}");
        lines.Add($"セッション: {Path.GetDirectoryName(settings.FrontSessionFilePath)}");
        lines.Add($"ログ: {settings.LogDirectory}");
        lines.Add($"スキル: {settings.ResolvedSkillsRoot}");
        lines.Add("");

        lines.Add("■ ツール");
        if (toolLines.Count == 0)
        {
            lines.Add("（検証中…）");
        }
        else
        {
            lines.AddRange(toolLines.Select(line => $"- {line}"));
        }
        lines.Add("");

        lines.Add("■ その他");
        lines.Add($"停滞検知の閾値: {settings.ResolvedStagnationCycleLimit} サイクル" +
                  (settings.ResolvedStagnationCycleLimit == 0 ? "（無効）" : string.Empty));
        lines.Add($"実現可能性の往復上限: {settings.ResolvedMaxFeasibilityRounds} 回");
        lines.Add($"文脈圧縮: トリガー {settings.ResolvedPlannerCompactionTriggerTokens:N0} / " +
                  $"ターゲット {settings.ResolvedPlannerCompactionTargetTokens:N0} トークン");

        var warnings = folders.Warnings;
        if (warnings.Count > 0)
        {
            lines.Add("");
            lines.Add("■ 警告");
            lines.AddRange(warnings.Select(warning => $"- {warning}"));
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>
    /// ヘッダ／クエリの組を表示用に整える。キーらしい名前の値は伏せ字にする。
    /// </summary>
    private static string DescribePairs(IReadOnlyDictionary<string, string> pairs)
    {
        if (pairs.Count == 0)
        {
            return "（なし）";
        }
        return string.Join(" / ", pairs.Select(pair =>
            $"{pair.Key}={(IsSecretName(pair.Key) ? "********" : pair.Value)}"));
    }

    private static bool IsSecretName(string name)
    {
        var key = name.ToLowerInvariant();
        return key.Contains("key") || key.Contains("token")
            || key.Contains("secret") || key.Contains("authorization")
            || key.Contains("password");
    }
}
