namespace Agent.Core.Settings;

/// <summary>
/// アプリ設定。Azure の資格情報そのものはコードに保持しない。
/// 接続まわりの値は「実環境変数 > .env ファイル > このクラスのプロパティ」の優先順位で解決する。
/// なお .env はアプリ起動時にプロセス環境変数へも適用される（DotEnv.ApplyToProcessEnvironment、
/// 実環境変数は上書きしない）ため、本クラスが環境変数経由で引く値とも矛盾しない。
/// 対象の環境変数: AGENT_MODEL_PROVIDER（azure / meta、既定 azure）/
/// AZURE_OPENAI_ENDPOINT / AZURE_OPENAI_DEPLOYMENT / AZURE_OPENAI_API_KEY /
/// AZURE_OPENAI_API_VERSION / AZURE_OPENAI_HEADERS / AZURE_OPENAI_QUERY /
/// MODEL_API_KEY / META_MODEL_API_MODEL / META_MODEL_API_ENDPOINT。
/// .env の探索順は DotEnv を参照。キー等の値をログに出してはいけない。
/// </summary>
public sealed class AgentSettings
{
    private readonly Lazy<RuntimeSettings> _runtime;
    internal RuntimeSettings Runtime => _runtime.Value;
    internal SettingsDirectories Directories { get; }
    internal string? DotEnvPath => Runtime.DotEnvPath;

    public AgentSettings() : this(new AgentSettingsLoader()) { }

    internal AgentSettings(AgentSettingsLoader loader)
    {
        Directories = loader.Directories;
        StateFilePath = Directories.DataPath("state.json");
        LogDirectory = Directories.DataPath("logs");
        PlannerSessionDirectory = WorkerSessionDirectory = Directories.DataPath("sessions");
        FrontSessionFilePath = Path.Combine(PlannerSessionDirectory, "front-session.json");
        // 初期化子の既定値も取り込み、アプリでは Load が返る前に全体を確定する。
        _runtime = new(() => loader.Resolve(this));
    }

    internal const string PlaceholderEndpoint = "https://<your-resource>.openai.azure.com/";

    /// <summary>Azure OpenAI エンドポイント（プレースホルダ。実値は環境側で設定する）。</summary>
    public string AzureEndpoint { get; init; } = PlaceholderEndpoint;

    /// <summary>
    /// Azure のデプロイ名。当面は GPT-6 Luna 系を想定したプレースホルダ。
    /// 計画立案が薄い場合は Sol 系などへ設定で差し替える。
    /// </summary>
    public string AzureDeploymentName { get; init; } = "gpt-6-luna";

    /// <summary>APIキー（直接指定する場合のみ。通常は環境変数／.env から与える）。</summary>
    public string? AzureApiKey { get; init; }

    /// <summary>クエリパラメータ api-version の値（直接指定する場合のみ）。</summary>
    public string? AzureApiVersion { get; init; }

    /// <summary>リクエストへ付与する追加ヘッダ（直接指定する場合のみ）。</summary>
    public Dictionary<string, string> AzureHeaders { get; init; } = new();

    /// <summary>リクエストへ付与する追加クエリパラメータ（直接指定する場合のみ）。</summary>
    public Dictionary<string, string> AzureQueryParameters { get; init; } = new();

    /// <summary>
    /// モデル接続先プロバイダ（直接指定する場合のみ。"azure" / "meta"）。
    /// 未指定なら Azure OpenAI（従来動作）。通常は環境変数／.env の
    /// AGENT_MODEL_PROVIDER で切り替える。
    /// </summary>
    public string? Provider { get; init; }

    /// <summary>
    /// Meta Model API のエンドポイント（直接指定する場合のみ）。
    /// 既定は公式の https://api.meta.ai/v1。ゲートウェイ経由等で変える場合だけ上書きする。
    /// </summary>
    public string MetaEndpoint { get; init; } = "https://api.meta.ai/v1";

    /// <summary>
    /// Meta Model API のモデル名（直接指定する場合のみ）。既定値は置かない。
    /// Meta を選ぶ場合は環境変数／.env の META_MODEL_API_MODEL で明示指定が必須
    /// （例 muse-ember-1.1 / muse-spark-1.3）。全役割で共通の1モデル。
    /// </summary>
    public string? MetaModel { get; init; }

    public ModelConnection Model => Runtime.Model;
    public CompactionSettings Compaction => Runtime.Compaction;

