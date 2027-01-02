#if WINDOWS
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using Agent.Core.Settings;

namespace Agent.App.Tests;

/// <summary>
/// SettingsWindow の初期化順（Issue #66）と表示更新エラーの発生・回復を固定する
/// Windows 専用スモークテスト。WPF のため STA スレッドで実行する。
/// </summary>
public sealed class SettingsWindowSmokeTests
{
    [Fact]
    public void OpensOnCurrentCategorySwitchesCategoriesAndReopensAfterClose()
    {
        RunOnSta(() =>
        {
            var window = CreateWindow();
            window.Show();
            try
            {
                // 初期カテゴリは「現在の設定」で、対応パネルだけが表示される
                Assert.True(window.CurrentCategory.IsSelected);
                Assert.Equal(Visibility.Visible, window.CurrentPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.FoldersPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.PersonaPanel.Visibility);

                SelectCategory(window, "folders");
                Assert.Equal(Visibility.Collapsed, window.CurrentPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.FoldersPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.PersonaPanel.Visibility);

                SelectCategory(window, "persona");
                Assert.Equal(Visibility.Collapsed, window.CurrentPanel.Visibility);
                Assert.Equal(Visibility.Collapsed, window.FoldersPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.PersonaPanel.Visibility);

                SelectCategory(window, "tools");
                Assert.Equal(Visibility.Collapsed, window.PersonaPanel.Visibility);
                Assert.Equal(Visibility.Visible, window.ToolsPanel.Visibility);

                SelectCategory(window, "current");
                Assert.Equal(Visibility.Visible, window.CurrentPanel.Visibility);
            }
            finally
            {
                window.Close();
            }

            // 閉じて再生成しても同じく開ける
            var reopened = CreateWindow();
            reopened.Show();
            try
            {
                Assert.True(reopened.CurrentCategory.IsSelected);
                Assert.Equal(Visibility.Visible, reopened.CurrentPanel.Visibility);
            }
            finally
            {
                reopened.Close();
            }
        });
    }

    [Fact]
    public void RefreshFailureShowsErrorInWindowAndSuccessClearsIt()
    {
        RunOnSta(() =>
        {
            var fail = true;
            var statuses = new List<string>();
            var window = CreateWindow(
                toolLines: () => fail
                    ? throw new InvalidOperationException("テスト用の更新失敗")
                    : new[] { "tool: ok" },
                reportStatus: statuses.Add);
            window.Show();
            try
            {
                // 初期表示の組み立てに失敗しても画面は開き、エラーが画面内に出る
                Assert.Equal(Visibility.Visible, window.SettingsErrorText.Visibility);
                Assert.Contains("更新できませんでした", window.SettingsErrorText.Text);
                Assert.Contains("診断ログ", window.SettingsErrorText.Text);
                Assert.Contains(statuses, s => s.Contains("診断ログ"));

                // 再読み込みに成功したらエラー表示が消える（回復）
                fail = false;
                Assert.True(window.TryRefreshCurrentSettings());
                Assert.Equal(Visibility.Collapsed, window.SettingsErrorText.Visibility);
                Assert.Equal(string.Empty, window.SettingsErrorText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void DiagnosticLogWriteReturnsPathOnSuccessAndNullOnFailure()
    {
        var directory = Path.Combine(
            Path.GetTempPath(), "agent-app-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = DiagnosticLog.Write(
                "テスト", new InvalidOperationException("テスト例外"), directory);
            Assert.NotNull(path);
            Assert.True(File.Exists(path));

            // 保存先が既存ファイルのパスだとフォルダを作れず null を返す
            var failure = DiagnosticLog.Write(
                "テスト", new InvalidOperationException("テスト例外"), path);
            Assert.Null(failure);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    private static SettingsWindow CreateWindow(
        Func<IReadOnlyList<string>>? toolLines = null,
        Action<string>? reportStatus = null)
    {
        // 実 AppData に書かないよう診断ログ先だけ一時フォルダへ寄せる
        var settings = new AgentSettings
        {
            LogDirectory = Path.Combine(
                Path.GetTempPath(), "agent-app-tests-logs"),
        };
        return new SettingsWindow(
            settings,
            runnerName: "Dummy",
            toolLines ?? (() => new[] { "tool: ok" }),
            reportStatus ?? (_ => { }));
    }

    private static void SelectCategory(SettingsWindow window, string tag)
    {
        var item = window.CategoryTree.Items
            .OfType<TreeViewItem>()
            .Single(i => (i.Tag as string) == tag);
        item.IsSelected = true;
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
#else
namespace Agent.App.Tests;

/// <summary>非 Windows では WPF テストを実行できないため、csproj でテスト対象から外す。</summary>
public sealed class SettingsWindowSmokeTests
{
    [Fact(Skip = "WPF のスモークテストは Windows 専用（CI の windows-latest で実行）")]
    public void WindowsOnlySmokeTests()
    {
    }
}
#endif
