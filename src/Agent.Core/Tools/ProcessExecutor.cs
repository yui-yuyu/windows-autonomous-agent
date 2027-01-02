using System.IO.Pipes;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Agent.Core.Tools;

internal static partial class ProcessExecutor
{
    // CancelAfter の最大待機時間は uint.MaxValue - 1 ミリ秒。整数秒に切り捨てる。
    internal const int MaxTimeoutSeconds = (int)((uint.MaxValue - 1) / 1000);

    internal static async Task<CliToolResult> RunAsync(
        string toolId, string path, IReadOnlyList<string> arguments, string? workingDirectory,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var stopwatch = Stopwatch.StartNew();
        cancellationToken.ThrowIfCancellationRequested();
        using var group = OperatingSystem.IsWindows()
            ? StartWindows(path, arguments, workingDirectory)
            : StartUnix(path, arguments, workingDirectory);
        var process = group.Process;

        var stdout = group.Output;
        var stderr = group.Error;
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
            await group.StopAsync().ConfigureAwait(false);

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
        if (!OperatingSystem.IsWindows() || reader.BaseStream is not AnonymousPipeServerStream pipe)
            return await reader.ReadToEndAsync(token).ConfigureAwait(false);

        // Windows の同期パイプは開始済みの Read をトークンで中断できない。
        // 書き手が残っても EOF を待ち続けないよう、到着済みの分だけ読む。
        var handle = pipe.SafePipeHandle;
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
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, int size,
        IntPtr read, out uint available, IntPtr remaining);

    private sealed class OwnedProcess(Process process, StreamReader output, StreamReader error,
        SafeFileHandle? job = null) : IDisposable
    {
        public Process Process => process;
        public StreamReader Output => output;
        public StreamReader Error => error;

        public async Task StopAsync()
        {
            if (job != null)
            {
                await StopJobAsync(job).ConfigureAwait(false);
                return;
            }

            // setsid の実行前に取消された場合も、先にリーダーを止めてから群を停止する。
            try { process.Kill(entireProcessTree: !OperatingSystem.IsLinux()); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (OperatingSystem.IsLinux())
                await StopLinuxGroupAsync(process.Id).ConfigureAwait(false);
        }

        public void Dispose()
        {
            output.Dispose();
            error.Dispose();
            process.Dispose();
            job?.Dispose();
        }
    }

    private static OwnedProcess StartUnix(string path, IReadOnlyList<string> arguments, string? directory)
    {
        var info = new ProcessStartInfo
        {
            FileName = path,
            WorkingDirectory = directory ?? string.Empty,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsLinux())
        {
            // シェルを介さず、対象が最初の子を生成する前に独立したセッションを作る。
            info.FileName = "/usr/bin/setsid";
            info.ArgumentList.Add("--");
            info.ArgumentList.Add(path);
        }
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        var process = Process.Start(info)!;
        return new OwnedProcess(process, process.StandardOutput, process.StandardError);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);

    private static async Task StopLinuxGroupAsync(int id)
    {
        const int sigkill = 9, esrch = 3;
        for (var attempt = 1; ; attempt++)
        {
            if (kill(-id, sigkill) != 0)
            {
                if (Marshal.GetLastPInvokeError() == esrch) return;
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            }
            // PID 1 が孤児を回収しないコンテナでは、終了済みでも群が消えない。
            if (attempt % 10 == 0 && OnlyZombiesRemain(id)) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static bool OnlyZombiesRemain(int groupId)
    {
        var found = false;
        foreach (var directory in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(directory), out _)) continue;
            try
            {
                // /proc/<pid>/stat の comm は空白や括弧を含み得る。直後は state, ppid, pgrp。
                var stat = File.ReadAllText(Path.Combine(directory, "stat"));
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ', 4);
                if (fields.Length < 3 || !int.TryParse(fields[2], out var group) || group != groupId)
                    continue;
                if (fields[0] != "Z") return false;
                found = true;
            }
            catch (IOException) { } // 列挙中に終了した
            catch (UnauthorizedAccessException) { }
        }
        return found;
    }
}