    public string ResolvedAzureEndpoint => Model.AzureEndpoint;
    public string ResolvedAzureDeploymentName => Model.AzureDeploymentName;
    public string? ResolvedAzureApiKey => Model.AzureApiKey;
    public string? ResolvedAzureApiVersion => Model.AzureApiVersion;
    public IReadOnlyDictionary<string, string> ResolvedAzureHeaders => Model.AzureHeaders;
    public IReadOnlyDictionary<string, string> ResolvedAzureQueryParameters => Model.AzureQueryParameters;
    public string ResolvedMetaEndpoint => Model.MetaEndpoint;
    public string? ResolvedMetaModel => Model.MetaModel;
    public string? ResolvedMetaApiKey => Model.MetaApiKey;
    public ModelProvider ResolvedModelProvider => Model.Provider ?? throw new InvalidOperationException(Model.Error);
    public string ResolvedModelName => Model.Name;
    public bool HasAzureConfiguration => Model.HasAzureConfiguration;
    public bool HasMetaConfiguration => Model.HasMetaConfiguration;
    public bool HasModelConfiguration => Model.IsConfigured;
    public string? ModelConfigurationError => Model.Error;

    /// <summary>ファイルツールの作業ルート（直接指定する場合のみ）。</summary>
    public string WorkRoot { get; init; } = string.Empty;

    /// <summary>
    /// 作業対象フォルダの解決結果。folders.json（exe と同じフォルダ →
    /// %AppData%\WindowsAutonomousAgent\ の順で探索。カレントは見ない）が
    /// あればそれが正で、AGENT_WORK_ROOT とは併用しない。無ければ
    /// 作業ルート単一フォルダ。不正な項目は警告（Warnings）に出して無効化し、
    /// 全滅なら作業ルートへフォールバックする。初回解決時に読み込んで保持する
    /// （変更の反映は再起動）。
    /// </summary>
    public WorkFoldersConfig ResolvedWorkFolders => Runtime.Folders;

    /// <summary>
    /// 実際に使う作業ルート（主フォルダ）。folders.json が効いていればその
    /// 主フォルダ（先頭の読み書き、無ければ先頭）。無ければ優先順位は
    /// 環境変数／.env の AGENT_WORK_ROOT ＞ プロパティ WorkRoot ＞
    /// 既定の %AppData%\WindowsAutonomousAgent\work。
    /// 相対パスの基準と CLI の作業ディレクトリに使う。
    /// </summary>
    public string ResolvedWorkRoot => ResolvedWorkFolders.Primary.Path;

    /// <summary>
    /// 窓口の人格（Issue #51）。persona.md（exe と同じフォルダ →
    /// %AppData%\WindowsAutonomousAgent\ の順で探索。カレントは見ない）が
    /// あればそれ、無ければ既定の人格。初回解決時に読み込んで保持する
    /// （変更の反映は再起動）。役割のルールはコード側にあり、窓口指示文は
    /// 人格＋ルールの合成で作る。
    /// </summary>
    public FrontPersonaConfig ResolvedFrontPersona => Runtime.Persona;

    /// <summary>枠組み専用フォルダの親フォルダ（直接指定する場合のみ）。</summary>
    public string FrameworksRoot { get; init; } = string.Empty;

    /// <summary>
    /// 実際に使う枠組み専用フォルダの親フォルダ。優先順位は環境変数／.env の
    /// AGENT_FRAMEWORKS_ROOT ＞ プロパティ FrameworksRoot ＞ 既定の
    /// %AppData%\WindowsAutonomousAgent\frameworks（sessions／logs／knowledge と
    /// 同じ保存領域。Issue #39）。枠組みごとの中間ファイルと成果物はこの配下の
    /// 枠組み別フォルダへ置く。作業ルート（AGENT_WORK_ROOT）は入力文書の
    /// 共有領域として読み取りのまま維持する。
    /// </summary>
    public string ResolvedFrameworksRoot => Runtime.Storage.FrameworksRoot;

    /// <summary>共有ナレッジフォルダ（直接指定する場合のみ）。</summary>
    public string KnowledgeRoot { get; init; } = string.Empty;

