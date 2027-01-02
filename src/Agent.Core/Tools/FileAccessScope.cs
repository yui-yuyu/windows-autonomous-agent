using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Agent.Core.Tools;

/// <summary>操作終了まで各階層を保持し、ファイルは検査したハンドルで操作する。</summary>
internal sealed class FileAccessScope : IDisposable
{
    private readonly Stack<SafeFileHandle> _directories = new();

    public void Dispose()
    {
        while (_directories.TryPop(out var handle))
        {
            handle.Dispose();
        }
    }

    public static void EnsureDirectory(string path)
    {
        using var scope = new FileAccessScope();
        scope.DirectoryPath(path, create: true);
    }

    public string DirectoryPath(string path, bool create = false) =>
        DirectoryPath(path, create, renameParent: null);

    private string DirectoryPath(string path, bool create, string? renameParent)
    {
        var root = Path.GetPathRoot(path)!;
        var current = root;
        foreach (var name in path[root.Length..].Split(Path.DirectorySeparatorChar,
                     StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(current, name);
            // 改名時に Windows が移動先の親を FILE_WRITE_DATA で再オープンする。
            // 移動元の祖先としても保持する場合を含め、この親だけ書き込みを共有する。
            // 削除は共有せず、保持中のディレクトリの改名・削除を引き続き防ぐ。
            var handle = OperatingSystem.IsWindows() && next.Equals(renameParent, StringComparison.OrdinalIgnoreCase)
                ? OpenWindows(next, directory: true, create, FileAccess.Read, share: FileShare.ReadWrite)
                : Open(next, directory: true, create, FileAccess.Read);
            _directories.Push(handle);
            // Linux では次の名前解決も保持中のディレクトリを基準にする。
            current = OperatingSystem.IsLinux()
                ? $"/proc/self/fd/{handle.DangerousGetHandle()}"
                : next;
        }
        return current;
    }

    public FileStream OpenFile(string path, FileAccess access, bool createNew = false)
    {
        var name = Path.GetFileName(path);
        if (name.Length == 0)
        {
            throw Denied(path);
        }
        var create = access == FileAccess.Write;
        var parent = DirectoryPath(Path.GetDirectoryName(path)!, create);
        var handle = Open(Path.Combine(parent, name), directory: false, create, access, createNew);
        try
        {
            return new FileStream(handle, access);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static InvalidOperationException Denied(string path) =>
        new($"安全にアクセスできないパスです: {path}");

    private static SafeFileHandle Open(string path, bool directory, bool create, FileAccess access, bool createNew = false)
    {
        if (OperatingSystem.IsWindows())
        {
            return OpenWindows(path, directory, create, access, createNew);
        }
        if (OperatingSystem.IsLinux())
        {
            return OpenLinux(path, directory, create, access, createNew);
        }
        throw new PlatformNotSupportedException();
    }

    private static Exception Failure(string path, bool directory, int error) => error switch
    {
        2 or 3 when directory => new DirectoryNotFoundException($"フォルダが存在しません: {path}"),
        2 => new FileNotFoundException(null, path),
        _ => new IOException(path, new Win32Exception(error))
    };

    internal sealed record FileState(ulong Volume, ulong Id, long Modified, uint Nanoseconds,
        long Length, string Digest)
    {
        public static FileState Capture(FileStream file)
        {
            var handle = file.SafeFileHandle;
            var digest = Convert.ToHexString(SHA256.HashData(file));
            file.Position = 0;
            if (OperatingSystem.IsWindows())
            {
                if (!GetFileInformationByHandle(handle, out var info))
                    throw new IOException("ファイル情報を取得できません。");
                return new(info.Volume, info.Index, info.Modified, 0, file.Length, digest);
            }
            const int emptyPath = 0x1000;
            const uint inodeAndMtime = 0x100 | 0x40;
            if (statx(handle, "", emptyPath, inodeAndMtime, out var stat) != 0
                || (stat.Mask & inodeAndMtime) != inodeAndMtime)
                throw new IOException("ファイル情報を取得できません。");
            return new(stat.Device, stat.Inode, stat.Modified, stat.Nanoseconds, file.Length, digest);
        }

        public void Verify(FileStream file)
        {
            if (this != Capture(file))
                throw new IOException("承認待ちの間にファイルが変更されたため中断しました。");
        }
    }

    internal sealed record TransferState(FileState Source, FileState? Destination);

    // 承認待ちの間はハンドルを占有しない。実行時には改めて検査する。
    public static TransferState? ValidateTransfer(string source, string destination, bool requireApproval, bool move)
    {
        using var scope = new FileAccessScope();
        using var input = scope.OpenFile(source, FileAccess.Read);
        var original = requireApproval ? FileState.Capture(input) : null;
        FileState? existing = null;
        if (Path.GetFileName(destination).Length == 0)
            throw Denied(destination);
        if (OperatingSystem.IsWindows()) ValidateWindowsName(destination);
        try
        {
            using var target = scope.OpenFile(destination, FileAccess.Read);
            if (move) throw new IOException($"移動先が既に存在します: {destination}");
            if (requireApproval) existing = FileState.Capture(target);
        }
        catch (IOException error) when (error is DirectoryNotFoundException or FileNotFoundException)
        {
            // 未作成の保存先は承認後に作成する。
        }
        return original is null ? null : new(original, existing);
    }

    public void MoveFile(string source, string destination, FileState? expected)
    {
        var renameParent = Path.GetDirectoryName(destination)!;
        var parent = DirectoryPath(Path.GetDirectoryName(source)!, create: false, renameParent);
        var from = Path.Combine(parent, Path.GetFileName(source));
        var name = Path.GetFileName(destination);
        if (OperatingSystem.IsWindows())
        {
            ValidateWindowsName(destination);
            using var handle = OpenWindows(from, false, false, FileAccess.Read, rename: true);
            using var stream = new FileStream(handle, FileAccess.Read);
            expected?.Verify(stream);
            DirectoryPath(renameParent, create: true, renameParent);
            // FILE_RENAME_INFO: ReplaceIfExists=false, RootDirectory=NULL, 絶対パス。
            var bytes = Encoding.Unicode.GetBytes(destination);
            int lengthOffset = 2 * IntPtr.Size;
            var info = new byte[lengthOffset + sizeof(int) + bytes.Length + 4];
            BitConverter.TryWriteBytes(info.AsSpan(lengthOffset), bytes.Length);
            bytes.CopyTo(info, lengthOffset + sizeof(int));
            const int fileRenameInfo = 3;
            if (!SetFileInformationByHandle(handle, fileRenameInfo, info, (uint)info.Length))
                throw Failure(destination, false, Marshal.GetLastPInvokeError());
            return;
        }

        using var input = Open(from, false, false, FileAccess.Read);
        using var sourceStream = new FileStream(input, FileAccess.Read);
        expected?.Verify(sourceStream);
        var to = Path.Combine(DirectoryPath(renameParent, create: true), name);
        const int currentDirectory = -100, noReplace = 1;
        if (renameat2(currentDirectory, from, currentDirectory, to, noReplace) != 0)
            throw Failure(destination, false, Marshal.GetLastPInvokeError());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] info, uint size);

    [DllImport("libc", SetLastError = true)]
    private static extern int renameat2(int oldDir, string source, int newDir, string destination, int flags);

    private static void ValidateWindowsName(string path)
    {
        var name = Path.GetFileName(path);
        if (name.EndsWith('.') || name.EndsWith(' ') || name.Contains(':'))
        {
            throw Denied(path);
        }
    }

    // Windows では祖先の削除を共有せず、最終要素も再解析せずに開く。
    private static SafeFileHandle OpenWindows(string path, bool directory, bool create, FileAccess access, bool createNew = false,
        bool rename = false, FileShare share = FileShare.Read)
    {
        ValidateWindowsName(path);
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        const uint genericRead = 0x80000000, genericWrite = 0x40000000;
        // 属性参照だけでは Windows の共有チェックに参加しない。
        // 一覧取得権限を要求せず、走査権限で保持中の改名・削除を防ぐ。
        const uint readAttributes = 0x80, traverse = 0x20;
        uint rights = directory ? readAttributes | traverse : access switch
        {
            FileAccess.Read => genericRead,
            FileAccess.Write => genericWrite | readAttributes,
            _ => genericRead | genericWrite
        };
        const uint delete = 0x10000;
        if (rename) rights |= delete;
        SafeFileHandle Acquire() => CreateFileW(path, rights, share, 0,
            createNew ? FileMode.CreateNew : create && !directory ? FileMode.OpenOrCreate : FileMode.Open,
            openReparsePoint | backupSemantics, 0);

        var handle = Acquire();
        if (handle.IsInvalid && directory && create && Marshal.GetLastPInvokeError() is 2 or 3)
        {
            handle.Dispose();
            if (!CreateDirectoryW(path, 0) && Marshal.GetLastPInvokeError() != 183)
            {
                throw Failure(path, directory, Marshal.GetLastPInvokeError());
            }
            handle = Acquire();
        }
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (error is 5 or 267)
            {
                throw Denied(path);
            }
            throw Failure(path, directory, error);
        }
        try
        {
            if (!GetFileInformationByHandle(handle, out var info)
                || (info.Attributes & FileAttributes.ReparsePoint) != 0
                || info.Attributes.HasFlag(FileAttributes.Directory) != directory
                || (!directory && info.Links != 1))
            {
                throw Denied(path);
            }
            var final = new StringBuilder(path.Length + 16);
            var length = GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
            var expected = path.StartsWith(@"\\") ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
            if (length == 0 || length >= final.Capacity ||
                !expected.Equals(final.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                throw Denied(path);
            }
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct HandleInfo
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(20)] public long Modified;
        [FieldOffset(28)] public uint Volume;
        [FieldOffset(40)] public uint Links;
        [FieldOffset(44)] public ulong Index;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint rights, FileShare share,
        nint security, FileMode mode, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, nint security);

    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path,
        uint size, uint flags);

    private static SafeFileHandle OpenLinux(string path, bool directory, bool create, FileAccess access, bool createNew = false)
    {
        const int noFollow = 0x20000, closeOnExec = 0x80000, nonBlock = 0x800, pathOnly = 0x200000;
        const int createFile = 0x40, emptyPath = 0x1000;
        const int readOnly = 0, writeOnly = 1, readWrite = 2;
        var mode = access switch
        {
            FileAccess.Read => readOnly,
            FileAccess.Write => writeOnly,
            _ => readWrite
        };
        var flags = noFollow | closeOnExec | (directory ? pathOnly : nonBlock | mode);
        if (create && !directory)
        {
            const int exclusive = 0x80;
            flags |= createFile | (createNew ? exclusive : 0);
        }
        var fd = open(path, flags, 0x1b6);
        if (fd < 0 && create && directory && Marshal.GetLastPInvokeError() == 2)
        {
            if (mkdir(path, 0x1ff) < 0 && Marshal.GetLastPInvokeError() != 17)
            {
                throw Failure(path, directory, Marshal.GetLastPInvokeError());
            }
            fd = open(path, flags, 0x1b6);
        }
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 40 or 21)
            {
                throw Denied(path);
            }
            throw Failure(path, directory, error);
        }
        var handle = new SafeFileHandle(fd, ownsHandle: true);
        const uint typeAndLinks = 5;
        if (statx(handle, "", emptyPath, typeAndLinks, out var info) != 0
            || (info.Mask & typeAndLinks) != typeAndLinks
            || (info.Mode & 0xf000) != (directory ? 0x4000 : 0x8000)
            || (!directory && info.Links != 1))
        {
            handle.Dispose();
            throw Denied(path);
        }
        return handle;
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxInfo
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Links;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(112)] public long Modified;
        [FieldOffset(120)] public uint Nanoseconds;
        [FieldOffset(136)] public ulong Device;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int open(string path, int flags, uint mode);

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir(string path, uint mode);

    [DllImport("libc")]
    private static extern int statx(SafeFileHandle fd, string path, int flags, uint mask, out StatxInfo info);
}
