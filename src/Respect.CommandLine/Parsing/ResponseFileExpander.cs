using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

#pragma warning disable SYSLIB1054, CA5392 // Static DllImport is the AOT-safe, BCL-only option for these POSIX calls.

namespace Respect.CommandLine;

/// <summary>
/// Limits and grammar for expanding <c>@file</c> response-file tokens.
/// </summary>
/// <remarks>
/// Every limit is enforced while reading, so a malformed or hostile file cannot grow memory past
/// the configured bound or recurse the process stack. Defaults are deliberately generous for real
/// command lines and strict enough that a typo cannot consume the machine.
/// </remarks>
public sealed record ResponseFileOptions
{
    private readonly int _maxDepth = 8;
    private readonly int _maxFileBytes = 1024 * 1024;
    private readonly int _maxTotalBytes = 4 * 1024 * 1024;
    private readonly int _maxTokens = CommandLineTokenizer.DefaultMaxTokens;
    private readonly int _maxDiagnostics = 16;

    /// <summary>Gets the default options: expansion on, UTF-8, comments allowed, bounded depth 8.</summary>
    public static ResponseFileOptions Default { get; } = new();

    /// <summary>Gets a value indicating whether <c>@file</c> tokens are expanded.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Gets the directory relative response-file paths resolve against, including nested
    /// <c>@file</c> references inside another response file, or <see langword="null"/> for the
    /// process's current directory.
    /// </summary>
    public string? BaseDirectory { get; init; }

    /// <summary>
    /// Gets whether a <c>#</c> at the start of a token begins a comment through the end of the
    /// line. A <c>#</c> inside a token or quote is ordinary text, and quote or comment characters
    /// can always be written as <c>"#"</c>.
    /// </summary>
    public bool AllowComments { get; init; } = true;

    /// <summary>Gets the maximum nesting depth, where a top-level <c>@file</c> is depth 1. Clamped to 1..64.</summary>
    public int MaxDepth
    {
        get => _maxDepth;
        init => _maxDepth = Math.Clamp(value, 1, 64);
    }

    /// <summary>Gets the maximum bytes read from one response file. Values below 1 are clamped to 1.</summary>
    public int MaxFileBytes
    {
        get => _maxFileBytes;
        init => _maxFileBytes = Math.Max(1, value);
    }

    /// <summary>Gets the maximum total bytes read across every response file in one expansion. Values below 1 are clamped to 1.</summary>
    public int MaxTotalBytes
    {
        get => _maxTotalBytes;
        init => _maxTotalBytes = Math.Max(1, value);
    }

    /// <summary>Gets the maximum number of tokens an expansion may emit, including original arguments. Values below 1 are clamped to 1.</summary>
    public int MaxTokens
    {
        get => _maxTokens;
        init => _maxTokens = Math.Max(1, value);
    }

    /// <summary>Gets the maximum number of response-file diagnostics reported in one expansion. Clamped to 1..256.</summary>
    public int MaxDiagnostics
    {
        get => _maxDiagnostics;
        init => _maxDiagnostics = Math.Clamp(value, 1, 256);
    }
}

/// <summary>
/// The arguments produced by response-file expansion and the diagnostics found along the way.
/// </summary>
public sealed record ResponseFileExpansion
{
    private readonly ImmutableArray<InputToken> _tokens = [];
    private readonly ImmutableArray<Diagnostic> _diagnostics = [];

    /// <summary>
    /// Gets the expanded tokens. <see cref="InputToken.Index"/> points at the original argument
    /// that produced the token: its own index for an ordinary token, or the index of the
    /// <c>@file</c> argument for tokens read from a response file.
    /// </summary>
    public ImmutableArray<InputToken> Tokens
    {
        get => _tokens;
        init => _tokens = value.OrEmpty();
    }

    /// <summary>Gets the problems found while reading response files.</summary>
    public ImmutableArray<Diagnostic> Diagnostics
    {
        get => _diagnostics;
        init => _diagnostics = value.OrEmpty();
    }

