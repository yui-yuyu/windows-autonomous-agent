using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Agent.Core.Knowledge;

/// <summary>
/// 共有ナレッジの配布先・書き手になる役割。指示役は当面は窓口が兼任し、
/// 目次（全体の一覧）は窓口へ渡す。通常の配布は分類のタグ（roles）で機械的に行う。
/// </summary>
public enum KnowledgeRole
{
    Planner,
    Worker,
    Verifier,
    Front,
    Curator,
}

/// <summary>役割の識別子・表示名の対応。</summary>
public static class KnowledgeRoles
{
    public static string Id(KnowledgeRole role) => role switch
    {
        KnowledgeRole.Planner => "planner",
        KnowledgeRole.Worker => "worker",
        KnowledgeRole.Verifier => "verifier",
        KnowledgeRole.Front => "front",
        KnowledgeRole.Curator => "curator",
        _ => role.ToString().ToLowerInvariant(),
    };

    public static string Label(KnowledgeRole role) => role switch
    {
        KnowledgeRole.Planner => "プランナー",
        KnowledgeRole.Worker => "ワーカー",
        KnowledgeRole.Verifier => "検証",
        KnowledgeRole.Front => "窓口",
        KnowledgeRole.Curator => "整理役",
        _ => role.ToString(),
    };

    public static bool TryParse(string? text, out KnowledgeRole role)
    {
        role = default;
        switch ((text ?? string.Empty).Trim().ToLowerInvariant())
        {
            case "planner" or "プランナー" or "計画":
                role = KnowledgeRole.Planner;
                return true;
            case "worker" or "ワーカー" or "作業" or "実行":
                role = KnowledgeRole.Worker;
                return true;
            case "verifier" or "検証" or "検証者":
                role = KnowledgeRole.Verifier;
                return true;
            case "front" or "窓口" or "会話":
                role = KnowledgeRole.Front;
                return true;
            case "curator" or "整理役" or "整理":
                role = KnowledgeRole.Curator;
                return true;
            default:
                return false;
        }
    }
}

/// <summary>
/// ナレッジ分類1件の目次情報。本文は持たず、目次（指示役が全体を把握するための一覧）と
/// 画面表示に使う。Roles は配布タグ（この分類を渡す役割）。
/// </summary>
public sealed record KnowledgeCategoryInfo(
string Id,
string Title,
string Summary,
IReadOnlyList<KnowledgeRole> Roles,
DateTimeOffset UpdatedAt,
int CharCount,
string FilePath);

/// <summary>
/// 役割へ渡す共有ナレッジの組み立て結果。Section はプロンプトへ含める本文
/// （渡すものが無ければ空文字）。CategoryTitles は実際に渡した分類の表示名で、
/// フェーズ記録と画面の可視化に使う。ContentHash は配布内容の指紋で、
/// 継続セッションへ同じ内容を繰り返し流さないための変更検知に使う。
/// </summary>
public sealed record KnowledgeDistribution(
string Section,
IReadOnlyList<string> CategoryTitles,
string ContentHash);

/// <summary>
/// 役割へナレッジが配布されたことの通知（可視化用）。Unchanged は、継続セッションへ
/// 「前回から変更なし」の短い注記だけを渡した場合に true になる。
/// </summary>
public sealed record KnowledgeDistributionInfo(
KnowledgeRole Role,
IReadOnlyList<string> CategoryTitles,
bool Unchanged,
DateTimeOffset OccurredAt);