    /// <summary>
    /// 実際に使う共有ナレッジフォルダ。優先順位は 環境変数／.env の
    /// AGENT_KNOWLEDGE_ROOT ＞ プロパティ KnowledgeRoot ＞ 既定の
    /// %AppData%\WindowsAutonomousAgent\knowledge（状態ファイルと同じ保存領域）。
    /// 分類ごとの Markdown ファイル＋目次＋更新履歴を置く（Issue #25）。
    /// 人間が直接編集できるよう、状態ストアの JSON には閉じ込めない。
    /// </summary>
    public string ResolvedKnowledgeRoot => Runtime.Storage.KnowledgeRoot;

    /// <summary>
    /// 実際に使うスキルフォルダ。相対指定なら実行ファイルの場所を基準に解決する
    /// （配布物では exe 隣の skills フォルダを指す）。
    /// </summary>
    public string ResolvedSkillsRoot => Runtime.Storage.SkillsRoot;

    /// <summary>状態ファイルの保存先。既定は %AppData%/WindowsAutonomousAgent/state.json。</summary>
    public string StateFilePath { get; init; }

    /// <summary>セッションログの保存先。既定は %AppData%/WindowsAutonomousAgent/logs。</summary>
    public string LogDirectory { get; init; }

    /// <summary>プランナーの枠組み別セッションの保存先ディレクトリ。</summary>
    public string PlannerSessionDirectory { get; init; }

    /// <summary>
    /// 窓口エージェントの継続セッション（シリアライズ済み JSON）の保存先。
    /// 既定は %AppData%/WindowsAutonomousAgent/sessions/front-session.json。
    /// プランナーとは別セッション・別ファイルで持ち、再起動後も会話文脈を復元する
    /// （Phase C / Issue #13）。
    /// </summary>
    public string FrontSessionFilePath { get; init; }

    /// <summary>ワーカーの枠組み別セッションの保存先ディレクトリ。</summary>
    public string WorkerSessionDirectory { get; init; }

    /// <summary>
    /// 会話（入口＋相手）単位の窓口セッションの保存先（Issue #33）。
    /// 入口・相手ごとに文脈を分けるため、保存ファイルも会話ごとに分ける。
    /// 画面チャット（screen:supervisor）は front-session.json を使う。
    /// </summary>
    public string FrontSessionFilePathFor(string conversationKey) =>
        conversationKey == "screen:supervisor"
            ? FrontSessionFilePath
            : Path.Combine(SessionDirectoryOf(FrontSessionFilePath),
                $"front-{SanitizeFileNamePart(conversationKey)}.json");

    /// <summary>
    /// 枠組み単位のプランナーセッションの保存先。枠組みの一般化により、プランナーの
    /// 継続セッションは枠組みごとに別ファイルで持つ（切り替えで文脈が混ざらない）。
    /// </summary>
    public string PlannerSessionFilePathFor(string frameworkId) =>
        Path.Combine(PlannerSessionDirectory,
            $"planner-{SanitizeFileNamePart(frameworkId)}.json");

    /// <summary>
    /// 枠組み単位のワーカーセッションの保存先。ワーカーは枠組みごとの
    /// インスタンスで、継続セッションのファイルも枠組みごとに分ける。
    /// </summary>
    public string WorkerSessionFilePathFor(string frameworkId) =>
        Path.Combine(WorkerSessionDirectory,
            $"worker-{SanitizeFileNamePart(frameworkId)}.json");

    private static string SessionDirectoryOf(string sessionFilePath) =>
        Path.GetDirectoryName(sessionFilePath) is { Length: > 0 } dir ? dir : ".";

