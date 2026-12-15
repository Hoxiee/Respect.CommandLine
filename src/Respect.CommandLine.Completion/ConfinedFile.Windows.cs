using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

#pragma warning disable SYSLIB1054 // Static DllImport is the AOT-safe, BCL-only option for these Win32/NT calls.

namespace Respect.CommandLine;

internal static partial class ConfinedFile
{
    private const uint FileReadData = 0x1;
    private const uint FileWriteData = 0x2;
    private const uint FileListDirectory = 0x1;
    private const uint FileAddFile = 0x2;
    private const uint FileAddSubdirectory = 0x4;
    private const uint FileTraverse = 0x20;
    private const uint FileDeleteChild = 0x40;
    private const uint FileReadAttributes = 0x80;
    private const uint FileWriteAttributes = 0x100;
    private const uint DeleteAccess = 0x10000;
    private const uint ReadControl = 0x20000;
    private const uint SynchronizeAccess = 0x100000;

    private const uint ShareRead = 0x1;
    private const uint ShareWrite = 0x2;
    private const uint ShareDelete = 0x4;
    private const uint ShareAll = ShareRead | ShareWrite | ShareDelete;

    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;

    private const uint FileDirectoryFile = 0x1;
    private const uint FileSynchronousIoNonAlert = 0x20;
    private const uint FileNonDirectoryFile = 0x40;
    private const uint FileOpenReparsePoint = 0x00200000;

    private const uint FileOpen = 0x1;
    private const uint FileCreate = 0x2;

    private const uint FileAttributeDirectory = 0x10;
    private const uint FileAttributeNormal = 0x80;
    private const uint FileAttributeReparsePoint = 0x400;

    private const uint ObjCaseInsensitive = 0x40;

    private const uint FileTypeDisk = 0x1;

    private const int FileRenameInformation = 10;
    private const int FileDispositionInfo = 4;

    private const int StatusNoSuchFile = unchecked((int)0xC000000F);
    private const int StatusObjectNameNotFound = unchecked((int)0xC0000034);
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int StatusObjectPathNotFound = unchecked((int)0xC000003A);

    private const uint DirectoryReadAccess =
        FileListDirectory | FileTraverse | FileReadAttributes | SynchronizeAccess;

    private const uint DirectoryWriteAccess =
        DirectoryReadAccess | FileAddFile | FileAddSubdirectory | FileDeleteChild | FileWriteAttributes;

    private static FileStream? TryOpenReadWindows(
        string root,
        string[] parts,
        long maxBytes,
        out long length)
    {
        length = 0;

        using WindowsDirectoryChain? chain = OpenParentWindows(root, parts, createParents: false, write: false);
        if (chain is null)
        {
            return null;
        }

        IntPtr raw = IntPtr.Zero;
        int status = CreateRelative(
            chain.Current.DangerousGetHandle(),
            parts[^1],
            FileReadData | FileReadAttributes | SynchronizeAccess,
            ShareRead | ShareDelete,
            FileOpen,
            FileNonDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            FileAttributeNormal,
            out raw);

        if (status < 0)
        {
            return null;
        }

        var handle = new SafeFileHandle(raw, ownsHandle: true);
        bool transferred = false;

        try
        {
            if (GetFileType(handle) != FileTypeDisk)
            {
                return null;
            }

            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)
                || (info.FileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
            {
                return null;
            }

            long size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            if (size < 0 || size > maxBytes)
            {
                return null;
            }

            var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
            transferred = true;
            length = size;
            return stream;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            if (!transferred)
            {
                handle.Dispose();
            }
        }
    }

