using System.Runtime.InteropServices;
using System.Text;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Respect.CommandLine.Completion.Tests")]

namespace Respect.CommandLine;

/// <summary>
/// Performs file operations relative to a trusted, existing root directory without following
/// symlinks or reparse points inside it.
/// </summary>
/// <remarks>
/// Paths are validated lexically before any system call. On Linux and macOS every component is
/// opened relative to an anchored directory file descriptor with no-follow flags, and reads verify
/// the opened descriptor's type and size before exposing a stream. Windows uses relative
/// <c>NtCreateFile</c> calls against a root directory handle and rejects reparse points. Other
/// platforms fail closed (reads miss, writes and deletes return <see langword="false"/>) rather
/// than falling back to path-based checks that remain subject to TOCTOU races.
/// </remarks>
internal static partial class ConfinedFile
{
    private const int MaxRelativeComponentBytes = 255;
    private const int TempAttempts = 16;

    /// <summary>Opens a regular file under <paramref name="root"/> for reading without following links.</summary>
    /// <param name="root">A trusted, rooted directory that must already exist.</param>
    /// <param name="relative">A slash-separated relative path with no <c>.</c> or <c>..</c> components.</param>
    /// <param name="maxBytes">The largest file size accepted.</param>
    /// <param name="length">The verified file length on success; otherwise zero.</param>
    /// <returns>An open stream positioned at the start of the file, or <see langword="null"/>.</returns>
    public static FileStream? TryOpenRead(string root, string relative, long maxBytes, out long length)
    {
        length = 0;

        if (maxBytes < 0 || !TryValidate(root, relative, out string rootPath, out string[] parts))
        {
            return null;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryOpenReadWindows(rootPath, parts, maxBytes, out length);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return TryOpenReadUnix(rootPath, parts, maxBytes, out length);
            }

            return null;
        }
        catch (Exception exception) when (IsUnavailable(exception) || exception is IOException or UnauthorizedAccessException)
        {
            length = 0;
            return null;
        }
    }

    /// <summary>Atomically writes one byte sequence to a file under <paramref name="root"/>.</summary>
    /// <param name="root">A trusted, rooted directory that must already exist.</param>
    /// <param name="relative">A slash-separated relative path.</param>
    /// <param name="span">The bytes to write.</param>
    /// <param name="unixMode">The final Unix permission bits, or <see langword="null"/> to leave 0600 on Unix.</param>
    /// <param name="replace">Whether to replace an existing entry atomically.</param>
    /// <param name="createParents">Whether missing relative parent directories may be created.</param>
    /// <param name="beforePublish">An optional hook run after the temporary file is durable and before publication.</param>
    /// <returns>Whether the entry was published.</returns>
    public static bool WriteAtomic(
        string root,
        string relative,
        ReadOnlySpan<byte> span,
        UnixFileMode? unixMode = null,
        bool replace = true,
        bool createParents = false,
        Func<bool>? beforePublish = null)
        => WriteAtomic(
            root,
            relative,
            span,
            default,
            unixMode,
            replace,
            createParents,
            beforePublish);

    /// <summary>Atomically writes two byte sequences to a file under <paramref name="root"/>.</summary>
    /// <param name="root">A trusted, rooted directory that must already exist.</param>
    /// <param name="relative">A slash-separated relative path.</param>
    /// <param name="first">The first bytes to write.</param>
    /// <param name="second">The bytes written immediately after <paramref name="first"/>.</param>
    /// <param name="unixMode">The final Unix permission bits, or <see langword="null"/> to leave 0600 on Unix.</param>
    /// <param name="replace">Whether to replace an existing entry atomically.</param>
    /// <param name="createParents">Whether missing relative parent directories may be created.</param>
    /// <param name="beforePublish">An optional hook run after the temporary file is durable and before publication.</param>
    /// <returns>Whether the entry was published.</returns>
    public static bool WriteAtomic(
        string root,
        string relative,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        UnixFileMode? unixMode,
        bool replace = true,
        bool createParents = false,
        Func<bool>? beforePublish = null)
        => WriteAtomicCore(
            root,
            relative,
            first,
            second,
            default,
            unixMode,
            replace,
            createParents,
            beforePublish);

    /// <summary>Atomically writes three byte sequences to a file under <paramref name="root"/>.</summary>
    /// <param name="root">A trusted, rooted directory that must already exist.</param>
    /// <param name="relative">A slash-separated relative path.</param>
    /// <param name="first">The first bytes to write.</param>
    /// <param name="second">The bytes written after <paramref name="first"/>.</param>
    /// <param name="third">The bytes written after <paramref name="second"/>.</param>
    /// <param name="unixMode">The final Unix permission bits, or <see langword="null"/> to leave 0600 on Unix.</param>
    /// <param name="replace">Whether to replace an existing entry atomically.</param>
    /// <param name="createParents">Whether missing relative parent directories may be created.</param>
    /// <param name="beforePublish">An optional hook run after the temporary file is durable and before publication.</param>
    /// <returns>Whether the entry was published.</returns>
    internal static bool WriteAtomic(
        string root,
        string relative,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        UnixFileMode? unixMode,
        bool replace = true,
        bool createParents = false,
        Func<bool>? beforePublish = null)
        => WriteAtomicCore(
            root,
            relative,
            first,
            second,
            third,
            unixMode,
            replace,
            createParents,
            beforePublish);

    /// <summary>Deletes one entry under <paramref name="root"/> without following a final link.</summary>
    /// <param name="root">A trusted, rooted directory that must already exist.</param>
    /// <param name="relative">A slash-separated relative path.</param>
    /// <param name="createParents">Whether missing relative parent directories may be created first.</param>
    /// <returns>Whether an entry was removed.</returns>
    public static bool Delete(string root, string relative, bool createParents = false)
    {
        if (!TryValidate(root, relative, out string rootPath, out string[] parts))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return DeleteWindows(rootPath, parts, createParents);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return DeleteUnix(rootPath, parts, createParents);
            }

            return false;
        }
        catch (Exception exception) when (IsUnavailable(exception) || exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool WriteAtomicCore(
        string root,
        string relative,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        UnixFileMode? unixMode,
        bool replace,
        bool createParents,
        Func<bool>? beforePublish)
    {
        if (!TryValidate(root, relative, out string rootPath, out string[] parts))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WriteAtomicWindows(rootPath, parts, first, second, third, replace, createParents, beforePublish);
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return WriteAtomicUnix(rootPath, parts, first, second, third, unixMode, replace, createParents, beforePublish);
            }

            return false;
        }
        catch (Exception exception) when (IsUnavailable(exception) || exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryValidate(string root, string relative, out string rootPath, out string[] parts)
    {
        rootPath = string.Empty;
        parts = [];

        if (string.IsNullOrEmpty(root) || root.Contains('\0') || string.IsNullOrEmpty(relative))
        {
            return false;
        }

        if (!TrySplitRelative(relative, out parts))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(root))
            {
                return false;
            }

            rootPath = Path.GetFullPath(root);
            return rootPath.Length > 0;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException)
        {
            rootPath = string.Empty;
            parts = [];
            return false;
        }
    }

    private static bool TrySplitRelative(string relative, out string[] parts)
    {
        parts = [];

        if (relative[0] == '/' || relative.Contains('\\'))
        {
            return false;
        }

        foreach (char character in relative)
        {
            if (character < ' ' || character == '\x7f')
            {
                return false;
            }
        }

        string[] segments = relative.Split('/');
        List<string> accepted = new(segments.Length);

        foreach (string segment in segments)
        {
            if (segment.Length == 0 || segment == "." || segment == "..")
            {
                return false;
            }

            if (OperatingSystem.IsWindows())
            {
                if (segment.Length > MaxRelativeComponentBytes || !IsValidWindowsName(segment))
                {
                    return false;
                }
            }
            else if (Encoding.UTF8.GetByteCount(segment) > MaxRelativeComponentBytes)
            {
                return false;
            }

            accepted.Add(segment);
        }

        if (accepted.Count == 0)
        {
            return false;
        }

        parts = [.. accepted];
        return true;
    }

    private static bool IsValidWindowsName(string name)
    {
        if (name.Length == 0 || name[^1] is '.' or ' ')
        {
            return false;
        }

        foreach (char character in name)
        {
            if (character == ':' || character is '<' or '>' or '"' or '|' or '?' or '*')
            {
                return false;
            }
        }

        int dot = name.IndexOf('.');
        string stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ', '.');

        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && stem[3] is >= '1' and <= '9')
        {
            return false;
        }

        return true;
    }

    private static bool IsUnavailable(Exception exception)
        => exception is DllNotFoundException
            or EntryPointNotFoundException
            or MarshalDirectiveException
            or PlatformNotSupportedException
            or NotSupportedException;

    private static void WriteAllSpans(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third)
    {
        long offset = 0;
        WriteSpan(handle, first, ref offset);
        WriteSpan(handle, second, ref offset);
        WriteSpan(handle, third, ref offset);
    }

    private static void WriteSpan(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        ReadOnlySpan<byte> data,
        ref long offset)
    {
        if (data.IsEmpty)
        {
            return;
        }

        RandomAccess.Write(handle, data, offset);
        offset += data.Length;
    }

}