/// <summary>
/// 役割横断の共有ナレッジのストア（Issue #25）。
///
/// 役割は分かれていても、人間からは1つの統括AIに見えるべきであり、実行環境の事実、
/// 人間関係・上司の情報、共通の教訓、手続きの知恵など、役割横断で共有すべき情報がある。
/// 1つに溜めるとコンテキストが大きくなるため、ジャンル／分類ごとに適度なサイズの
/// Markdown ファイルで持ち、後から更新・分割できるようにする。
///
/// 形式:
/// - 専用フォルダ配下に分類ごとの Markdown ファイル（例: environment.md）と、
/// 目次ファイル index.md、更新履歴ファイル history.md を置く。
/// - 分類ファイルは人間が直接編集できる。先頭の見出しが分類名、
/// HTMLコメントの summary（1行要約）と roles（配布タグ: planner/worker/verifier/front）
/// が目次と配布の材料になる。本文に HTMLコメントを書いても配布には含まれない
/// （初期雛形の書き方の案内などに使う）。
/// - 目次 index.md はストアが自動生成する（人間は分類ファイルを直接編集する）。
/// 指示役（当面は窓口兼任）は目次で全体を把握し、通常の配布はタグで機械的に行う。
/// - 出どころ（誰が・いつ・何を根拠に書いたか）はナレッジ本文に書かず、
/// 更新履歴 history.md で管理する。更新履歴は人間が見るもので、
/// AI の文脈には決して読み込まない（古い情報が推論に漏れ戻るのを防ぐ）。
/// 更新・統合・削除では変更前後の本文を履歴に残し、人間が後から戻せるようにする。
///
/// 配布:
/// - 役割ごとにタグの合う分類の本文だけを渡す。検証者へ渡るのは環境系のみ
/// （初期分類では「環境」だけに verifier タグを付ける。作業者の自己評価・
/// 推論過程はナレッジ経由でも渡らない）。
/// - 1分類のサイズ上限の目安（MaxCategoryChars）を超えたら切り詰めて注記する
/// （無言で全文を流し込まない）。肥大した分類は整理役が分割する想定。
/// - 本文が空の分類（雛形のまま）は配布しない。
/// - ファイルは配布のたびに読み直すため、人間が直接編集した内容は次回配布に反映される。
/// </summary>
public sealed class KnowledgeStore
{
    /// <summary>目次ファイル名（自動生成）。</summary>
    public const string IndexFileName = "index.md";

    /// <summary>更新履歴ファイル名（人間用。AI の文脈には読み込まない）。</summary>
    public const string HistoryFileName = "history.md";

    /// <summary>
    /// 1分類を配布するときのサイズ上限の目安（文字数）。超えたら切り詰めて注記する。
    /// 分類の粒度がそのまま「読み手に渡す文脈コストの単位」になるため、
    /// この目安を超えた分類は整理役による分割の対象にする。
    /// </summary>
    public const int MaxCategoryChars = 6000;

    private static readonly Regex SummaryComment = new(
    @"<!--\s*summary\s*:\s*(.*?)\s*-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RolesComment = new(
    @"<!--\s*roles\s*:\s*(.*?)\s*-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex HtmlComment = new(
    @"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex CategoryIdPattern = new(
    @"^[a-z0-9][a-z0-9\-_]*$", RegexOptions.Compiled);

    private readonly object _lock = new();

    internal Action<string>? BeforeReplace { get; init; }

    public KnowledgeStore(string rootDirectory)
    {
        RootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
        ? throw new ArgumentException("ナレッジフォルダが指定されていません。", nameof(rootDirectory))
        : Path.GetFullPath(rootDirectory);
    }

    /// <summary>ナレッジフォルダの絶対パス。</summary>
    public string RootDirectory { get; }

    /// <summary>目次ファイルのパス。</summary>
    public string IndexFilePath => Path.Combine(RootDirectory, IndexFileName);

    /// <summary>更新履歴ファイルのパス（人間用。AI の文脈には読み込まない）。</summary>
    public string HistoryFilePath => Path.Combine(RootDirectory, HistoryFileName);

