using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

#pragma warning disable SYSLIB1054, CA5392 // Static DllImport is the AOT-safe, BCL-only option for these POSIX calls.

namespace Respect.CommandLine;

internal static partial class ConfinedFile
{
    private const int UnixReadOnly = 0;
    private const int UnixWriteOnly = 1;
    private const int GetFileStatusFlags = 3;
    private const int SetFileStatusFlags = 4;

    private const uint UnixTempMode = 0x180; // 0600
    private const uint UnixDirectoryMode = 0x1ED; // 0755

    private const int AtEmptyPath = 0x1000;
    private const uint StatxType = 0x1;
    private const uint StatxMode = 0x2;
    private const uint StatxSize = 0x200;
    private const int FileTypeMask = 0xF000;
    private const int RegularFileType = 0x8000;

    private const int ErrorNoEntry = 2;
    private const int ErrorExists = 17;

    private static readonly int UnixCreate = OperatingSystem.IsMacOS() ? 0x200 : 0x40;
    private static readonly int UnixExclusive = OperatingSystem.IsMacOS() ? 0x800 : 0x80;
    private static readonly bool LinuxArmFlags =
        RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64;

    private static readonly int UnixNoFollow = OperatingSystem.IsMacOS()
        ? 0x100
        : LinuxArmFlags ? 0x8000 : 0x20000;
    private static readonly int UnixNonBlocking = OperatingSystem.IsMacOS() ? 0x4 : 0x800;
    private static readonly int UnixCloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;
    private static readonly int UnixDirectory = OperatingSystem.IsMacOS()
        ? 0x100000
        : LinuxArmFlags ? 0x4000 : 0x10000;
    private static readonly int UnixNoControllingTerminal = OperatingSystem.IsMacOS() ? 0x20000 : 0x100;

    private static FileStream? TryOpenReadUnix(
        string root,
        string[] parts,
        long maxBytes,
        out long length)
    {
        length = 0;

        if (!TryOpenParentUnix(root, parts, createParents: false, out int rootFd, out int directoryFd))
        {
            return null;
        }

        try
        {
            int fd = OpenAt(
                directoryFd,
                parts[^1],
                UnixReadOnly | UnixNoFollow | UnixNonBlocking | UnixCloseOnExec | UnixNoControllingTerminal,
                0);

            if (fd < 0)
            {
                return null;
            }

            bool transferred = false;
            try
            {
                if (!TryStatUnix(fd, out int mode, out long size))
                {
                    return null;
                }

                if ((mode & FileTypeMask) != RegularFileType || size < 0 || size > maxBytes)
                {
                    return null;
                }

                // Open non-blocking so a FIFO cannot stall completion. Once this exact descriptor
                // is known to be a regular file, restore positional reads: .NET 11 treats
                // O_NONBLOCK as a sequential stream, losing the seek past the snapshot header.
                int flags = Fcntl(fd, GetFileStatusFlags, 0);
                if (flags < 0 || !TrySetFileStatusFlags(fd, flags & ~UnixNonBlocking))
                {
                    return null;
                }

                SafeFileHandle handle;
                try
                {
                    handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                }
                catch
                {
                    return null;
                }

                transferred = true;

                try
                {
                    var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
                    length = size;
                    return stream;
                }
                catch
                {
                    handle.Dispose();
                    throw;
                }
            }
            finally
            {
                if (!transferred)
                {
                    CloseFd(fd);
                }
            }
        }
        finally
        {
            CloseDirectoryChain(rootFd, directoryFd);
        }
    }

    private static bool WriteAtomicUnix(
        string root,
        string[] parts,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        UnixFileMode? unixMode,
        bool replace,
        bool createParents,
        Func<bool>? beforePublish)
    {
        if (!TryOpenParentUnix(root, parts, createParents, out int rootFd, out int directoryFd))
        {
            return false;
        }

        try
        {
            string finalName = parts[^1];
            string? tempName = null;
            int fd = -1;

            for (int attempt = 0; attempt < TempAttempts; attempt++)
            {
                string candidate = ".respect-" + Guid.NewGuid().ToString("N") + ".tmp";
                int opened = OpenAt(
                    directoryFd,
                    candidate,
                    UnixWriteOnly | UnixCreate | UnixExclusive | UnixNoFollow | UnixCloseOnExec | UnixNoControllingTerminal,
                    UnixTempMode);

                if (opened >= 0)
                {
                    fd = opened;
                    tempName = candidate;
                    break;
                }

                if (Marshal.GetLastPInvokeError() != ErrorExists)
                {
                    return false;
                }
            }

            if (fd < 0 || tempName is null)
            {
                return false;
            }

            string temp = tempName;
            SafeFileHandle? handle = null;
            bool ownsFd = true;
            bool published = false;

            try
            {
                handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                ownsFd = false;

                WriteAllSpans(handle, first, second, third);

                int rawFd = checked((int)handle.DangerousGetHandle());

                if (unixMode is { } requestedMode && FChmod(rawFd, (uint)requestedMode & 0xFFFu) != 0)
                {
                    return false;
                }

                if (FSync(rawFd) != 0)
                {
                    return false;
                }

                handle.Dispose();
                handle = null;

                if (!(beforePublish?.Invoke() ?? true))
                {
                    return false;
                }

                if (replace)
                {
                    if (RenameAt(directoryFd, temp, directoryFd, finalName) != 0)
                    {
                        return false;
                    }

                    published = true;
                    _ = FSync(directoryFd);
                }
                else
                {
                    if (LinkAt(directoryFd, temp, directoryFd, finalName, 0) != 0)
                    {
                        return false;
                    }

                    published = true;
                    _ = UnlinkAt(directoryFd, temp, 0);
                    _ = FSync(directoryFd);
                }

                return true;
            }
            finally
            {
                handle?.Dispose();

                if (ownsFd)
                {
                    CloseFd(fd);
                }

                if (!published || !replace)
                {
                    _ = UnlinkAt(directoryFd, temp, 0);
                    _ = FSync(directoryFd);
                }
            }
        }
        finally
        {
            CloseDirectoryChain(rootFd, directoryFd);
        }
    }

