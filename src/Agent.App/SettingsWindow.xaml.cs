using System.ComponentModel;
using Agent.Core.Settings;

namespace Agent.App;

/// <summary>
/// 設定専用の別画面（Issue #52）。左にカテゴリツリー、右に設定項目を並べる。
/// 保存しても反映は再起動後（設定は起動時に1回だけ読む）。
/// </summary>
public partial class SettingsWindow : System.Windows.Window
{
    private readonly AgentSettings _settings;
    private readonly SettingsEditor _editor;
    private readonly string _runnerName;
    private readonly Func<IReadOnlyList<string>> _toolLines;
    private readonly Action<string> _reportStatus;

    // 「現在の設定」表示を一度でも組み立てられたか（失敗時に前回値か未読み込みかを分ける）
    private bool _settingsLoadedOnce;

    // 対象フォルダ編集（folders.json の生項目。保存しても反映は再起動後）
    private readonly System.Collections.ObjectModel.ObservableCollection<FolderEditItem>
        _folderEditItems = new();

    public SettingsWindow(
        AgentSettings settings,
        string runnerName,
        Func<IReadOnlyList<string>> toolLines,
        Action<string> reportStatus)
    {
        InitializeComponent();
        _settings = settings;
        _editor = new SettingsEditor(settings);
        _runnerName = runnerName;
        _toolLines = toolLines;
        _reportStatus = reportStatus;

        // XAML の読み込み中はツリーより後にあるパネルがまだ生成されていない。
        CurrentCategory.IsSelected = true;
        ShowCategory(CurrentCategory.Tag as string);
        CategoryTree.SelectedItemChanged += CategoryTree_SelectedItemChanged;

        InitializeFolderEditor();
        InitializePersonaEditor();
        InitializeToolEditor();
        // 初期表示の組み立てに失敗しても画面自体は開き、理由を表示する
        TryRefreshCurrentSettings();
    }

    /// <summary>「現在の設定」表示を組み立て直す（ツール検証の完了後などに呼ぶ）。</summary>
    private void RefreshCurrentSettings()
    {
        SettingsReportText.Text = SettingsReport.Build(
            _settings, _runnerName, _toolLines());
    }

    private void CategoryTree_SelectedItemChanged(
        object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        ShowCategory((e.NewValue as System.Windows.Controls.TreeViewItem)?.Tag as string);
    }

    private void ShowCategory(string? tag)
    {
        if (CurrentPanel is null || FoldersPanel is null || PersonaPanel is null)
        {
            return;
        }
        CurrentPanel.Visibility = tag == "current"
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        FoldersPanel.Visibility = tag == "folders"
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        ToolsPanel.Visibility = tag == "tools"
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        PersonaPanel.Visibility = tag == "persona"
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
    }

    // ===== 現在の設定 =====