    /// <summary>
    /// フォルダと初期分類の雛形を用意する。分類ファイルが1つも無い場合だけ
    /// 初期分類（環境／人間関係・上司／共通教訓／手続きの知恵）を作る
    /// （人間が分類を消した場合は勝手に復活させない）。既存ファイルは上書きしない。
    /// </summary>
    public void EnsureInitialized()
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            if (!Path.Exists(IndexFilePath))
            {
                RegenerateIndexLocked();
            }
        }
    }

    private void InitializeIfEmptyLocked()
    {
        if (ListCategoryFilesLocked().Count == 0)
        {
            EnsureInitialized();
        }
    }

    private void EnsureInitializedLocked()
    {
        Directory.CreateDirectory(RootDirectory);
        if (ListCategoryFilesLocked().Count == 0)
        {
            foreach (var template in InitialTemplates)
            {
                var path = Path.Combine(RootDirectory, template.Id + ".md");
                if (!File.Exists(path))
                {
                    File.WriteAllText(path, template.Content, Encoding.UTF8);
                }
            }
        }
        if (!File.Exists(HistoryFilePath))
        {
            File.WriteAllText(HistoryFilePath, HistoryHeader, Encoding.UTF8);
        }
    }

    /// <summary>目次情報の一覧（分類ファイルの現在の中身から毎回組み立てる）。</summary>
    public IReadOnlyList<KnowledgeCategoryInfo> ListCategories()
    {
        lock (_lock)
        {
            InitializeIfEmptyLocked();
            return ListCategoriesLocked();
        }
    }

    private List<KnowledgeCategoryInfo> ListCategoriesLocked() =>
    ListCategoryFilesLocked()
    .Select(path => ParseCategoryFile(path).Info)
    .OrderBy(c => CategoryOrder(c.Id))
    .ThenBy(c => c.Id, StringComparer.Ordinal)
    .ToList();

    /// <summary>初期分類を先に並べるための順序（未知の分類は後ろ）。</summary>
    private static int CategoryOrder(string id) => id switch
    {
        "environment" => 0,
        "people" => 1,
        "lessons" => 2,
        "procedures" => 3,
        _ => 10,
    };

    /// <summary>
    /// 分類の本文（見出し・メタデータ・HTMLコメントを除いた配布対象のテキスト）を返す。
    /// 分類は Id（environment 等）でも表示名（環境 等）でも指定できる。無ければ null。
    /// </summary>
    public string? ReadCategoryBody(string idOrTitle)
    {
        lock (_lock)
        {
            InitializeIfEmptyLocked();
            var path = ResolveCategoryPathLocked(idOrTitle);
            return path is null ? null : ParseCategoryFile(path).Body;
        }
    }

    /// <summary>分類ファイルの生テキスト（画面表示用）。無ければ null。</summary>
    public string? ReadCategoryFileText(string idOrTitle)
    {
        lock (_lock)
        {
            InitializeIfEmptyLocked();
            var path = ResolveCategoryPathLocked(idOrTitle);
            return path is null ? null : File.ReadAllText(path);
        }
    }

    /// <summary>
    /// 役割へ渡す共有ナレッジを組み立てる。タグの合う分類のうち本文が空でないものだけを
    /// 含め、1分類が上限を超えたら切り詰めて注記する。includeIndex が true の場合は
    /// 目次（全分類のタイトル・要約・配布タグ）も先頭に含める（指示役＝窓口用）。
    /// indexOnly が true の場合は目次だけを渡し、本文は knowledge_read で引く形にする
    /// （窓口の毎ターンの文脈を軽くし、応答を引っ張らないため。Issue #43）。
    /// 更新履歴の内容は決して含めない。
    /// </summary>
    public KnowledgeDistribution BuildDistribution(
        KnowledgeRole role, bool includeIndex = false, bool indexOnly = false)
    {
        lock (_lock)
        {
            InitializeIfEmptyLocked();
            var categories = ListCategoriesLocked();
            var sections = new List<string>();
            var titles = new List<string>();

            if (includeIndex || indexOnly)
            {
                sections.Add(BuildIndexSection(categories, indexOnly));
            }
            foreach (var category in categories)
            {
                if (!category.Roles.Contains(role))
                {
                    continue;
                }
                if (indexOnly)
                {
                    // 本文は配らず、配布対象の分類名だけを記録する
                    if (ParseCategoryFile(category.FilePath).Body.Trim().Length > 0)
                    {
                        titles.Add(category.Title);
                    }
                    continue;
                }
                var body = ParseCategoryFile(category.FilePath).Body.Trim();
                if (body.Length == 0)
                {
                    continue;
                }
                var truncated = body.Length > MaxCategoryChars;
                var text = truncated ? body[..MaxCategoryChars] : body;
                var note = truncated
                ? $"\n…（分類『{category.Title}』が大きいため先頭 {MaxCategoryChars} 文字で切りました。" +
                "全体はナレッジフォルダのファイルを直接確認するか、整理役による分割を検討してください）"
                : string.Empty;
                sections.Add($"### {category.Title}\n{text}{note}");
                titles.Add(category.Title);
            }

            if (titles.Count == 0 && !includeIndex && !indexOnly)
            {
                return new KnowledgeDistribution(string.Empty, titles, HashOf(string.Empty));
            }
            var section = indexOnly
                ? "\n【共有ナレッジ目次】\n" + string.Join("\n\n", sections)
                : "\n" +
                  "以下は役割横断で共有されるナレッジです（分類ごとに配布）。判断の前提として使ってください。" +
                  "現在の状態や証拠と食い違う場合は現在の事実を優先し、必要ならナレッジ更新ツールで直してください。\n" +
                  string.Join("\n\n", sections);
            return new KnowledgeDistribution(section, titles, HashOf(section));
        }
    }

    /// <summary>目次をプロンプト用の節にする（指示役が全体を把握するための一覧）。</summary>
    private static string BuildIndexSection(
        IReadOnlyList<KnowledgeCategoryInfo> categories, bool indexOnly = false)
    {
        var lines = categories.Select(c =>
        $"- {c.Title}（{c.Id}）: {c.Summary}" +
        $"［配布先: {(c.Roles.Count == 0 ? "なし" : string.Join("/", c.Roles.Select(KnowledgeRoles.Label)))}］" +
        $"更新 {c.UpdatedAt:yyyy/MM/dd}／{c.CharCount} 文字");
        var note = indexOnly
            ? "（指示役として全体を把握するための一覧。本文は配布されません。" +
              "内容が必要なときは knowledge_read で分類名を指定して読んでください）"
            : "（指示役として全体を把握するための一覧。本文は下の配布分のみ）";
        return note + "\n" + string.Join("\n", lines);
    }

    /// <summary>
    /// 分類へ内容を追記する。出どころは本文に書かず、更新履歴へ記録する。
    /// 戻り値は結果の説明文（ツール結果としてそのまま返せる形）。
    /// </summary>
    public string AppendKnowledge(
    string idOrTitle, string content, KnowledgeRole writer, string? summary = null)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return "追記内容が空のため、ナレッジへは記録しませんでした。";
        }
        lock (_lock)
        {
            EnsureInitializedLocked();
            var path = ResolveCategoryPathLocked(idOrTitle);
            if (path is null)
            {
                return $"分類 '{idOrTitle}' が見つかりません。目次にある分類名か Id で指定してください" +
                $"（現在の分類: {string.Join("、", ListCategoriesLocked().Select(c => $"{c.Title}（{c.Id}）"))}）。";
            }
            var parsed = ParseCategoryFile(path);
            var appended = content.Trim();
            var existing = parsed.Text;
            var separator = existing.EndsWith("\n\n", StringComparison.Ordinal) ? string.Empty
            : existing.EndsWith('\n') ? "\n"
            : "\n\n";
            var retryKey = HashOf($"{parsed.Info.Id}\0{appended}\0{existing}");
            if (File.ReadLines(HistoryFilePath).Contains($"<!-- append: {retryKey} -->"))
            {
                return FinishIndexLocked("同じ追記は記録済みです。");
            }
            var next = existing + separator + appended + "\n";
            var marker = HashOf($"{parsed.Info.Id}\0{appended}\0{next}");
            return CommitLocked(parsed.Info, existing, next, writer, "追記",
                string.IsNullOrWhiteSpace(summary) ? FirstLine(appended) : summary.Trim(),
                $"共有ナレッジ『{parsed.Info.Title}』へ追記しました（更新履歴に記録済み）。", marker);
        }
    }

    /// <summary>
    /// 分類の本文を置き換える（見出し・メタデータは保持する）。変更前後の本文を
    /// 更新履歴へ残すため、人間が後から戻せる。重複統合・失効・訂正に使う。
    /// </summary>
    public string UpdateCategoryBody(
    string idOrTitle, string newBody, KnowledgeRole writer, string? summary = null)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            var path = ResolveCategoryPathLocked(idOrTitle);
            if (path is null)
            {
                return $"分類 '{idOrTitle}' が見つかりません。目次にある分類名か Id で指定してください" +
                $"（現在の分類: {string.Join("、", ListCategoriesLocked().Select(c => $"{c.Title}（{c.Id}）"))}）。";
            }
            var parsed = ParseCategoryFile(path);
            var body = (newBody ?? string.Empty).Trim();
            var next = parsed.Header + body + "\n";
            // 配布時に取り除かれる HTML コメントを含む更新の再試行も検出する。
            if (body == parsed.Body.Trim() || next == parsed.Text)
            {
                return $"共有ナレッジ『{parsed.Info.Title}』は変更が無いため、更新しませんでした。";
            }
            return CommitLocked(parsed.Info, parsed.Text, next, writer, "本文更新",
                string.IsNullOrWhiteSpace(summary) ? "本文を置き換え" : summary.Trim(),
                $"共有ナレッジ『{parsed.Info.Title}』を更新しました（変更前後は更新履歴に記録済み）。");
        }
    }

    /// <summary>
    /// 新しい分類を作る（整理役の分割や、新しいジャンルの追加に使う）。
    /// Id は英小文字・数字・-・_ のファイル名に使える形に限る。
    /// </summary>
    public string CreateCategory(
    string id, string title, string summary, IReadOnlyList<KnowledgeRole> roles,
    string body, KnowledgeRole writer)
    {
        var normalizedId = (id ?? string.Empty).Trim().ToLowerInvariant();
        if (!CategoryIdPattern.IsMatch(normalizedId)
        || normalizedId is "index" or "history")
        {
            return $"分類 Id '{id}' は使えません。英小文字・数字・-・_ で指定してください（index / history は予約済み）。";
        }
        lock (_lock)
        {
            EnsureInitializedLocked();
            var path = Path.Combine(RootDirectory, normalizedId + ".md");
            if (File.Exists(path))
            {
                return $"分類 '{normalizedId}' は既にあります。追記か本文更新を使ってください。";
            }
            var roleIds = roles.Count == 0
            ? "planner, worker, front"
            : string.Join(", ", roles.Select(KnowledgeRoles.Id));
            var content =
            $"# {title.Trim()}\n" +
            $"<!-- summary: {summary.Trim()} -->\n" +
            $"<!-- roles: {roleIds} -->\n\n" +
            (body ?? string.Empty).Trim() + "\n";
            var info = ParseCategoryFile(path, content).Info;
            return CommitLocked(info, null, content, writer, "分類作成",
                $"分類『{info.Title}』を作成（配布先: {roleIds}）",
                $"共有ナレッジの分類『{info.Title}』（{normalizedId}）を作成しました。");
        }
    }

    /// <summary>目次ファイルを現在の分類ファイルから再生成する。</summary>
    public void RefreshIndex()
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            RegenerateIndexLocked();
        }
    }

    /// <summary>
    /// 整理役の変更など、ストア外の操作を更新履歴へ残すための入口。
    /// カテゴリに紐づかない記録（整理の実施報告など）に使う。
    /// </summary>
    public void RecordHistory(KnowledgeRole writer, string summary, string? detail = null)
    {
        lock (_lock)
        {
            EnsureInitializedLocked();
            AppendHistoryLocked(BuildHistoryEntry(writer, null, "記録", summary, detail));
        }
    }

    // ===== 内部処理 =====

    private List<string> ListCategoryFilesLocked()
    {
        if (!Directory.Exists(RootDirectory))
        {
            return new List<string>();
        }
        return Directory.GetFiles(RootDirectory, "*.md")
        .Where(p =>
        {
            var name = Path.GetFileName(p);
            return !name.Equals(IndexFileName, StringComparison.OrdinalIgnoreCase)
    && !name.Equals(HistoryFileName, StringComparison.OrdinalIgnoreCase);
        })
        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToList();
    }

    private string? ResolveCategoryPathLocked(string idOrTitle)
    {
        var key = (idOrTitle ?? string.Empty).Trim();
        if (key.Length == 0)
        {
            return null;
        }
        foreach (var path in ListCategoryFilesLocked())
        {
            var info = ParseCategoryFile(path).Info;
            if (info.Id.Equals(key, StringComparison.OrdinalIgnoreCase)
            || info.Title.Equals(key, StringComparison.Ordinal))
            {
                return path;
            }
        }
        return null;
    }

    private sealed record ParsedCategory(
    KnowledgeCategoryInfo Info, string Header, string Body, string Text);

    /// <summary>
    /// 分類ファイルを解析する。見出し（# ）・summary／roles の HTMLコメントを
    /// ヘッダとして切り分け、本文からは HTMLコメントを取り除く。
    /// メタデータが無い場合は、既知の分類 Id の既定タグ、それ以外は
    /// プランナー／ワーカー／窓口（検証者へは渡さない安全側）に倒す。
    /// </summary>
    private static ParsedCategory ParseCategoryFile(string path, string? content = null)
    {
        var text = content ?? File.ReadAllText(path);
        var id = Path.GetFileNameWithoutExtension(path);
        var title = id;
        string? summary = null;
        List<KnowledgeRole>? roles = null;

        var summaryMatch = SummaryComment.Match(text);
        if (summaryMatch.Success)
        {
            summary = summaryMatch.Groups[1].Value.Trim();
        }
        var rolesMatch = RolesComment.Match(text);
        if (rolesMatch.Success)
        {
            roles = rolesMatch.Groups[1].Value
            .Split(new[] { ',', '、', '/', ' ' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => KnowledgeRoles.TryParse(token, out var role) ? role : (KnowledgeRole?)null)
            .Where(r => r is not null)
            .Select(r => r!.Value)
            .Distinct()
            .ToList();
        }

        // ヘッダは「見出し行＋メタデータコメント行」の並び。本文更新時にそのまま保持する。
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var headerLines = new List<string>();
        var bodyStart = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 && headerLines.Count == 0)
            {
                bodyStart = i + 1;
                continue;
            }
            if (line.StartsWith("# ", StringComparison.Ordinal) && headerLines.Count == 0)
            {
                title = line[2..].Trim();
                headerLines.Add(lines[i]);
                bodyStart = i + 1;
                continue;
            }
            if (line.StartsWith("<!--", StringComparison.Ordinal)
            && (line.Contains("summary:", StringComparison.OrdinalIgnoreCase)
            || line.Contains("roles:", StringComparison.OrdinalIgnoreCase)))
            {
                headerLines.Add(lines[i]);
                bodyStart = i + 1;
                continue;
            }
            break;
        }
        if (headerLines.Count == 0)
        {
            headerLines.Add($"# {title}");
        }
        var header = string.Join("\n", headerLines) + "\n\n";
        var rawBody = string.Join("\n", lines.Skip(bodyStart));
        var body = HtmlComment.Replace(rawBody, string.Empty).Trim();

        summary = string.IsNullOrWhiteSpace(summary)
        ? (body.Length == 0 ? "（要約未記入）" : FirstLine(body))
        : summary;
        roles ??= DefaultRolesFor(id);
        var updatedAt = File.Exists(path)
        ? new DateTimeOffset(File.GetLastWriteTime(path))
        : DateTimeOffset.Now;
        var info = new KnowledgeCategoryInfo(
        id, title, summary, roles, updatedAt, body.Length, path);
        return new ParsedCategory(info, header, body, text);
    }

    /// <summary>メタデータが無い分類の既定配布タグ。検証者は環境系のみに限る。</summary>
    private static List<KnowledgeRole> DefaultRolesFor(string id) => id switch
    {
        "environment" => new()
{
KnowledgeRole.Planner, KnowledgeRole.Worker,
KnowledgeRole.Verifier, KnowledgeRole.Front,
},
        "people" => new() { KnowledgeRole.Planner, KnowledgeRole.Front },
        "lessons" => new()
{
KnowledgeRole.Planner, KnowledgeRole.Worker, KnowledgeRole.Front,
},
        "procedures" => new() { KnowledgeRole.Planner, KnowledgeRole.Worker },
        _ => new() { KnowledgeRole.Planner, KnowledgeRole.Worker, KnowledgeRole.Front },
    };

    private string CommitLocked(KnowledgeCategoryInfo info, string? before, string after,
        KnowledgeRole writer, string kind, string summary, string success, string? appendKey = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var detail = $"変更ID: {id}\n\n" +
            $"変更前の本文:\n\n````markdown\n{before ?? "（分類なし）"}\n````\n\n" +
            $"変更後の本文:\n\n````markdown\n{after}\n````";
        if (appendKey != null)
        {
            detail += $"\n\n<!-- append: {appendKey} -->";
        }
        var entry = BuildHistoryEntry(writer, info, kind, summary, detail);
        // 本文の置換を確定点とする。履歴の旧版は確定まで同じフォルダに保管する。
        var backup = HistoryFilePath + "." + id + ".bak";
        AppendHistoryLocked(entry, backup);
        try
        {
            WriteAtomic(info.FilePath, after, create: before is null);
        }
        catch (Exception failure)
        {
            try
            {
                File.Move(backup, HistoryFilePath, overwrite: true);
            }
            catch (Exception rollback)
            {
                throw new IOException($"本文未確定。履歴の復元に失敗しました。旧履歴: {backup}",
                    new AggregateException(failure, rollback));
            }
            throw;
        }
        DeleteTemporary(backup);
        return FinishIndexLocked(success);
    }

    private string FinishIndexLocked(string success)
    {
        try
        {
            RegenerateIndexLocked();
            return success;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return success + "本文・履歴は確定済みです。目次の更新に失敗しました。「共有ナレッジ」タブの「再読み込み」で目次を再生成してください。";
        }
    }

    private void AppendHistoryLocked(string entry, string? backup = null)
    {
        WriteAtomic(HistoryFilePath, File.ReadAllText(HistoryFilePath) + entry, backup);
    }

    private void WriteAtomic(string path, string text, string? backup = null, bool create = false)
    {
        var temp = Path.Combine(RootDirectory, Path.GetRandomFileName() + ".tmp");
        try
        {
            File.WriteAllText(temp, text, Encoding.UTF8);
            BeforeReplace?.Invoke(path);
            if (backup != null)
            {
                File.Replace(temp, path, backup);
            }
            else
            {
                File.Move(temp, path, overwrite: !create);
            }
        }
        finally
        {
            DeleteTemporary(temp);
        }
    }

    // 確定後の掃除の失敗を変更の失敗として返さない。
    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void RegenerateIndexLocked()
    {
        var categories = ListCategoriesLocked();
        var builder = new StringBuilder();
        builder.AppendLine("# 共有ナレッジ目次");
        builder.AppendLine();
        builder.AppendLine("<!-- このファイルは自動生成です。編集は分類ファイル側で行ってください。" +
        "更新履歴 history.md は人間用で、AI の文脈には読み込まれません。 -->");
        builder.AppendLine();
        builder.AppendLine("| 分類 | Id | 要約 | 配布先 | 更新日 | 本文の文字数 |");
        builder.AppendLine("|---|---|---|---|---|---|");
        foreach (var c in categories)
        {
            builder.AppendLine(
            $"| {c.Title} | {c.Id} | {c.Summary.Replace("|", "｜")} | " +
            $"{(c.Roles.Count == 0 ? "なし" : string.Join("/", c.Roles.Select(KnowledgeRoles.Label)))} | " +
            $"{c.UpdatedAt:yyyy/MM/dd HH:mm} | {c.CharCount} |");
        }
        builder.AppendLine();
        builder.AppendLine("配布は分類のタグ（各ファイルの `<!-- roles:... -->`）で機械的に行われます。" +
        "指示役（当面は窓口兼任）はこの目次で全体を把握します。" +
        $"1分類が {MaxCategoryChars} 文字を超えると配布時に切り詰められるため、" +
        "肥大した分類は整理役で分割してください。");
        WriteAtomic(IndexFilePath, builder.ToString());
    }

    /// <summary>
    /// 更新履歴へ追記する。出どころ（日時・書き手の役割・分類・変更概要）と、
    /// 復元に必要な変更内容を残す。履歴は人間用であり、AI の文脈には読み込まない。
    /// </summary>
    private static string BuildHistoryEntry(
    KnowledgeRole writer, KnowledgeCategoryInfo? category,
    string changeKind, string summary, string? detail)
    {
        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine(
        $"## {DateTimeOffset.Now:yyyy/MM/dd HH:mm:ss} | {KnowledgeRoles.Label(writer)} | " +
        $"{(category is null ? "（分類なし）" : $"{category.Title}（{category.Id}）")} | {changeKind}");
        builder.AppendLine();
        builder.AppendLine(summary);
        if (!string.IsNullOrWhiteSpace(detail))
        {
            builder.AppendLine();
            builder.AppendLine(detail.Trim());
        }
        return builder.ToString();
    }

    private static string FirstLine(string text)
    {
        var line = text.ReplaceLineEndings("\n").Split('\n')
        .Select(l => l.Trim().TrimStart('-', '*', '#', ' '))
        .FirstOrDefault(l => l.Length > 0) ?? string.Empty;
        return line.Length <= 60 ? line : line[..60] + "…";
    }

    private static string HashOf(string text) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private const string HistoryHeader = """
# 共有ナレッジ更新履歴

<!-- このファイルは人間が見るための更新履歴です。AI の文脈には読み込まれません。
出どころ（誰が・いつ・何を変えたか）はナレッジ本文ではなくここで管理します。
本文更新では変更前後の本文を残すため、必要ならここから復元できます。 -->
""";

    private sealed record InitialTemplate(string Id, string Content);

    private static readonly InitialTemplate[] InitialTemplates =
    {
        new("environment", """
# 環境
<!-- summary: 実行環境の事実（ツール・フォルダ・ファイルの置き場所や癖） -->
<!-- roles: planner, worker, verifier, front -->

<!-- 書き方の案内（このコメントは配布されません）:
作業中に分かった実行環境の事実を、箇条書きで短く残してください。
例: 「xleak は exe の隣に置くと検出される」「対象フォルダの Excel は
マクロ入りで、抽出は値のみ」。検証者にも渡る分類のため、
作業者の自己評価や推論過程は書かないでください。 -->
"""),
        new("people", """
# 人間関係・上司
<!-- summary: 上司役・関係者の好み、読み手、判断の傾向 -->
<!-- roles: planner, front -->

<!-- 書き方の案内（このコメントは配布されません）:
会話で得た上司役や関係者に関する情報を残してください。
推測は「推測:」と分かる書き方にし、確定した事実と混ぜないでください。 -->
"""),
        new("lessons", """
# 共通教訓
<!-- summary: 枠組みを横断して効く教訓（失敗と回避策） -->
<!-- roles: planner, worker, front -->

<!-- 書き方の案内（このコメントは配布されません）:
特定の枠組みに閉じない、一般化できる教訓を残してください。
枠組み単位の教訓は従来どおり状態側に残ります。 -->
"""),
        new("procedures", """
# 手続きの知恵
<!-- summary: 作業手順のコツ（スキルに昇格する前の知恵） -->
<!-- roles: planner, worker -->

<!-- 書き方の案内（このコメントは配布されません）:
実務で得た「こうすると速い・確実」という手続きの知恵を残してください。
手順として固まったものは、後でスキル化を検討します。 -->
"""),
        };
}
