using System.ComponentModel;
using Agent.Core.Knowledge;

namespace Agent.Core.Tools;

[Tool("file_list",
    "ファイル一覧を返す。棚卸しに使う。",
    KnowledgeRole.Worker, KnowledgeRole.Planner,
    CatalogSummary = "ファイル一覧",
    DefaultRoles = [KnowledgeRole.Worker, KnowledgeRole.Planner])]
[ToolDescription(KnowledgeRole.Planner, "ファイル一覧を返す。成果物の棚卸しに使う。")]
internal sealed class FileListTool(FileTools files, StepRecorder? recorder)
{
    private const int MaxListEntries = 200;

    [Description("ファイル一覧を返す。主フォルダ分は相対パス、専用・対象フォルダ分は絶対パス。結果の先頭行に実際に見たフォルダの絶対パスと件数が入るので、依頼されたフォルダと違う場合はそのフォルダの件数として報告しないこと。直下のみでサブフォルダの中身は含まない。各行は「パス サイズ 更新日（yy-MM-dd）」、フォルダは末尾 / でサイズなし。")]
    public string ListFiles(
        [Description("対象ディレクトリ（主フォルダからの相対パス、または専用・対象フォルダの絶対パス。既定は主フォルダ直下）")] string relativeDirectory = ".",
        [Description("検索パターン（例: *.pdf、*.xlsx）")] string searchPattern = "*")
    {
        string Core()
        {
            var listing = files.ListDirectory(relativeDirectory, searchPattern);
            var header =
                $"{listing.Directory}（直下のみ） " +
                $"ファイル{listing.Files.Count}件 フォルダ{listing.SubdirectoryCount}件";
            if (listing.Entries.Count == 0)
            {
                return $"{header}\n（このフォルダ直下に該当項目はありません）";
            }
            var lines = listing.Entries.Take(MaxListEntries).Select(FormatEntry);
            var omitted = listing.Entries.Count - MaxListEntries;
            return header + "\n" + string.Join("\n", lines) +
                   (omitted > 0
                       ? $"\n…他{omitted}件省略（パターンで絞るかサブフォルダを指定）"
                       : string.Empty);
        }
        return recorder is null
            ? Core()
            : recorder.Record("file_list",
                StepRecorder.Summarize($"dir={relativeDirectory}, pattern={searchPattern}"),
                Core, result => result);
    }

    /// <summary>1項目を「パス サイズ 更新日」に短く整形する（追加は概ね15文字以内）。</summary>
    private static string FormatEntry(FileTools.DirectoryEntry entry)
    {
        var date = entry.Modified.ToString("yy-MM-dd");
        return entry.IsDirectory
            ? $"{entry.Path}/ {date}"
            : $"{entry.Path} {FormatSize(entry.SizeBytes ?? 0)} {date}";
    }

    /// <summary>サイズを最大4文字程度に丸める（例: 512B / 9.9K / 12K / 3.4M）。</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes}B";
        }
        var units = new[] { "K", "M", "G", "T" };
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value < 10
            ? $"{value:0.0}{units[unit]}"
            : $"{value:0}{units[unit]}";
    }
}