    private static bool DeleteUnix(string root, string[] parts, bool createParents)
    {
        if (!TryOpenParentUnix(root, parts, createParents, out int rootFd, out int directoryFd))
        {
            return false;
        }

        try
        {
            if (UnlinkAt(directoryFd, parts[^1], 0) != 0)
            {
                return false;
            }

            _ = FSync(directoryFd);
            return true;
        }
        finally
        {
            CloseDirectoryChain(rootFd, directoryFd);
        }
    }

    private static bool TryOpenParentUnix(
        string root,
        string[] parts,
        bool createParents,
        out int rootFd,
        out int directoryFd)
    {
        rootFd = Open(
            root,
            UnixReadOnly | UnixDirectory | UnixCloseOnExec | UnixNoControllingTerminal,
            0);

        if (rootFd < 0)
        {
            directoryFd = -1;
            return false;
        }

        int current = rootFd;
        int parentCount = parts.Length - 1;

        for (int index = 0; index < parentCount; index++)
        {
            string component = parts[index];
            int next = OpenAt(
                current,
                component,
                UnixReadOnly | UnixDirectory | UnixNoFollow | UnixCloseOnExec | UnixNoControllingTerminal,
                0);

            if (next < 0 && createParents && Marshal.GetLastPInvokeError() == ErrorNoEntry)
            {
                if (MkdirAt(current, component, UnixDirectoryMode) != 0
                    && Marshal.GetLastPInvokeError() != ErrorExists)
                {
                    CloseDirectoryChain(rootFd, current);
                    directoryFd = -1;
                    return false;
                }

                next = OpenAt(
                    current,
                    component,
                    UnixReadOnly | UnixDirectory | UnixNoFollow | UnixCloseOnExec | UnixNoControllingTerminal,
                    0);
            }

            if (next < 0)
            {
                CloseDirectoryChain(rootFd, current);
                directoryFd = -1;
                return false;
            }

            if (current != rootFd)
            {
                CloseFd(current);
            }

            current = next;
        }

        directoryFd = current;
        return true;
    }

    private static bool TryStatUnix(int fd, out int mode, out long size)
    {
        mode = 0;
        size = 0;

        if (OperatingSystem.IsLinux())
        {
            if (Statx(fd, string.Empty, AtEmptyPath, StatxType | StatxMode | StatxSize, out LinuxStatx stat) != 0)
            {
                return false;
            }

            if ((stat.Mask & StatxType) == 0 || stat.Size > long.MaxValue)
            {
                return false;
            }

            mode = stat.Mode;
            size = (long)stat.Size;
            return true;
        }

        if (FStat(fd, out MacStat nativeStat) != 0)
        {
            return false;
        }

        mode = nativeStat.Mode;
        size = nativeStat.Size;
        return true;
    }

    private static bool TrySetFileStatusFlags(int fd, int flags)
    {
        // Darwin arm64 passes variadic arguments on the stack, after the eight argument registers.
        return OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64
            ? FcntlDarwinArm64(fd, SetFileStatusFlags, 0, 0, 0, 0, 0, 0, flags) == 0
            : Fcntl(fd, SetFileStatusFlags, flags) == 0;
    }

    private static void CloseDirectoryChain(int rootFd, int directoryFd)
    {
        if (directoryFd != rootFd)
        {
            CloseFd(directoryFd);
        }

        CloseFd(rootFd);
    }

    private static void CloseFd(int fd)
    {
        if (fd >= 0)
        {
            _ = Close(fd);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)]
        public uint Mask;

        [FieldOffset(28)]
        public ushort Mode;

        [FieldOffset(40)]
        public ulong Size;
    }

    // Darwin's 64-bit struct stat; Mode is at 4 and Size at 96.
    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacStat
    {
        [FieldOffset(4)]
        public ushort Mode;

        [FieldOffset(96)]
        public long Size;
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mode);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int Fcntl(int fd, int command, int flags);

    [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int FcntlDarwinArm64(
        int fd, int command, int x2, int x3, int x4, int x5, int x6, int x7, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int fd);

    [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
    private static extern int MkdirAt(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        uint mode);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int RenameAt(
        int olddirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath,
        int newdirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath);

    [DllImport("libc", EntryPoint = "linkat", SetLastError = true)]
    private static extern int LinkAt(
        int olddirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string oldpath,
        int newdirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string newpath,
        int flags);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags);

    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int FChmod(int fd, uint mode);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int FSync(int fd);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(
        int dirfd,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        uint mask,
        out LinuxStatx buffer);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStat(int fd, out MacStat buffer);
}