    private static bool WriteAtomicWindows(
        string root,
        string[] parts,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        bool replace,
        bool createParents,
        Func<bool>? beforePublish)
    {
        using WindowsDirectoryChain? chain = OpenParentWindows(root, parts, createParents, write: true);
        if (chain is null)
        {
            return false;
        }

        string? tempName = null;
        IntPtr raw = IntPtr.Zero;
        uint tempAccess =
            FileWriteData | FileReadAttributes | FileWriteAttributes | DeleteAccess | SynchronizeAccess | ReadControl;

        for (int attempt = 0; attempt < TempAttempts; attempt++)
        {
            string candidate = ".respect-" + Guid.NewGuid().ToString("N") + ".tmp";
            int status = CreateRelative(
                chain.Current.DangerousGetHandle(),
                candidate,
                tempAccess,
                0,
                FileCreate,
                FileNonDirectoryFile | FileSynchronousIoNonAlert,
                FileAttributeNormal,
                out raw);

            if (status >= 0)
            {
                tempName = candidate;
                break;
            }

            if (status != StatusObjectNameCollision)
            {
                return false;
            }
        }

        if (tempName is null || raw == IntPtr.Zero)
        {
            return false;
        }

        string temp = tempName;
        var handle = new SafeFileHandle(raw, ownsHandle: true);
        bool published = false;

        try
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)
                || (info.FileAttributes & (FileAttributeReparsePoint | FileAttributeDirectory)) != 0)
            {
                return false;
            }

            WriteAllSpans(handle, first, second, third);

            if (!FlushFileBuffers(handle))
            {
                return false;
            }

            if (!(beforePublish?.Invoke() ?? true))
            {
                return false;
            }

            if (!RenameRelative(handle, chain.Current, parts[^1], replace))
            {
                return false;
            }

            published = true;
            return true;
        }
        finally
        {
            if (!published)
            {
                _ = SetDeleteDisposition(handle);
            }

            handle.Dispose();

            if (!published)
            {
                _ = DeleteRelative(chain.Current, temp);
            }
        }
    }

    private static bool DeleteWindows(string root, string[] parts, bool createParents)
    {
        using WindowsDirectoryChain? chain = OpenParentWindows(root, parts, createParents, write: true);
        if (chain is null)
        {
            return false;
        }

        return DeleteRelative(chain.Current, parts[^1]);
    }

    private static bool DeleteRelative(SafeFileHandle parent, string name)
    {
        IntPtr raw = IntPtr.Zero;
        int status = CreateRelative(
            parent.DangerousGetHandle(),
            name,
            DeleteAccess | SynchronizeAccess | FileReadAttributes,
            ShareAll,
            FileOpen,
            FileNonDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert,
            FileAttributeNormal,
            out raw);

        if (status < 0)
        {
            return false;
        }

        var handle = new SafeFileHandle(raw, ownsHandle: true);

        try
        {
            if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)
                || (info.FileAttributes & FileAttributeDirectory) != 0)
            {
                return false;
            }

            return SetDeleteDisposition(handle);
        }
        finally
        {
            handle.Dispose();
        }
    }

    private static bool SetDeleteDisposition(SafeFileHandle handle)
    {
        IntPtr buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, 0, 1);
            return SetFileInformationByHandle(handle, FileDispositionInfo, buffer, 1);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static WindowsDirectoryChain? OpenParentWindows(
        string root,
        string[] parts,
        bool createParents,
        bool write)
    {
        SafeFileHandle? rootHandle = OpenRootWindows(root, write);
        if (rootHandle is null)
        {
            return null;
        }

        SafeFileHandle current = rootHandle;
        int parentCount = parts.Length - 1;

        for (int index = 0; index < parentCount; index++)
        {
            SafeFileHandle? next = OpenRelativeDirectory(current, parts[index], write, createParents);
            if (next is null)
            {
                if (!ReferenceEquals(current, rootHandle))
                {
                    current.Dispose();
                }

                rootHandle.Dispose();
                return null;
            }

            if (!ReferenceEquals(current, rootHandle))
            {
                current.Dispose();
            }

            current = next;
        }

        return new WindowsDirectoryChain(rootHandle, current);
    }

    private static SafeFileHandle? OpenRootWindows(string root, bool write)
    {
        SafeFileHandle handle = CreateFileW(
            root,
            write ? DirectoryWriteAccess : DirectoryReadAccess,
            ShareAll,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }

        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)
            || (info.FileAttributes & FileAttributeDirectory) == 0)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    private static SafeFileHandle? OpenRelativeDirectory(
        SafeFileHandle parent,
        string name,
        bool write,
        bool createParents)
    {
        uint access = write ? DirectoryWriteAccess : DirectoryReadAccess;
        uint openOptions = FileDirectoryFile | FileOpenReparsePoint | FileSynchronousIoNonAlert;
        uint createOptions = FileDirectoryFile | FileSynchronousIoNonAlert;
        IntPtr raw = IntPtr.Zero;

        int status = CreateRelative(
            parent.DangerousGetHandle(),
            name,
            access,
            ShareAll,
            FileOpen,
            openOptions,
            FileAttributeNormal,
            out raw);

        if (status < 0 && createParents && IsNotFound(status))
        {
            status = CreateRelative(
                parent.DangerousGetHandle(),
                name,
                access,
                ShareAll,
                FileCreate,
                createOptions,
                FileAttributeNormal,
                out raw);

            if (status == StatusObjectNameCollision)
            {
                status = CreateRelative(
                    parent.DangerousGetHandle(),
                    name,
                    access,
                    ShareAll,
                    FileOpen,
                    openOptions,
                    FileAttributeNormal,
                    out raw);
            }
        }

        if (status < 0)
        {
            return null;
        }

        var handle = new SafeFileHandle(raw, ownsHandle: true);

        if (!GetFileInformationByHandle(handle, out ByHandleFileInformation info)
            || (info.FileAttributes & FileAttributeReparsePoint) != 0
            || (info.FileAttributes & FileAttributeDirectory) == 0)
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    private static bool RenameRelative(
        SafeFileHandle fileHandle,
        SafeFileHandle parentDirectory,
        string newName,
        bool replace)
    {
        int headerSize = IntPtr.Size == 8 ? 20 : 12;
        int rootOffset = IntPtr.Size == 8 ? 8 : 4;
        int lengthOffset = IntPtr.Size == 8 ? 16 : 8;
        byte[] nameBytes = Encoding.Unicode.GetBytes(newName);
        int bufferSize = headerSize + nameBytes.Length + 2;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);

        try
        {
            // FILE_RENAME_INFORMATION starts with a four-byte union (ReplaceIfExists / Flags),
            // followed by RootDirectory, FileNameLength, and the UTF-16 file name. SetFileInformationByHandle
            // rejects a non-null RootDirectory with ERROR_INVALID_PARAMETER on Windows; the native
            // NtSetInformationFile call renames relative to the anchored parent handle directly.
            Marshal.WriteInt32(buffer, 0, replace ? 1 : 0);
            Marshal.WriteIntPtr(buffer, rootOffset, parentDirectory.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, headerSize), nameBytes.Length);
            Marshal.WriteInt16(buffer, headerSize + nameBytes.Length, 0);

            return NtSetInformationFile(
                fileHandle.DangerousGetHandle(),
                out _,
                buffer,
                (uint)bufferSize,
                FileRenameInformation) >= 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static int CreateRelative(
        IntPtr rootDirectory,
        string name,
        uint desiredAccess,
        uint shareAccess,
        uint disposition,
        uint options,
        uint attributes,
        out IntPtr handle)
    {
        handle = IntPtr.Zero;
        IntPtr nameBuffer = Marshal.StringToHGlobalUni(name);
        IntPtr unicodeStringBuffer = IntPtr.Zero;

        try
        {
            unicodeStringBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
            var unicodeString = new UnicodeString
            {
                Length = checked((ushort)(name.Length * 2)),
                MaximumLength = checked((ushort)((name.Length + 1) * 2)),
                Buffer = nameBuffer,
            };

            Marshal.StructureToPtr<UnicodeString>(unicodeString, unicodeStringBuffer, false);

            var objectAttributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = rootDirectory,
                ObjectName = unicodeStringBuffer,
                Attributes = ObjCaseInsensitive,
            };

            long allocationSize = 0;
            return NtCreateFile(
                out handle,
                desiredAccess,
                ref objectAttributes,
                out _,
                ref allocationSize,
                attributes,
                shareAccess,
                disposition,
                options,
                IntPtr.Zero,
                0);
        }
        finally
        {
            if (unicodeStringBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(unicodeStringBuffer);
            }

            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    private static bool IsNotFound(int status)
        => status is StatusNoSuchFile or StatusObjectNameNotFound or StatusObjectPathNotFound;

    private sealed class WindowsDirectoryChain(SafeFileHandle root, SafeFileHandle current) : IDisposable
    {
        private readonly SafeFileHandle _root = root;
        private readonly SafeFileHandle _current = current;

        public SafeFileHandle Current => _current;

        public void Dispose()
        {
            if (!ReferenceEquals(_current, _root))
            {
                _current.Dispose();
            }

            _root.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;

        public ushort MaximumLength;

        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public uint Length;

        public IntPtr RootDirectory;

        public IntPtr ObjectName;

        public uint Attributes;

        public IntPtr SecurityDescriptor;

        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;

        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;

        public uint CreationTimeLow;

        public uint CreationTimeHigh;

        public uint LastAccessTimeLow;

        public uint LastAccessTimeHigh;

        public uint LastWriteTimeLow;

        public uint LastWriteTimeHigh;

        public uint VolumeSerialNumber;

        public uint FileSizeHigh;

        public uint FileSizeLow;

        public uint NumberOfLinks;

        public uint FileIndexHigh;

        public uint FileIndexLow;
    }

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtSetInformationFile(
        IntPtr fileHandle,
        out IoStatusBlock ioStatusBlock,
        IntPtr fileInformation,
        uint length,
        int fileInformationClass);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int NtCreateFile(
        out IntPtr fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        ref long allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetFileType(SafeFileHandle fileHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(SafeFileHandle fileHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle fileHandle,
        int fileInformationClass,
        IntPtr fileInformation,
        uint bufferSize);
}