    private void SettingsRefreshButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (TryRefreshCurrentSettings())
        {
            _reportStatus("状態: 設定表示を再読み込みしました（設定ファイルの変更反映は再起動後）");
        }
    }

    public bool TryRefreshCurrentSettings()
    {
        try
        {
            RefreshCurrentSettings();
            _settingsLoadedOnce = true;
            // 再読み込みに成功したらエラー表示を消し、回復したことが分かる形にする
            SettingsErrorText.Text = string.Empty;
            SettingsErrorText.Visibility = System.Windows.Visibility.Collapsed;
            return true;
        }
        catch (Exception ex)
        {
            var logPath = DiagnosticLog.Write("設定表示の更新", ex, _settings.LogDirectory);
            var logNote = logPath is null
                ? "診断ログを保存できませんでした。"
                : $"診断ログ: {logPath}";
            var staleNote = _settingsLoadedOnce
                ? "表示は前回値のままです。"
                : "まだ設定表示を読み込めていません。";
            // メイン画面のステータスだけでは前回値であることが伝わらないため、
            // 設定画面内にも更新失敗と診断ログの保存可否を表示する（Issue #66）
            SettingsErrorText.Text =
                $"設定表示を更新できませんでした。{staleNote}" +
                $"{ex.GetBaseException().Message} {logNote}";
            SettingsErrorText.Visibility = System.Windows.Visibility.Visible;
            _reportStatus(
                $"状態: 設定表示を更新できませんでした - {ex.GetBaseException().Message}（{logNote}）");
            return false;
        }
    }

    private void OpenDotEnvButton_Click(object sender, System.Windows.RoutedEventArgs e) =>
        OpenConfigFile(DotEnv.SourcePath, ".env");

    private void OpenFoldersJsonButton_Click(object sender, System.Windows.RoutedEventArgs e) =>
        OpenConfigFile(WorkFolders.FindExistingPath(), "folders.json");

    private void OpenPersonaButton_Click(object sender, System.Windows.RoutedEventArgs e) =>
        OpenConfigFile(FrontPersona.FindExistingPath(), "persona.md");

    /// <summary>設定ファイルを既定のエディタで開く。無ければその旨を表示する。</summary>
    private void OpenConfigFile(string? path, string displayName)
    {
        if (path is null || !System.IO.File.Exists(path))
        {
            _reportStatus(
                $"状態: {displayName} が見つかりません（探索順は exe と同じフォルダ → %AppData%\\WindowsAutonomousAgent\\）");
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            _reportStatus($"状態: {displayName} を開けませんでした - {ex.Message}");
        }
    }

    // ===== 対象フォルダ =====

    /// <summary>対象フォルダ編集の編集行1件（folders.json の生パス＋mode）。</summary>
    private sealed class FolderEditItem : INotifyPropertyChanged
    {
        private WorkFolderMode _mode;

        public FolderEditItem(string path, WorkFolderMode mode)
        {
            Path = path;
            _mode = mode;
        }

        public string Path { get; }

        public WorkFolderMode Mode
        {
            get => _mode;
            set
            {
                _mode = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Display)));
            }
        }

        public string Display =>
            $"{Path}（{(Mode == WorkFolderMode.ReadWrite ? "読み書き" : "読み取りのみ")}）";

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>
    /// 対象フォルダ編集の初期値。folders.json があればその生項目、
    /// 無ければ現在の作業ルート1件（保存すると folders.json 化される）。
    /// </summary>
    private void InitializeFolderEditor()
    {
        FolderEditList.ItemsSource = _folderEditItems;
        var folders = _editor.LoadFoldersForEditing();
        foreach (var entry in folders.Entries)
        {
            _folderEditItems.Add(new FolderEditItem(entry.Path, entry.Mode));
        }
        if (folders.ReadFailed)
        {
            FolderEditStatusText.Text = $"{folders.SourcePath} を読み込めませんでした。";
        }
        else if (folders.SourcePath is { } sourcePath)
        {
            FolderEditStatusText.Text = string.Equals(
                    sourcePath, _editor.FoldersPath, StringComparison.OrdinalIgnoreCase)
                ? $"保存先: {sourcePath}（exe と同じフォルダ）。保存しても反映は再起動後です。"
                : $"現在読んでいるのは {sourcePath} ですが、保存先は exe と同じフォルダの " +
                  $"{_editor.FoldersPath} です（保存後はそちらが優先され、" +
                  "旧ファイルは読まれなくなります）。反映は再起動後です。";
        }
        else
        {
            FolderEditStatusText.Text =
                "folders.json はまだありません。保存すると " +
                $"{_editor.FoldersPath} に作成され、反映は再起動後です。";
        }
    }

    private void FolderBrowseButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "対象フォルダを選択",
        };
        if (dialog.ShowDialog(this) == true)
        {
            FolderPathBox.Text = dialog.FolderName;
        }
    }

    private void FolderAddButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var path = FolderPathBox.Text.Trim();
        if (path.Length == 0)
        {
            FolderEditStatusText.Text = "追加するフォルダのパスを入力してください。";
            return;
        }
        var mode = FolderModeCombo.SelectedItem is System.Windows.Controls.ComboBoxItem
        { Tag: "readwrite" }
            ? WorkFolderMode.ReadWrite
            : WorkFolderMode.ReadOnly;
        _folderEditItems.Add(new FolderEditItem(path, mode));
        FolderPathBox.Text = string.Empty;
        FolderEditStatusText.Text =
            "追加しました。保存するまでは folders.json に反映されません。";
    }

    private void FolderToggleModeButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (FolderEditList.SelectedItem is FolderEditItem item)
        {
            item.Mode = item.Mode == WorkFolderMode.ReadWrite
                ? WorkFolderMode.ReadOnly
                : WorkFolderMode.ReadWrite;
        }
    }

    private void FolderRemoveButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (FolderEditList.SelectedItem is FolderEditItem item)
        {
            _folderEditItems.Remove(item);
        }
    }

    /// <summary>
    /// 対象フォルダ一覧を folders.json へ保存する。保存先は常に exe と
    /// 同じフォルダ（既存ファイルが %AppData% 側にあってもこちらへ寄せる。
    /// 探索で exe 側が優先されるため、旧ファイルは残っても読まれない）。
    /// 存在確認の警告があれば確認を挟み、反映は再起動後である旨を表示する。
    /// </summary>
    private void FolderSaveButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var entries = _folderEditItems
            .Select(item => new WorkFolderEntry(item.Path, item.Mode))
            .ToList();
        var warnings = WorkFolders.ValidateEntries(entries);
        if (warnings.Count > 0)
        {
            var answer = System.Windows.MessageBox.Show(
                this,
                "次の警告があります。このまま保存しますか？\n\n" +
                string.Join("\n", warnings.Select(warning => $"- {warning}")),
                "folders.json の保存",
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning);
            if (answer != System.Windows.MessageBoxResult.Yes)
            {
                FolderEditStatusText.Text = "保存を取りやめました。";
                return;
            }
        }
        try
        {
            var savePath = _editor.FoldersPath;
            _editor.SaveFolders(entries);
            FolderEditStatusText.Text =
                $"保存しました: {savePath}。反映は再起動後です" +
                (warnings.Count > 0 ? $"（警告 {warnings.Count} 件あり）" : string.Empty);
            _reportStatus("状態: folders.json を保存しました（反映は再起動後）");
        }
        catch (Exception ex)
        {
            FolderEditStatusText.Text = $"保存に失敗しました: {ex.Message}";
        }
    }

    // ===== 人格 =====

    /// <summary>
    /// 人格編集の初期値。persona.md があればその内容、無ければ既定の人格
    /// （保存すると persona.md 化される）。
    /// </summary>
    private void InitializePersonaEditor()
    {
        // 起動時に保持した人格ではなく、ファイルを読み直す。保存して設定画面を
        // 閉じ、再び開いたときに保存済みの内容が見えるようにするため
        // （実行中の人格への反映は従来どおり再起動後）。
        var persona = _editor.LoadPersonaForEditing();
        PersonaTextBox.Text = persona.Text;
        if (persona.ReadFailed)
        {
            PersonaStatusText.Text = $"{persona.SourcePath} を読み込めませんでした（既定の人格を表示中）。";
            return;
        }
        PersonaStatusText.Text = persona.SourcePath is { } sourcePath
            ? string.Equals(
                    sourcePath, _editor.PersonaPath, StringComparison.OrdinalIgnoreCase)
                ? $"保存先: {sourcePath}（exe と同じフォルダ）。保存しても反映は再起動後です。"
                : $"現在読んでいるのは {sourcePath} ですが、保存先は exe と同じフォルダの " +
                  $"{_editor.PersonaPath} です（保存後はそちらが優先され、" +
                  "旧ファイルは読まれなくなります）。反映は再起動後です。"
            : "persona.md はまだありません（既定の人格を表示中）。保存すると " +
              $"{_editor.PersonaPath} に作成され、反映は再起動後です。";
    }

    private void PersonaResetButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        PersonaTextBox.Text = FrontPersona.DefaultPersona;
        PersonaStatusText.Text =
            "既定の人格に戻しました。保存するまでは persona.md に反映されません。";
    }

    /// <summary>
    /// 人格を persona.md へ保存する。保存先は常に exe と同じフォルダ。
    /// 空で保存した場合は次回起動時に既定の人格へ戻る。反映は再起動後。
    /// </summary>
    private void PersonaSaveButton_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            var savePath = _editor.PersonaPath;
            _editor.SavePersona(PersonaTextBox.Text);
            PersonaStatusText.Text = string.IsNullOrWhiteSpace(PersonaTextBox.Text)
                ? $"保存しました: {savePath}（空のため、再起動後は既定の人格で動きます）。"
                : $"保存しました: {savePath}。反映は再起動後です。";
            _reportStatus("状態: persona.md を保存しました（反映は再起動後）");
        }
        catch (Exception ex)
        {
            PersonaStatusText.Text = $"保存に失敗しました: {ex.Message}";
        }
    }

    // ===== ツール =====

    private void InitializeToolEditor()
    {
        var tools = _editor.LoadToolsForEditing();
        if (tools.ReadFailed)
        {
            ToolsPanel.IsEnabled = false;
            ToolEditStatusText.Text = $"{tools.SourcePath} を読み込めませんでした。ファイルを確認して設定を開き直してください。";
            return;
        }

        foreach (var item in tools.Entries)
            ToolEditList.Items.Add(item);
        if (ToolEditList.Items.Count > 0)
            ToolEditList.SelectedIndex = 0;

        var source = tools.SourcePath switch
        {
            null => "tools.json はまだありません。「追加」で登録できます。",
            var path when path != _editor.ToolsPath => $"読み込み元: {path}（保存後は保存先を優先）。",
            _ => "",
        };
        ToolEditStatusText.Text = $"{source}保存先: {_editor.ToolsPath}";
    }

    private void ToolSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e) =>
        ToolFields.ScrollToTop();

    private void ToolAdd_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var item = new ToolEditItem();
        ToolEditList.Items.Add(item);
        ToolEditList.SelectedItem = item;
        ToolEditList.ScrollIntoView(item);
        ToolIdBox.Focus();
    }

    private void ToolRemove_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        int index = ToolEditList.SelectedIndex;
        if (index < 0)
            return;
        ToolEditList.Items.RemoveAt(index);
        ToolEditList.SelectedIndex = Math.Min(index, ToolEditList.Items.Count - 1);
    }

    private void ToolBrowse_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Filter = "実行ファイル (*.exe)|*.exe|すべてのファイル|*.*" };
        if (dialog.ShowDialog(this) == true)
            ToolPathBox.SetCurrentValue(System.Windows.Controls.TextBox.TextProperty, dialog.FileName);
    }

    private void ToolSave_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        try
        {
            _editor.SaveTools(ToolEditList.Items.Cast<ToolEditItem>());
            ToolEditStatusText.Text = $"保存しました: {_editor.ToolsPath}。反映は再起動後です。";
            _reportStatus("状態: tools.json を保存しました（反映は再起動後）");
        }
        catch (Exception ex)
        {
            ToolEditStatusText.Text = $"保存できませんでした。{ex.Message}";
        }
    }
}
