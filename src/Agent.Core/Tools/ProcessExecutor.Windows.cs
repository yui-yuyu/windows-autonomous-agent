using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Agent.Core.Tools;

internal static partial class ProcessExecutor
{
    private static OwnedProcess StartWindows(string path, IReadOnlyList<string> arguments, string? directory)
    {
        var job = CreateJobObjectW(0, null);
        if (job.IsInvalid) throw new Win32Exception();
        AnonymousPipeServerStream? stdout = null, stderr = null;
        Process? process = null;
        try
        {
            stdout = new(PipeDirection.In, HandleInheritability.Inheritable);
            stderr = new(PipeDirection.In, HandleInheritability.Inheritable);
            var native = CreateSuspended(path, arguments, directory,
                stdout.ClientSafePipeHandle.DangerousGetHandle(), stderr.ClientSafePipeHandle.DangerousGetHandle());
            using var child = new SafeProcessHandle(native.Process, true);
            using var thread = new SafeWaitHandle(native.Thread, true);
            try
            {
                stdout.DisposeLocalCopyOfClientHandle();
                stderr.DisposeLocalCopyOfClientHandle();
                // 子孫を生成できるようになる前に所属させる。失敗時は再開しない。
                if (!AssignProcessToJobObject(job, child)) throw new Win32Exception();
                process = Process.GetProcessById(native.Id);
                _ = process.SafeHandle; // 即時終了でも終了コードを取得できるよう保持する。
                var owned = new OwnedProcess(process, new(stdout, Encoding.UTF8), new(stderr, Encoding.UTF8), job);
                if (ResumeThread(thread) == uint.MaxValue) throw new Win32Exception();
                return owned;
            }
            catch
            {
                TerminateProcess(child, 1);
                throw;
            }
        }
        catch
        {
            process?.Dispose();
            stdout?.Dispose();
            stderr?.Dispose();
            job.Dispose();
            throw;
        }
    }

    private static async Task StopJobAsync(SafeFileHandle job)
    {
        if (!TerminateJobObject(job, 1)) throw new Win32Exception();
        const int basicAccountingInformation = 1;
        while (true)
        {
            if (!QueryInformationJobObject(job, basicAccountingInformation, out var info,
                    Marshal.SizeOf<Accounting>(), 0)) throw new Win32Exception();
            if (info.ActiveProcesses == 0) return;
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    private static ProcessInfo CreateSuspended(string path, IReadOnlyList<string> arguments,
        string? directory, nint output, nint error)
    {
        var command = new StringBuilder().Append('"').Append(path.Trim('"')).Append('"');
        foreach (var arg in arguments)
            AppendArgument(command, arg);

        // 並行起動する別の CLI のパイプを継承すると、互いに EOF を待つことになる。
        const int handleList = 0x20002, useStdHandles = 0x100;
        const int suspended = 4, noWindow = 0x08000000, extendedStartupInfo = 0x80000;
        // テストホスト等の標準入力は継承不可の場合がある。
        using var stdin = DuplicateInput();
        var input = stdin?.DangerousGetHandle() ?? 0;
        nint[] handles = input == 0 ? [output, error] : [output, error, input];
        var pinned = GCHandle.Alloc(handles, GCHandleType.Pinned);
        nint size = 0;
        InitializeProcThreadAttributeList(0, 1, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        try
        {
            if (!InitializeProcThreadAttributeList(list, 1, 0, ref size)) throw new Win32Exception();
            try
            {
                if (!UpdateProcThreadAttribute(list, 0, handleList, pinned.AddrOfPinnedObject(),
                        handles.Length * IntPtr.Size, 0, 0)) throw new Win32Exception();
                var startup = new StartupInfoEx
                {
                    Size = Marshal.SizeOf<StartupInfoEx>(), Flags = useStdHandles,
                    Input = input, Output = output, Error = error, Attributes = list
                };
                if (!CreateProcessW(null, command, 0, 0, true, suspended | noWindow | extendedStartupInfo,
                        0, directory, ref startup, out var result)) throw new Win32Exception();
                return result;
            }
            finally { DeleteProcThreadAttributeList(list); }
        }
        finally
        {
            Marshal.FreeHGlobal(list);
            pinned.Free();
        }
    }

    private static SafeFileHandle? DuplicateInput()
    {
        var input = GetStdHandle(-10);
        if (input == 0 || input == -1) return null;
        const int currentProcess = -1, sameAccess = 2;
        if (!DuplicateHandle(currentProcess, input, currentProcess, out var copy, 0, true, sameAccess))
            throw new Win32Exception();
        return copy;
    }

    // CreateProcessW の単一コマンド行に引数の境界を保存する（Windows CRT 規則）。
    private static void AppendArgument(StringBuilder command, string arg)
    {
        command.Append(' ');
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
        {
            command.Append(arg);
            return;
        }
        command.Append('"');
        var slashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\') { slashes++; continue; }
            command.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        command.Append('\\', slashes * 2).Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, ReservedSize;
        public nint ReservedBytes, Input, Output, Error, Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint Process, Thread;
        public int Id, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Accounting
    {
        public long User, Kernel, PeriodUser, PeriodKernel;
        public uint Faults, Total, ActiveProcesses, Terminated;
    }

    private const string Kernel = "kernel32.dll";
    [DllImport(Kernel, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint security, string? name);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint code);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int kind, out Accounting info, int size, nint length);
    [DllImport(Kernel, SetLastError = true)]
    private static extern uint ResumeThread(SafeWaitHandle thread);
    [DllImport(Kernel)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint code);
    [DllImport(Kernel)]
    private static extern nint GetStdHandle(int kind);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool DuplicateHandle(nint source, nint handle, nint target, out SafeFileHandle copy,
        uint access, bool inherit, int options);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(nint list, int count, int flags, ref nint size);
    [DllImport(Kernel, SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(nint list, int flags, nint key, nint value, nint size, nint previous, nint length);
    [DllImport(Kernel)]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport(Kernel, CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateProcessW(string? application, StringBuilder command, nint processSecurity,
        nint threadSecurity, bool inherit, int flags, nint environment, string? directory,
        ref StartupInfoEx startup, out ProcessInfo process);
}
