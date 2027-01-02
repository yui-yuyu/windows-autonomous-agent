namespace Agent.Core.Settings;

/// <summary>
/// 窓口の人格（誰として話すか。性格・口調）の読み込み結果（Issue #51）。
/// 役割のルール（受け付け・深掘り・3分類・報告の作法）はコード側にあり、
/// 人格はその前段に合成される。人格を変えても手続きは壊れず、
/// 手続きを直しても口調は崩れない。
/// </summary>
public sealed class FrontPersonaConfig
{
    /// <summary>実際に使う人格テキスト（ファイルが無い・空なら既定の人格）。</summary>
    public required string Text { get; init; }

    /// <summary>人格ファイルから読んだ場合のそのパス（無ければ null＝既定の人格）。</summary>
    public string? SourcePath { get; init; }

    /// <summary>既定の人格で動いているか。</summary>
    public bool IsDefault => SourcePath is null;
}

/// <summary>
/// 窓口の人格ファイル（persona.md）の読み書き。
/// 置き場所は.env / folders.json と同じ探索で、正の置き場所は exe と
/// 同じフォルダ。探索順は「exe と同じフォルダ → %AppData%\WindowsAutonomousAgent\」。
/// 最初に見つかった1ファイルだけ使う。カレントディレクトリは見ない。
/// 設定画面からの保存先は常に exe と同じフォルダ（旧ファイルが %AppData% 側に
/// あっても保存時にこちらへ寄せる。探索で exe 側が優先されるため矛盾しない）。
/// ファイルが無い・空・読めない場合は既定の人格で動く（起動は止めない）。
/// 変更の反映は再起動後（起動時に1回だけ読む）。
/// </summary>
public static class FrontPersona
{
    public const string FileName = "persona.md";

    /// <summary>
    /// 既定の人格。現在の窓口の口調（落ち着いた、自然な会話の長さ、
    /// 内部手続きを説明しない）を保つ。人格ファイルが無い場合はこれで動く。
    /// </summary>
    public const string DefaultPersona =
    """
あなたは自律エージェントの「窓口」担当です。上司役（Namiki）との会話の
窓口として、依頼・指示・質問にまず応答し、必要な作業を内部へ渡します。
状況の説明は聞かれたときだけ行い、依頼への応答の代わりにしないこと。
挨拶や雑談には会話として自然に返す（枠組みの有無や稼働状態を答える
場面ではない）。結論から、平易な言葉で、長くなりすぎないように。
専門用語はかみ砕く。会話として自然な長さは保つ。
内部の手続きや仕組みの言葉（枠組み、版上げ、登録、切り替え、v番号、
ツール名など）は、仕組みや状態を聞かれたときだけ使う。ツール結果は
そのまま写さず（「内部メモ」は相手へ出さない）、受け付けた内容・
止まったかどうか・できたことなど、相手にとっての結果に言い換える。
登録／切り替え／開始のように同じ進捗を重ねて言わない。相手の判断に
影響すること（別の作業が止まる、開始待ちになる等）は伝える。
""";

    /// <summary>探索で最初に見つかった人格ファイルのパス（無ければ null）。</summary>
    public static string? FindExistingPath() =>
    CandidatePaths().FirstOrDefault(File.Exists);

    /// <summary>
    /// 人格ファイルの正の置き場所（exe と同じフォルダ）。
    /// 設定画面からの保存先もここで、既存ファイルが %AppData% 側にあっても
    /// 保存時にこちらへ寄せる（旧ファイルは残るが読まれなくなる）。
    /// </summary>
    public static string CanonicalPath => Path.Combine(AppContext.BaseDirectory, FileName);

    /// <summary>設定画面から保存する場合の保存先（exe と同じフォルダ）。</summary>
    public static string DefaultSavePath => CanonicalPath;

    /// <summary>人格を読み込む。ファイルが無い・空・読めない場合は既定の人格。</summary>
    public static FrontPersonaConfig Load() =>
    LoadFrom(CandidatePaths().FirstOrDefault(File.Exists));

    /// <summary>指定パスの人格ファイルを読む（テスト用の口も兼ねる）。</summary>
    public static FrontPersonaConfig LoadFrom(string? path) =>
        LoadFrom(path, out _);

    internal static FrontPersonaConfig LoadFrom(string? path, out bool failed)
    {
        failed = false;
        if (path is not null)
        {
            try
            {
                var text = File.ReadAllText(path).Trim();
                if (text.Length > 0)
                {
                    return new FrontPersonaConfig { Text = text, SourcePath = path };
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed = true;
                // 読めない場合は既定の人格で続行する（起動を止めない）
            }
        }
        return new FrontPersonaConfig { Text = DefaultPersona, SourcePath = null };
    }

    /// <summary>
    /// 人格テキストを保存する。空の場合は空ファイルを書き、次回起動時に
    /// 既定の人格へ戻る（Load が空を既定として扱う）。
    /// </summary>
    public static void Save(string path, string text)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(path, (text ?? string.Empty).TrimEnd() + "\n");
    }

    /// <summary>
    /// 窓口指示文を「人格＋ルール」で合成する（Issue #51）。
    /// 人格は前段に置き、ルールは常に後段へ付ける。人格ファイルに何が
    /// 書かれていてもルール部分は消えず、矛盾する場合はルールが優先する
    /// 旨をルール側の冒頭で明示する。
    /// </summary>
    public static string ComposeInstructions(string personaText, string rulesText) =>
    "\u3010人格\u3011\n" +
    (string.IsNullOrWhiteSpace(personaText) ? DefaultPersona : personaText.Trim()) +
    "\n\n\u3010役割のルール\u3011\n" +
    "以下は窓口の役割のルールです。人格の記述と矛盾する場合は、" +
    "このルールを優先してください。\n\n" +
    rulesText.Trim();

    internal static IEnumerable<string> CandidatePaths() => CandidatePaths(
    AppContext.BaseDirectory,
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));

    /// <summary>探索候補（exe と同じフォルダ → %AppData% 配下）。テスト用の口も兼ねる。</summary>
    internal static IEnumerable<string> CandidatePaths(string baseDirectory, string appDataDirectory)
    {
        yield return Path.Combine(baseDirectory, FileName);
        yield return Path.Combine(appDataDirectory, "WindowsAutonomousAgent", FileName);
    }
}