    /// <summary>枠組み Id をファイル名に使える形へ整える（通常は GUID の16進表記）。</summary>
    private static string SanitizeFileNamePart(string value)
    {
        var chars = (value ?? string.Empty)
            .Where(c => char.IsLetterOrDigit(c) || c is '-' or '_')
            .ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>プランナー文脈圧縮トリガーの安全な既定値（推定トークン数）。</summary>
    public const int DefaultPlannerCompactionTriggerTokens = 200000;

    /// <summary>プランナー文脈圧縮ターゲットの安全な既定値（推定トークン数）。</summary>
    public const int DefaultPlannerCompactionTargetTokens = 100000;

    /// <summary>
    /// プランナーセッションの文脈圧縮（CompactionProvider）が発動する入力トークン数の
    /// 目安（trigger）。履歴の推定トークン数がこれを超えたら要約圧縮を始める。
    /// 直接指定する場合のみ使い、通常は環境変数／.env で上書きできる
    /// ResolvedPlannerCompactionTriggerTokens を参照すること。
    /// </summary>
    public int PlannerCompactionTriggerTokens { get; init; } = DefaultPlannerCompactionTriggerTokens;

    /// <summary>
    /// 文脈圧縮の停止条件（target）。圧縮は履歴の推定トークン数がこの値を下回るまで進める。
    /// trigger より小さい値にすること。
    /// </summary>
    public int PlannerCompactionTargetTokens { get; init; } = DefaultPlannerCompactionTargetTokens;

    public int ResolvedPlannerCompactionTriggerTokens => Compaction.TriggerTokens;
    public int ResolvedPlannerCompactionTargetTokens => Compaction.TargetTokens;

    /// <summary>スキルフォルダの場所。</summary>
    public string SkillsRoot { get; init; } = "skills";

    /// <summary>ツール台帳（tools.json）の場所。</summary>
    public string ToolsConfigPath { get; init; } = "config/tools.json";

    /// <summary>1サイクルの上限ステップ数（停止条件）。</summary>
    public int MaxStepsPerCycle { get; init; } = 20;

    /// <summary>
    /// ゴールの実現可能性の申告→プランナー判断の往復上限（Issue #27、#30 で再定義）。
    /// 既定は2回。上限まで往復しても申告が解消しない場合は、確認待ち（提案形式）へ回す。
    /// </summary>
    public int MaxFeasibilityRounds { get; init; } = 2;

    /// <summary>
    /// 実際に使う実現可能性の往復上限。環境変数／.env の AGENT_MAX_FEASIBILITY_ROUNDS が
    /// あればそちらを優先する。負値や解釈できない値は丸める／既定に倒す。
    /// </summary>
    public int ResolvedMaxFeasibilityRounds => Runtime.Loop.MaxFeasibilityRounds;

    /// <summary>
    /// 停滞検知の閾値（Issue #37）。ロードマップの完了ステップ数が増えないまま
    /// このサイクル数回ったら、無限ループを止めて確認待ちへ回す。既定は5。
    /// 0 で検知を無効化する。
    /// </summary>
    public int StagnationCycleLimit { get; init; } = 5;

    /// <summary>
    /// 実際に使う停滞検知の閾値。環境変数／.env の AGENT_STAGNATION_CYCLE_LIMIT が
    /// あればそちらを優先する。負値や解釈できない値は丸める／既定に倒す。
    /// </summary>
    public int ResolvedStagnationCycleLimit => Runtime.Loop.StagnationCycleLimit;

    /// <summary>推論 effort（reasoning effort）の安全な既定値。Namiki の決定で基本は xhigh。</summary>
    public const string DefaultReasoningEffort = "xhigh";

    /// <summary>全体の推論 effort（直接指定する場合のみ）。正規化済みの値で保持しなくてよい。</summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>プランナー役割（提案・ロードマップ生成・評価・結果報告）の推論 effort（直接指定する場合のみ）。</summary>
    public string? ReasoningEffortPlanner { get; init; }

    /// <summary>ワーカー役割（短期ゴールの実行）の推論 effort（直接指定する場合のみ）。</summary>
    public string? ReasoningEffortWorker { get; init; }

    /// <summary>検証者（方向確認）の推論 effort（直接指定する場合のみ）。</summary>
    public string? ReasoningEffortVerify { get; init; }

    /// <summary>窓口役割（上司役との会話）の推論 effort（直接指定する場合のみ）。</summary>
    public string? ReasoningEffortFront { get; init; }

    /// <summary>
    /// 実際に使う全体の推論 effort。環境変数／.env の AGENT_REASONING_EFFORT があれば
    /// そちらを優先し、解釈できない値は安全な既定（xhigh）に倒す。返却値は正規化済みの
    /// 小文字表記（none / minimal / low / medium / high / xhigh のいずれか）。
    /// </summary>
    public string ResolvedReasoningEffort => Runtime.Reasoning.Default;
    public string ResolvedReasoningEffortPlanner => Runtime.Reasoning.Planner;
    public string ResolvedReasoningEffortWorker => Runtime.Reasoning.Worker;
    public string ResolvedReasoningEffortVerify => Runtime.Reasoning.Verify;
    public string ResolvedReasoningEffortFront => Runtime.Reasoning.Front;

    /// <summary>ログオン時の自動起動（設定で選択）。</summary>
    public bool AutoStartOnLogon { get; init; }
}