    /// <summary>Gets a value indicating whether any diagnostic is an error.</summary>
    public bool HasErrors
    {
        get
        {
            foreach (var diagnostic in _diagnostics)
            {
                if (diagnostic.Severity == DiagnosticSeverity.Error)
                {
                    return true;
                }
            }

            return false;
        }
    }
}

/// <summary>
/// Expands <c>@file</c> response-file arguments with bounded, cycle-safe reads.
/// </summary>
/// <remarks>
/// <para>
/// A token beginning with <c>@</c> names a UTF-8 response file whose arguments are inserted in
/// place before routing and parsing. A token consisting only of <c>@</c> is an ordinary argument,
/// and expansion stops after the first <c>--</c> token so <c>-- @literal</c> remains literal.
/// </para>
/// <para>
/// Expansion is deliberately safer than a naive recursive reader: every read is bounded in bytes
/// and tokens, nesting is bounded and cycle-checked, directories are rejected, malformed UTF-8
/// and unterminated quotes are diagnostics instead of exceptions, and a failure never lets the
/// command run. Response-file tokens keep the original <c>@file</c> argument index so diagnostics
/// point at the argument the user actually typed.
/// </para>
/// </remarks>
public static class ResponseFileExpander
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>
    /// Expands response-file tokens in an argument list.
    /// </summary>
    /// <param name="arguments">The raw arguments, without the program name.</param>
    /// <param name="options">The limits and grammar, or <see langword="null"/> for the defaults.</param>
    /// <returns>The expanded tokens and any diagnostics.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="arguments"/> is <see langword="null"/>.</exception>
    public static ResponseFileExpansion Expand(
        IReadOnlyList<string> arguments,
        ResponseFileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);

        var effective = options ?? ResponseFileOptions.Default;

        if (!effective.Enabled || !ContainsResponseFileToken(arguments))
        {
            return new ResponseFileExpansion
            {
                Tokens = InputToken.From(arguments),
                Diagnostics = [],
            };
        }

        return new State(effective).Run(arguments);
    }

    /// <summary>Determines whether any argument before <c>--</c> is a response-file reference.</summary>
    internal static bool ContainsResponseFileToken(IReadOnlyList<string> arguments)
    {
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];

            if (argument == "--")
            {
                return false;
            }

            if (argument is { Length: > 1 } && argument[0] == '@')
            {
                return true;
            }
        }

        return false;
    }

    private sealed class State(ResponseFileOptions options)
    {
        private const int BufferSize = 4096;
        private const int MaxDiagnosticMessageLength = 1024;

        private readonly List<InputToken> _tokens = [];
        private readonly List<Diagnostic> _diagnostics = [];
        private readonly HashSet<string> _active = new(PathComparer);
        private readonly string _baseDirectory = ResolveBaseDirectory(options.BaseDirectory);
        private int _totalBytes;
        private int _tokenCount;
        private bool _optionsEnded;
        private bool _aborted;

        internal ResponseFileExpansion Run(IReadOnlyList<string> arguments)
        {
            for (var index = 0; index < arguments.Count && !_aborted; index++)
            {
                var text = arguments[index] ?? string.Empty;

                if (_optionsEnded)
                {
                    AddToken(index, text);
                    continue;
                }

                if (text == "--")
                {
                    AddToken(index, text);
                    continue;
                }

                if (text.Length > 1 && text[0] == '@')
                {
                    ExpandFile(text[1..], sourceIndex: index, depth: 1);
                    continue;
                }

                AddToken(index, text);
            }

            return new ResponseFileExpansion
            {
                Tokens = [.. _tokens],
                Diagnostics = [.. _diagnostics],
            };
        }

        private void ExpandFile(string fileText, int sourceIndex, int depth)
        {
            if (_aborted)
            {
                return;
            }

            if (depth > options.MaxDepth)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fileText)}' exceeds the maximum nesting depth of {options.MaxDepth}; it was not read.",
                    sourceIndex);
                return;
            }

            if (!TryResolvePath(fileText, out var fullPath, out var pathError))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fileText)}' is not a valid path: {pathError}",
                    sourceIndex);
                return;
            }

            if (!_active.Add(fullPath))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' includes itself; the cycle was stopped.",
                    sourceIndex);
                return;
            }

            try
            {
                if (!TryRead(fullPath, sourceIndex, out var content))
                {
                    return;
                }

                var remaining = Math.Max(0, options.MaxTokens - _tokenCount);
                var fileTokens = new List<string>();
                var tokenized = CommandLineTokenizer.TryTokenize(
                    content.AsSpan(),
                    options.AllowComments,
                    remaining,
                    fileTokens,
                    out var lexError,
                    out var line);

                if (!tokenized)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' could not be parsed: {lexError}",
                        sourceIndex);
                    return;
                }

                foreach (var token in fileTokens)
                {
                    if (_aborted)
                    {
                        return;
                    }

                    if (!_optionsEnded && token.Length > 1 && token[0] == '@')
                    {
                        ExpandFile(token[1..], sourceIndex, depth + 1);
                    }
                    else
                    {
                        AddToken(sourceIndex, token);
                    }
                }
            }
            finally
            {
                _ = _active.Remove(fullPath);
            }
        }

        private void AddToken(int sourceIndex, string text)
        {
            if (_aborted)
            {
                return;
            }

            if (_tokenCount >= options.MaxTokens)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"The expanded command line exceeds the limit of {options.MaxTokens} arguments.",
                    sourceIndex);
                _aborted = true;
                return;
            }

            _tokens.Add(new InputToken(sourceIndex, text));
            _tokenCount++;

            if (text == "--")
            {
                _optionsEnded = true;
            }
        }

        private bool TryRead(string fullPath, int sourceIndex, out string content)
        {
            content = string.Empty;
            FileAttributes attributes;

            try
            {
                attributes = File.GetAttributes(fullPath);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileNotFound,
                    $"Response file '{Shorten(fullPath)}' was not found.",
                    sourceIndex);
                return false;
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' could not be accessed: {Describe(exception)}",
                    sourceIndex);
                return false;
            }

            if ((attributes & FileAttributes.Directory) != 0)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' is a directory, not a file.",
                    sourceIndex);
                return false;
            }

            // Stat before opening. A FIFO reports zero length; opening one without a writer
            // blocks forever. Zero bytes also means an ordinary empty file, which contributes
            // no tokens, so neither case needs an open.
            try
            {
                var info = new FileInfo(fullPath);

                if (!info.Exists)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileNotFound,
                        $"Response file '{Shorten(fullPath)}' was not found.",
                        sourceIndex);
                    return false;
                }

                var length = info.Length;

                if (length == 0)
                {
                    content = string.Empty;
                    return true;
                }

                if (length > options.MaxFileBytes)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' exceeds the limit of {options.MaxFileBytes} bytes.",
                        sourceIndex);
                    return false;
                }
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileNotFound,
                    $"Response file '{Shorten(fullPath)}' was not found.",
                    sourceIndex);
                return false;
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' could not be accessed: {Describe(exception)}",
                    sourceIndex);
                return false;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            var bytes = new MemoryStream();
            var fileBytes = 0;

            try
            {
                using var stream = OpenVerifiedFile(fullPath, options.MaxFileBytes, sourceIndex);

                if (stream is null)
                {
                    return false;
                }

                while (true)
                {
                    var remainingFile = options.MaxFileBytes - fileBytes;
                    var remainingTotal = options.MaxTotalBytes - _totalBytes;
                    var canRead = Math.Min(BufferSize, Math.Min(remainingFile, remainingTotal) + 1);

                    if (canRead <= 0)
                    {
                        throw new IOException("Response file read limit reached.");
                    }

                    var read = stream.Read(buffer, 0, canRead);

                    if (read <= 0)
                    {
                        break;
                    }

                    fileBytes += read;
                    _totalBytes += read;

                    if (fileBytes > options.MaxFileBytes)
                    {
                        AddDiagnostic(
                            DiagnosticCodes.ResponseFileFailed,
                            $"Response file '{Shorten(fullPath)}' exceeds the limit of {options.MaxFileBytes} bytes.",
                            sourceIndex);
                        return false;
                    }

                    if (_totalBytes > options.MaxTotalBytes)
                    {
                        AddDiagnostic(
                            DiagnosticCodes.ResponseFileFailed,
                            $"Response files in this command line exceed the total limit of {options.MaxTotalBytes} bytes.",
                            sourceIndex);
                        _aborted = true;
                        return false;
                    }

                    bytes.Write(buffer, 0, read);
                }

                var raw = bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length));

                if (raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF)
                {
                    raw = raw[3..];
                }

                try
                {
                    content = StrictUtf8.GetString(raw);
                }
                catch (DecoderFallbackException)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' is not valid UTF-8.",
                        sourceIndex);
                    return false;
                }

                if (content.Contains('\0'))
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' contains a NUL character.",
                        sourceIndex);
                    return false;
                }

                return true;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileNotFound,
                    $"Response file '{Shorten(fullPath)}' was not found.",
                    sourceIndex);
                return false;
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' could not be read: {Describe(exception)}",
                    sourceIndex);
                return false;
            }
            finally
            {
                bytes.Dispose();
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private FileStream? OpenVerifiedFile(string fullPath, long maxBytes, int sourceIndex)
        {
            if (OperatingSystem.IsWindows() && fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' uses a device path, not a regular file.",
                    sourceIndex);
                return null;
            }

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                return OpenVerifiedUnix(fullPath, maxBytes, sourceIndex);
            }

            try
            {
                var stream = new FileStream(
                    fullPath,
                    new FileStreamOptions
                    {
                        Mode = FileMode.Open,
                        Access = FileAccess.Read,
                        Share = FileShare.Read | FileShare.Delete,
                        Options = FileOptions.SequentialScan,
                        BufferSize = BufferSize,
                    });

                if (stream.Length < 0 || stream.Length > maxBytes)
                {
                    stream.Dispose();
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' exceeds the limit of {maxBytes} bytes.",
                        sourceIndex);
                    return null;
                }

                return stream;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileNotFound,
                    $"Response file '{Shorten(fullPath)}' was not found.",
                    sourceIndex);
                return null;
            }
            catch (Exception exception) when (IsReadFailure(exception))
            {
                AddDiagnostic(
                    DiagnosticCodes.ResponseFileFailed,
                    $"Response file '{Shorten(fullPath)}' could not be read: {Describe(exception)}",
                    sourceIndex);
                return null;
            }
        }

        private FileStream? OpenVerifiedUnix(string fullPath, long maxBytes, int sourceIndex)
        {
            const int eNoEntry = 2;
            const int eNoDirectory = 20;
            int fd = UnixOpen(fullPath, UnixReadOnly | UnixOpenNonBlocking | UnixOpenCloseOnExec | UnixOpenNoControllingTerminal, 0);

            if (fd < 0)
            {
                int error = Marshal.GetLastPInvokeError();

                if (error is eNoEntry or eNoDirectory)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileNotFound,
                        $"Response file '{Shorten(fullPath)}' was not found.",
                        sourceIndex);
                }
                else
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' could not be opened (errno {error}).",
                        sourceIndex);
                }

                return null;
            }

            bool transferred = false;

            try
            {
                if (!TryStatUnix(fd, out int mode, out long size))
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' could not be inspected.",
                        sourceIndex);
                    return null;
                }

                if ((mode & UnixFileTypeMask) != UnixRegularFile || size < 0)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' is not a regular file.",
                        sourceIndex);
                    return null;
                }

                if (size > maxBytes)
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' exceeds the limit of {maxBytes} bytes.",
                        sourceIndex);
                    return null;
                }

                SafeFileHandle handle;
                try
                {
                    handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
                }
                catch (Exception exception) when (IsReadFailure(exception))
                {
                    AddDiagnostic(
                        DiagnosticCodes.ResponseFileFailed,
                        $"Response file '{Shorten(fullPath)}' could not be read: {Describe(exception)}",
                        sourceIndex);
                    return null;
                }

                transferred = true;
                var stream = new FileStream(handle, FileAccess.Read, BufferSize, isAsync: false);
                return stream;
            }
            finally
            {
                if (!transferred)
                {
                    _ = UnixClose(fd);
                }
            }
        }

        private static bool TryStatUnix(int fd, out int mode, out long size)
        {
            mode = 0;
            size = 0;

            if (OperatingSystem.IsLinux())
            {
                if (Statx(fd, string.Empty, AtEmptyPath, StatxType | StatxMode | StatxSize, out LinuxStatx stat) != 0
                    || (stat.Mask & StatxType) == 0
                    || stat.Size > long.MaxValue)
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

        private const int UnixReadOnly = 0;
        private const int UnixNonBlocking = 0x800;
        private const int UnixCloseOnExec = 0x80000;
        private const int UnixNoControllingTerminal = 0x100;
        private const int AtEmptyPath = 0x1000;
        private const uint StatxType = 0x1;
        private const uint StatxMode = 0x2;
        private const uint StatxSize = 0x200;
        private const int UnixFileTypeMask = 0xF000;
        private const int UnixRegularFile = 0x8000;

        private static readonly int UnixOpenNonBlocking = OperatingSystem.IsMacOS() ? 0x4 : UnixNonBlocking;
        private static readonly int UnixOpenCloseOnExec = OperatingSystem.IsMacOS() ? 0x1000000 : UnixCloseOnExec;
        private static readonly int UnixOpenNoControllingTerminal = OperatingSystem.IsMacOS() ? 0x20000 : UnixNoControllingTerminal;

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

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct MacStat
        {
            [FieldOffset(4)]
            public ushort Mode;

            [FieldOffset(96)]
            public long Size;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int UnixOpen(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
            int flags,
            uint mode);

        [DllImport("libc", EntryPoint = "close", SetLastError = true)]
        private static extern int UnixClose(int fd);

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(
            int dirfd,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
            int flags,
            uint mask,
            out LinuxStatx buffer);

        [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
        private static extern int FStat(int fd, out MacStat buffer);

        private bool TryResolvePath(string fileText, out string fullPath, out string error)
        {
            fullPath = string.Empty;
            error = string.Empty;

            if (string.IsNullOrWhiteSpace(fileText))
            {
                error = "the file name is blank";
                return false;
            }

            try
            {
                var combined = Path.IsPathRooted(fileText)
                    ? fileText
                    : Path.Combine(_baseDirectory, fileText);
                fullPath = Path.GetFullPath(combined);
                return true;
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                error = exception.Message;
                return false;
            }
        }

        private void AddDiagnostic(string code, string message, int? tokenIndex)
        {
            if (_diagnostics.Count >= options.MaxDiagnostics)
            {
                return;
            }

            _diagnostics.Add(new Diagnostic
            {
                Code = code,
                Severity = DiagnosticSeverity.Error,
                Message = TextSanitizer.Escape(Shorten(message, MaxDiagnosticMessageLength)),
                TokenIndex = tokenIndex,
            });
        }

        private static string ResolveBaseDirectory(string? configured)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    return Path.GetFullPath(configured);
                }
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Fall through to the working directory; an unusable configured path will be
                // handled by the file-path resolution for each @token.
            }

            return Environment.CurrentDirectory;
        }

        private static bool IsReadFailure(Exception exception)
            => exception is IOException
                or UnauthorizedAccessException
                or ArgumentException
                or NotSupportedException
                or System.Security.SecurityException;

        private static string Describe(Exception exception)
            => Shorten($"{exception.GetType().Name}: {exception.Message}");

        private static string Shorten(string text, int max = 512)
        {
            if (text.Length <= max)
            {
                return text;
            }

            // Do not cut between a high and low surrogate: the result would not be valid UTF-16
            // and a JSON writer would replace half of the character.
            if (max > 0 && char.IsHighSurrogate(text[max - 1]) && char.IsLowSurrogate(text[max]))
            {
                max--;
            }

            return text[..max] + "…";
        }
    }
}
