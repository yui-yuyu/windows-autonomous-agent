using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Agent.Core.Tools;

internal static class ProcessExecutor
{
    internal static async Task<CliToolResult> RunAsync(
        string toolId, string path, IReadOnlyList<string> arguments, string? workingDirectory,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        var startInfo = CreateStartInfo(path, workingDirectory);
        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        process.Start();

        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var output = ReadOutputAsync(stdout, deadline.Token);
        var error = ReadOutputAsync(stderr, deadline.Token);
        var exit = process.WaitForExitAsync();
        var completion = Task.WhenAll(exit, output, error);
        try
        {
            // 親が終了しても子孫が出力パイプを保持する場合がある。
            await completion.WaitAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }

            // 取消済みのトークンで後始末を中断しない。
            try { await completion.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            cancellationToken.ThrowIfCancellationRequested();
            return new CliToolResult(toolId, null,
                output.IsCompletedSuccessfully ? await output : string.Empty,
                error.IsCompletedSuccessfully ? await error : string.Empty,
                true, stopwatch.Elapsed);
        }

        return new CliToolResult(toolId, process.ExitCode, await output, await error, false, stopwatch.Elapsed);
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || reader.BaseStream is not FileStream { IsAsync: false } pipe)
            return await reader.ReadToEndAsync(token).ConfigureAwait(false);

        // Windows の同期パイプは開始済みの Read をトークンで中断できない。
        // 書き手が残っても EOF を待ち続けないよう、到着済みの分だけ読む。
        var handle = pipe.SafeFileHandle;
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!PeekNamedPipe(handle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == 109) break; // ERROR_BROKEN_PIPE
                throw new System.ComponentModel.Win32Exception(error);
            }
            if (available == 0)
            {
                await Task.Delay(10, token).ConfigureAwait(false);
                continue;
            }
            var count = pipe.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            bytes.Write(buffer, 0, count);
        }
        bytes.Position = 0;
        using var decoded = new StreamReader(bytes, reader.CurrentEncoding);
        return await decoded.ReadToEndAsync(token).ConfigureAwait(false);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PeekNamedPipe(SafeFileHandle pipe, IntPtr buffer, int size,
        IntPtr read, out uint available, IntPtr remaining);

    /// <summary>
    /// 子プロセスの起動情報を作る。標準出力／標準エラーは UTF-8 で読むことを明示する。
    /// 未指定だと Windows ではコンソールのコードページ（日本語環境では CP932）で
    /// 解釈され、UTF-8 を出すツール（xleak 等の Rust 製ツール）の日本語が文字化けする。
    /// 引数は ArgumentList 経由で Unicode のまま渡るため、日本語ファイル名は化けない。
    /// </summary>
    private static ProcessStartInfo CreateStartInfo(string fileName, string? workingDirectory)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workingDirectory is not null)
        {
            // 相対パスはこのフォルダ基準で解決される（アプリの CWD は継承しない）
            startInfo.WorkingDirectory = workingDirectory;
        }
        return startInfo;
    }
}
