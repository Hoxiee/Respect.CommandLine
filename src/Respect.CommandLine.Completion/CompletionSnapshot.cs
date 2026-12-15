using System.Buffers;
using System.Collections;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Respect.CommandLine;

/// <summary>Writes and reads a local, completion-only projection of a resolved command catalog.</summary>
/// <remarks>
/// A snapshot is usable only while the inputs recorded with it still match: the host executable, its
/// entry assembly, <c>POSIXLY_CORRECT</c> when honoured, and whatever files, directories and
/// environment variables the host declares. The frontend re-checks those inputs before reading the
/// catalog, so a changed module, profile or build is a miss rather than a stale suggestion.
/// A snapshot is never consulted for command execution.
/// </remarks>
public static class CompletionSnapshot
{
    // Bump when the header or body shape changes; the reader treats any other value as a miss.
    private const int Format = 2;
    private const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxHeaderBytes = 256 * 1024;
    private const int MaxInputs = 4096;

    private static readonly byte[] NewLine = [(byte)'\n'];
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly JsonSerializerOptions BodyOptions = new(CompletionSnapshotJson.Default.Options)
    {
        TypeInfoResolver = CompletionSnapshotJson.Default.WithAddedModifier(OmitAbsent),
    };

    private static readonly JsonTypeInfo<CompletionSnapshotData> BodyType =
        (JsonTypeInfo<CompletionSnapshotData>)BodyOptions.GetTypeInfo(typeof(CompletionSnapshotData));

    /// <summary>Writes a completion projection and the inputs it was built from.</summary>
    /// <param name="application">The configured application, including its completion commands.</param>
    /// <param name="path">An absolute file path in an existing private directory.</param>
    /// <param name="inputs">
    /// Additional files, directories and environment variables that can change the catalog, or
    /// <see langword="null"/> when the built-in inputs are enough. A directory input covers its direct
    /// entries; list nested files that matter.
    /// </param>
    /// <param name="cancellationToken">Cancels capture or publication.</param>
    /// <returns>Whether a new snapshot was published.</returns>
    /// <remarks>
    /// A catalog, completion-command or input-state failure clears <paramref name="path"/>, so an old
    /// file cannot outlive the state it described. A failure to write the new file leaves the
    /// previous one alone.
    /// </remarks>
    public static async ValueTask<bool> TryWriteAsync(
        CommandLineApplication application,
        string path,
        CompletionSnapshotInputs? inputs = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(application);

        if (!TryNormalizePath(path, out path))
        {
            return false;
        }

        if (application.Options.InitialDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return Reject(path);
        }

        if (!TryBuildHeader(application, inputs, path, out var parsedHeader))
        {
            return false;
        }

        // The header was captured from the current inputs. A registry that already built its
        // catalog would otherwise answer from that older build even though a declared input
        // changed after it, publishing an old body under a fresh header. Reset providers and the
        // catalog, then build from the state the header describes.
        application.Registry.Invalidate();

        var catalog = await application.Registry.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        return await WriteAsync(application, catalog, path, parsedHeader, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>Writes a snapshot from a catalog the caller has already resolved.</summary>
    /// <param name="application">The configured application, including its completion commands.</param>
    /// <param name="catalog">The catalog to project. It must have been built by
    /// <paramref name="application"/> and not invalidated since.</param>
    /// <param name="path">An absolute file path in an existing private directory.</param>
    /// <param name="inputs">Additional inputs, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels publication.</param>
    /// <returns>Whether a new snapshot was published.</returns>
    /// <remarks>
    /// A host that has just answered a live completion already paid for composition. This
    /// overload reuses that catalog instead of invalidating the registry and building it again.
    /// Inputs are still re-checked before publication, and the catalog's registry version is
    /// verified, so a catalog that went stale during the write is refused rather than published.
    /// </remarks>
    public static async ValueTask<bool> TryWriteCatalogAsync(
        CommandLineApplication application,
        CommandCatalog catalog,
        string path,
        CompletionSnapshotInputs? inputs,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentNullException.ThrowIfNull(catalog);

        if (!TryNormalizePath(path, out path))
        {
            return false;
        }

        if (application.Options.InitialDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return Reject(path);
        }

        if (!TryBuildHeader(application, inputs, path, out var parsedHeader))
        {
            return false;
        }

        return await WriteAsync(application, catalog, path, parsedHeader, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryBuildHeader(
        CommandLineApplication application,
        CompletionSnapshotInputs? inputs,
        string path,
        out SnapshotHeader parsedHeader)
    {
        parsedHeader = null!;

        try
        {
            var header = JsonSerializer.SerializeToUtf8Bytes(
                BuildHeader(application, inputs, path), CompletionSnapshotHeaderJson.Default.SnapshotHeader);

            if (header.Length + 1 > MaxHeaderBytes)
            {
                return Reject(path);
            }

            var parsed = JsonSerializer.Deserialize(
                header, CompletionSnapshotHeaderJson.Default.SnapshotHeader);

            if (parsed is null || parsed.Files.IsDefaultOrEmpty
                || parsed.Directories.IsDefault || parsed.EnvironmentVariables.IsDefault)
            {
                return Reject(path);
            }

            parsedHeader = parsed;
            return true;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return Reject(path);
        }
    }

    private static ValueTask<bool> WriteAsync(
        CommandLineApplication application,
        CommandCatalog catalog,
        string path,
        SnapshotHeader parsedHeader,
        CancellationToken cancellationToken)
        => new(WriteCore(application, catalog, path, parsedHeader, cancellationToken));

    private static bool WriteCore(
        CommandLineApplication application,
        CommandCatalog catalog,
        string path,
        SnapshotHeader parsedHeader,
        CancellationToken cancellationToken)
    {
        if (catalog.HasErrors
            || !catalog.TryGetByPath(["completion", "complete"], out var command)
            || command!.Id != CompletionCommands.CompleteId)
        {
            return Reject(path);
        }

        CompletionSnapshotData data;
        byte[] header;
        byte[] body;

        try
        {
            var parser = application.EffectiveParser;
            data = new CompletionSnapshotData(
                Math.Max(0, application.CompletionMaxItems ?? CompletionService.DefaultMaxItems),
                parser with { GlobalOptions = [.. parser.GlobalOptions.Select(Project)] },
                Capture(catalog.Roots, catalog.RootsByName));

            body = JsonSerializer.SerializeToUtf8Bytes(data, BodyType);
            header = JsonSerializer.SerializeToUtf8Bytes(
                parsedHeader with { BodyHash = Convert.ToHexString(SHA256.HashData(body)) },
                CompletionSnapshotHeaderJson.Default.SnapshotHeader);

            if (header.Length + 1 > MaxHeaderBytes
                || header.Length + 1L + body.Length > MaxFileBytes)
            {
                return Reject(path);
            }

            if (!IsReadableData(data) || !ValidOptions(data.Parser.GlobalOptions))
            {
                return Reject(path);
            }

            // A module or profile that changed while the catalog was being taken makes the pair
            // unprovable; fail closed instead of publishing an old body under new inputs.
            if (!Matches(parsedHeader, path))
            {
                return Reject(path);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Reject(path);
        }

        string? root = Path.GetDirectoryName(path);
        string relative = Path.GetFileName(path);

        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(relative))
        {
            return false;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The reader checks the header before touching the body, so a stale input costs
            // no catalog allocation.
            bool written = ConfinedFile.WriteAtomic(
                root,
                relative,
                header,
                NewLine,
                body,
                UnixFileMode.UserRead | UnixFileMode.UserWrite,
                replace: true,
                createParents: false,
                beforePublish: () =>
                    !cancellationToken.IsCancellationRequested
                    && application.Registry.Version == catalog.Version);

            cancellationToken.ThrowIfCancellationRequested();
            return written;
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Answers a shell protocol request when the snapshot belongs to <paramref name="application"/>.</summary>
    /// <param name="path">The absolute snapshot path.</param>
    /// <param name="application">
    /// The expected <see cref="ApplicationOptions.Name"/>, or <see langword="null"/> to accept any.
    /// </param>
    /// <param name="line">The command line already truncated at the cursor.</param>
    /// <param name="response">The complete protocol response on a hit; otherwise <see langword="null"/>.</param>
    /// <returns>Whether the frontend could answer without starting the host.</returns>
    public static bool TryComplete(
        string path, string? application, string line, [NotNullWhen(true)] out string? response)
    {
        response = null;

        if (!TryNormalizePath(path, out path)
            || line is null
            || line.Length > CompletionLine.MaxLineLength)
        {
            return false;
        }

        string? root = Path.GetDirectoryName(path);
        string relative = Path.GetFileName(path);

        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(relative))
        {
            return false;
        }

        try
        {
            using var stream = ConfinedFile.TryOpenRead(root, relative, MaxFileBytes, out var openedLength);
            if (stream is null || openedLength is <= 0 or > MaxFileBytes)
            {
                return false;
            }

            if (!TryReadHeader(stream, out var header))
            {
                return false;
            }
            if (header.Format != Format
                || string.IsNullOrEmpty(header.BodyHash)
                || header.BodyHash.Length != 64
                || (application is not null && !string.Equals(header.Application, application, StringComparison.Ordinal))
                || !Matches(header, path))
            {
                return false;
            }

            var remaining = stream.Length - stream.Position;
            if (remaining <= 0 || remaining > MaxFileBytes)
            {
                return false;
            }

            var bodyLength = checked((int)remaining);

            var buffer = ArrayPool<byte>.Shared.Rent(bodyLength);

            try
            {
                stream.ReadExactly(buffer.AsSpan(0, bodyLength));

                if (!string.Equals(
                        header.BodyHash,
                        Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, bodyLength))),
                        StringComparison.Ordinal))
                {
                    return false;
                }

                // Re-check the inputs after the body was read: a module changed during the read
                // must not be answered from the old body.
                if (!Matches(header, path))
                {
                    return false;
                }

                if (!CompletionSnapshotReader.TryParse(
                        buffer.AsMemory(0, bodyLength), out var snapshot))
                {
                    return false;
                }

                try
                {
                    var catalog = new CommandCatalog(0, new SnapshotCatalogRoots(snapshot!));
                    var result = CompletionEngine.Complete(
                        CompletionRequest.ForLine(catalog, line) with { Parser = snapshot!.Parser });

                    if (result.PendingProvider is not null)
                    {
                        return false;
                    }

                    if (snapshot.MaxItems > 0 && result.Items.Length > snapshot.MaxItems)
                    {
                        result = result with { Items = result.Items[..snapshot.MaxItems] };
                    }

                    response = CompletionProtocol.Write(result);
                    return true;
                }
                finally
                {
                    snapshot!.Dispose();
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            return false;
        }
    }
    /// <param name="path">The absolute snapshot path.</param>
    /// <returns>Whether the snapshot no longer exists.</returns>
    /// <remarks>
    /// For snapshot paths only; this deletes whatever file is named, without checking its format.
    /// A file held without delete access can remain; the reader's input check still applies.
    /// </remarks>
    public static bool Invalidate(string path)
    {
        if (!TryNormalizePath(path, out path))
        {
            return false;
        }

        string? root = Path.GetDirectoryName(path);
        string relative = Path.GetFileName(path);

        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(relative))
        {
            return false;
        }

        try
        {
            return ConfinedFile.Delete(root, relative);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsReadableData(CompletionSnapshotData data)
        => data.Root is not null
            && data.Parser is not null
            && IsReadableScope(data.Root);

    private static bool IsReadableScope(SnapshotScope scope)
    {
        if (scope.Nodes.IsDefaultOrEmpty)
        {
            return false;
        }

        foreach (var node in scope.Nodes)
        {
            if (node?.Descriptor is not { } descriptor
                || string.IsNullOrEmpty(descriptor.Name)
                || descriptor.Id.IsEmpty
                || node.Source is null
                || !descriptor.Subcommands.IsEmpty
                || !ValidOptions(descriptor.Options)
                || !ValidArguments(descriptor.Arguments))
            {
                return false;
            }

            if (node.Children is not null && !IsReadableScope(node.Children))
            {
                return false;
            }
        }

        if (scope.Names is { } names)
        {
            foreach (var (name, index) in names)
            {
                if (string.IsNullOrEmpty(name) || index < 0 || index >= scope.Nodes.Length)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static SnapshotHeader BuildHeader(
        CommandLineApplication application, CompletionSnapshotInputs? inputs, string snapshotPath)
    {
        var files = new Dictionary<string, SnapshotFile>(PathComparer);
        var directories = new Dictionary<string, SnapshotDirectory>(PathComparer);
        var environment = new Dictionary<string, SnapshotEnvironment>(StringComparer.Ordinal);

        AddFile(Environment.ProcessPath);

        if (Assembly.GetEntryAssembly()?.GetName().Name is { Length: > 0 } assembly)
        {
            // For a framework-dependent host ProcessPath is the dotnet muxer, so the application
            // assembly next to it is what changes when the host is rebuilt. A single-file or AOT
            // host has no such file; ProcessPath above already identifies that build.
            AddFile(Path.Combine(AppContext.BaseDirectory, assembly + ".dll"));
        }

        if (inputs is { } declared)
        {
            if (!declared.Files.IsDefaultOrEmpty)
            {
                foreach (var path in declared.Files)
                {
                    if (string.IsNullOrEmpty(path))
                    {
                        throw new ArgumentException("A snapshot file input needs a path.");
                    }

                    AddFile(path);
                }
            }

            if (!declared.Directories.IsDefaultOrEmpty)
            {
                foreach (var directory in declared.Directories)
                {
                    if (directory is null || string.IsNullOrEmpty(directory.Path))
                    {
                        throw new ArgumentException("A snapshot directory input needs a path.");
                    }

                    AddDirectory(directory.Path);
                }
            }

            if (!declared.EnvironmentVariables.IsDefaultOrEmpty)
            {
                foreach (var name in declared.EnvironmentVariables)
                {
                    if (string.IsNullOrEmpty(name))
                    {
                        throw new ArgumentException("A snapshot environment input needs a name.");
                    }

                    if (!IsValidEnvironmentName(name))
                    {
                        throw new ArgumentException($"'{name}' is not a valid environment variable name.");
                    }

                    environment[name] = FingerprintEnvironment(name);
                }
            }
        }

        if (application.Options.HonorPosixlyCorrect)
        {
            environment["POSIXLY_CORRECT"] = FingerprintEnvironment("POSIXLY_CORRECT");
        }

        if (files.Count + directories.Count + environment.Count > MaxInputs)
        {
            throw new InvalidOperationException("A completion snapshot cannot carry this many inputs.");
        }

        return new SnapshotHeader(
            Format,
            application.Options.Name ?? string.Empty,
            [.. files.Values.OrderBy(file => file.Path, StringComparer.Ordinal)],
            [.. directories.Values.OrderBy(directory => directory.Path, StringComparer.Ordinal)],
            [.. environment.Values.OrderBy(variable => variable.Name, StringComparer.Ordinal)],
            BodyHash: string.Empty);

        void AddFile(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            RejectHomePath(path);

            if (path.StartsWith("\\\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ArgumentException($"'{path}' is not a local absolute file path.");
            }

            var full = Path.GetFullPath(path);

            if (!IsSafeInputPath(full))
            {
                throw new ArgumentException($"'{full}' is not a local absolute file path.");
            }

            if (PathComparer.Equals(full, snapshotPath)
                || files.ContainsKey(full) || directories.ContainsKey(full))
            {
                return;
            }

            var info = new FileInfo(full);
            if (!info.Exists)
            {
                if (Directory.Exists(full))
                {
                    throw new ArgumentException($"'{full}' is a directory; list it as a directory input.");
                }

                files[full] = new SnapshotFile(full, Exists: false, Length: 0, Ticks: 0);
                return;
            }

            files[full] = new SnapshotFile(full, Exists: true, info.Length, info.LastWriteTimeUtc.Ticks);
        }

        void AddDirectory(string path)
        {
            RejectHomePath(path);

            if (path.StartsWith("\\\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ArgumentException($"'{path}' is not a local absolute directory path.");
            }

            var full = Path.GetFullPath(path);

            if (!IsSafeInputPath(full))
            {
                throw new ArgumentException($"'{full}' is not a local absolute directory path.");
            }

            if (PathComparer.Equals(full, snapshotPath)
                || files.ContainsKey(full) || directories.ContainsKey(full))
            {
                return;
            }

            var info = new DirectoryInfo(full);
            if (!info.Exists)
            {
                if (File.Exists(full))
                {
                    throw new ArgumentException($"'{full}' is a file; list it as a file input.");
                }

                directories[full] = new SnapshotDirectory(full, Exists: false, Entries: []);
                return;
            }

            var entries = new List<SnapshotEntry>();

            foreach (var entry in info.EnumerateFileSystemInfos())
            {
                if (IsSnapshotArtifact(entry.FullName, snapshotPath))
                {
                    continue;
                }

                if (entries.Count >= MaxInputs)
                {
                    throw new InvalidOperationException(
                        $"Declared completion directory '{full}' has more than {MaxInputs} entries.");
                }

                entries.Add(FingerprintEntry(entry));
            }

            entries.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));

            directories[full] = new SnapshotDirectory(full, Exists: true, [.. entries]);
        }
    }

    private static void RejectHomePath(string path)
    {
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            throw new ArgumentException("A snapshot input cannot use '~'; pass an absolute path.");
        }
    }

    private static bool IsSnapshotArtifact(string candidate, string snapshotPath)
    {
        if (PathComparer.Equals(candidate, snapshotPath))
        {
            return true;
        }

        var directory = Path.GetDirectoryName(snapshotPath);
        var name = Path.GetFileName(candidate);

        return PathComparer.Equals(Path.GetDirectoryName(candidate), directory)
            && name.StartsWith(".respect-", StringComparison.Ordinal)
            && name.EndsWith(".tmp", StringComparison.Ordinal);
    }

    private static SnapshotEntry FingerprintEntry(FileSystemInfo info)
    {
        // EnumerateFileSystemInfos yields broken symlinks. Reading Length or LastWriteTimeUtc on
        // one throws, so a dangling link in a declared modules directory would disable the cache.
        var exists = info.Exists;
        var isDirectory = exists && (info.Attributes & FileAttributes.Directory) != 0;
        var length = exists && !isDirectory && info is FileInfo file ? file.Length : 0;

        return new SnapshotEntry(info.Name, isDirectory, length, exists ? info.LastWriteTimeUtc.Ticks : 0);
    }

    private static SnapshotEnvironment FingerprintEnvironment(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);

        return value is null
            ? new SnapshotEnvironment(name, Present: false, Hash: string.Empty)
            : new SnapshotEnvironment(name, Present: true, Hash(value));
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool Matches(SnapshotHeader header, string snapshotPath)
    {
        // A header without the host binary input cannot prove freshness; a valid writer always
        // records at least one file.
        if (header.Files.IsDefaultOrEmpty
            || header.Directories.IsDefault
            || header.EnvironmentVariables.IsDefault)
        {
            return false;
        }

        var fileCount = header.Files.Length;
        var directoryCount = header.Directories.IsDefaultOrEmpty ? 0 : header.Directories.Length;
        var environmentCount = header.EnvironmentVariables.IsDefaultOrEmpty ? 0 : header.EnvironmentVariables.Length;

        if (fileCount + directoryCount + environmentCount > MaxInputs)
        {
            return false;
        }

        if (!header.Files.IsDefaultOrEmpty)
        {
            foreach (var file in header.Files)
            {
                if (file is null || !Matches(file))
                {
                    return false;
                }
            }
        }

        if (!header.Directories.IsDefaultOrEmpty)
        {
            foreach (var directory in header.Directories)
            {
                if (directory is null || !Matches(directory, snapshotPath))
                {
                    return false;
                }
            }
        }

        if (!header.EnvironmentVariables.IsDefaultOrEmpty)
        {
            foreach (var variable in header.EnvironmentVariables)
            {
                if (variable is null || !Matches(variable))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool Matches(SnapshotFile file)
    {
        if (!IsAbsoluteInputPath(file.Path))
        {
            return false;
        }

        var info = new FileInfo(file.Path);

        return info.Exists == file.Exists
            && (!file.Exists || (info.Length == file.Length && info.LastWriteTimeUtc.Ticks == file.Ticks));
    }

    private static bool Matches(SnapshotDirectory directory, string snapshotPath)
    {
        if (!IsAbsoluteInputPath(directory.Path))
        {
            return false;
        }

        var info = new DirectoryInfo(directory.Path);

        if (info.Exists != directory.Exists)
        {
            return false;
        }

        if (!directory.Exists)
        {
            return true;
        }

        if (directory.Entries.IsDefault)
        {
            return false;
        }

        var expectedCount = directory.Entries.Length;

        if (expectedCount > MaxInputs)
        {
            return false;
        }

        var actual = new List<SnapshotEntry>(Math.Min(expectedCount + 1, 64));

        foreach (var entry in info.EnumerateFileSystemInfos())
        {
            if (IsSnapshotArtifact(entry.FullName, snapshotPath))
            {
                continue;
            }

            // Stop as soon as the directory has more entries than the header declares. Collecting
            // the whole listing would let a large directory turn a freshness check into a memory
            // spike proportional to the directory rather than to the declared input list.
            if (actual.Count >= expectedCount)
            {
                return false;
            }

            actual.Add(FingerprintEntry(entry));
        }

        if (actual.Count != expectedCount)
        {
            return false;
        }

        if (expectedCount == 0)
        {
            return true;
        }

        actual.Sort(static (left, right) => StringComparer.Ordinal.Compare(left.Name, right.Name));

        for (var index = 0; index < actual.Count; index++)
        {
            if (actual[index] != directory.Entries[index])
            {
                return false;
            }
        }

        return true;
    }

    private static bool Matches(SnapshotEnvironment variable)
    {
        if (!IsValidEnvironmentName(variable.Name))
        {
            return false;
        }

        var value = Environment.GetEnvironmentVariable(variable.Name);

        return value is null
            ? !variable.Present
            : variable.Present && string.Equals(Hash(value), variable.Hash, StringComparison.Ordinal);
    }

    private static bool TryReadHeader(FileStream stream, [NotNullWhen(true)] out SnapshotHeader? header)
    {
        header = null;
        var buffer = ArrayPool<byte>.Shared.Rent(MaxHeaderBytes);

        try
        {
            var length = 0;

            while (length < MaxHeaderBytes)
            {
                var read = stream.Read(buffer, length, Math.Min(4096, MaxHeaderBytes - length));
                if (read == 0)
                {
                    return false;
                }

                var newline = buffer.AsSpan(length, read).IndexOf((byte)'\n');
                if (newline >= 0)
                {
                    var headerLength = length + newline;
                    stream.Position = headerLength + 1;
                    header = JsonSerializer.Deserialize(
                        buffer.AsSpan(0, headerLength),
                        CompletionSnapshotHeaderJson.Default.SnapshotHeader);

                    return header is not null;
                }

                length += read;
            }

            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static SnapshotScope Capture(
        ImmutableArray<CatalogCommand> children, IReadOnlyDictionary<string, CatalogCommand> byName)
    {
        var positions = new Dictionary<CatalogCommand, int>(children.Length, ReferenceEqualityComparer.Instance);
        var nodes = ImmutableArray.CreateBuilder<SnapshotNode>(children.Length);

        foreach (var child in children)
        {
            positions.Add(child, nodes.Count);
            nodes.Add(new SnapshotNode(
                Project(child.Descriptor),
                child.SourceId,
                child.IsShadowed,
                child.Children.IsEmpty ? null : Capture(child.Children, child.ChildrenByName)));
        }

        var names = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);

        foreach (var (name, target) in byName)
        {
            if (!positions.TryGetValue(target, out var index))
            {
                throw new InvalidOperationException($"The name '{name}' does not resolve inside its scope.");
            }

            names.Add(name, index);
        }

        for (var index = 0; index < children.Length; index++)
        {
            var child = children[index];
            var qualified = child.SourceId + ":" + child.Descriptor.Name;

            if (!names.ContainsKey(qualified))
            {
                names.Add(qualified, index);
            }
        }

        return new SnapshotScope(nodes.MoveToImmutable(), names.ToImmutable());
    }

    private static CommandDescriptor Project(CommandDescriptor descriptor)
        => descriptor with
        {
            Subcommands = [],
            Metadata = ImmutableDictionary<string, string>.Empty,
            Description = null,
            Examples = [],
            Since = null,
            Options = [.. descriptor.Options.Select(Project)],
            Arguments = [.. descriptor.Arguments.Select(Project)],
        };

    private static OptionDescriptor Project(OptionDescriptor option)
        => option with
        {
            Description = null,
            DefaultValue = null,
            EnvironmentVariable = null,
            Required = false,
            ValueName = null,
            Since = null,
            ConflictsWith = [],
            DependsOn = [],
        };

    private static ArgumentDescriptor Project(ArgumentDescriptor argument)
        => argument with
        {
            Description = null,
            DefaultValue = null,
            Summary = null,
            ValueName = null,
            Since = null,
        };

    internal static bool ValidOptions(ImmutableArray<OptionDescriptor> options)
    {
        if (options.IsDefault)
        {
            return false;
        }

        foreach (var option in options)
        {
            if (option is null || string.IsNullOrEmpty(option.Name))
            {
                return false;
            }

            foreach (var alias in option.Aliases)
            {
                if (string.IsNullOrEmpty(alias))
                {
                    return false;
                }
            }

            if (!ValidValues(option.AllowedValues, option.Completion))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidValues(ImmutableArray<string> values, CompletionHint? hint)
    {
        if (values.IsDefault)
        {
            return false;
        }

        foreach (var value in values)
        {
            if (value is null)
            {
                return false;
            }
        }

        if (hint is not null)
        {
            if (hint.Values.IsDefault)
            {
                return false;
            }

            foreach (var value in hint.Values)
            {
                if (value is null)
                {
                    return false;
                }
            }

            if (hint.FilePattern is { } pattern)
            {
                if (pattern.Length == 0)
                {
                    return false;
                }

                foreach (var character in pattern)
                {
                    if (char.IsControl(character) || character is '(' or ')')
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    internal static bool ValidArguments(ImmutableArray<ArgumentDescriptor> arguments)
    {
        if (arguments.IsDefault)
        {
            return false;
        }

        foreach (var argument in arguments)
        {
            if (argument is null
                || string.IsNullOrEmpty(argument.Name)
                || !ValidValues(argument.AllowedValues, argument.Completion))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryNormalizePath(string path, out string normalized)
    {
        normalized = path;

        if (string.IsNullOrEmpty(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (!Path.IsPathFullyQualified(path))
            {
                return false;
            }

            normalized = Path.GetFullPath(path);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or IOException)
        {
            return false;
        }
    }

    private static bool IsAbsoluteInputPath(string? path) => IsSafeInputPath(path);

    private static bool IsSafeInputPath(string? path)
    {
        if (string.IsNullOrEmpty(path)
            || path.Contains('\0', StringComparison.Ordinal)
            || path.StartsWith("\\\\", StringComparison.Ordinal)
            || path.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var full = Path.GetFullPath(path);
            return Path.IsPathFullyQualified(full)
                && !full.StartsWith("\\\\", StringComparison.Ordinal)
                && !full.StartsWith("//", StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsValidEnvironmentName(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256)
        {
            return false;
        }

        if (!(char.IsAsciiLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        foreach (var character in name)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character == '_'))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Reject(string path)
    {
        Invalidate(path);
        return false;
    }

    internal static bool IsCacheFailure(Exception exception)
        => exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or FormatException
            or InvalidOperationException
            or NotSupportedException;

    private static void OmitAbsent(JsonTypeInfo typeInfo)
    {
        // Every omitted member deserializes to the same value, so the body carries declarations
        // rather than defaults.
        var omitDefaults = typeInfo.Type == typeof(CommandDescriptor)
            || typeInfo.Type == typeof(OptionDescriptor)
            || typeInfo.Type == typeof(ArgumentDescriptor)
            || typeInfo.Type == typeof(CompletionHint)
            || typeInfo.Type == typeof(SnapshotNode);

        if (!omitDefaults && typeInfo.Type != typeof(SnapshotScope))
        {
            return;
        }

        foreach (var property in typeInfo.Properties)
        {
            if (typeInfo.Type == typeof(SnapshotScope) && property.Name == nameof(SnapshotScope.Nodes))
            {
                continue;
            }

            var generated = property.ShouldSerialize;
            property.ShouldSerialize = generated is null
                ? (_, value) => Present(value, omitDefaults)
                : (owner, value) => Present(value, omitDefaults) && generated(owner, value);
        }
    }

    private static bool Present(object? value, bool omitDefault)
        => value switch
        {
            null => false,
            ICollection { Count: 0 } => false,
            _ when !omitDefault => true,
            bool flag => flag,
            int number => number != 0,
            Arity arity => arity.MinValues != 0 || arity.MaxValues != 0,
            ValueTypeRef type => !type.IsUnspecified,
            CompletionKind kind => kind != CompletionKind.None,
            CommandVisibility visibility => visibility != CommandVisibility.Normal,
            _ => true,
        };
}

/// <summary>Inputs whose current state must match before a snapshot is used.</summary>
/// <remarks>
/// The host binary, its entry assembly and <c>POSIXLY_CORRECT</c> (when honoured) are always
/// recorded. Declare every other input that can add, remove, rename or change a command: module
/// files and directories, profile and trust files, and environment variables.
/// </remarks>
public sealed class CompletionSnapshotInputs
{
    /// <summary>Gets absolute or relative file paths whose length and last write time must match.</summary>
    public ImmutableArray<string> Files { get; init; }

    /// <summary>Gets directories whose direct entries must match.</summary>
    public ImmutableArray<CompletionSnapshotDirectory> Directories { get; init; }

    /// <summary>Gets environment variable names whose presence and value must match.</summary>
    public ImmutableArray<string> EnvironmentVariables { get; init; }
}

/// <summary>A directory whose direct entries are part of a snapshot's state.</summary>
/// <param name="path">The directory path.</param>
public sealed class CompletionSnapshotDirectory(string path)
{
    /// <summary>Gets the directory path.</summary>
    public string Path { get; } = path ?? throw new ArgumentNullException(nameof(path));
}

internal sealed record CompletionSnapshotData(int MaxItems, ParserOptions Parser, SnapshotScope Root);

internal sealed record SnapshotScope(ImmutableArray<SnapshotNode> Nodes, ImmutableDictionary<string, int>? Names = null);

internal sealed record SnapshotNode(CommandDescriptor Descriptor, string Source, bool Shadowed = false, SnapshotScope? Children = null);

internal sealed record SnapshotHeader(
    int Format,
    string Application,
    ImmutableArray<SnapshotFile> Files,
    ImmutableArray<SnapshotDirectory> Directories,
    ImmutableArray<SnapshotEnvironment> EnvironmentVariables,
    string BodyHash);

internal sealed record SnapshotFile(string Path, bool Exists, long Length, long Ticks);

internal sealed record SnapshotDirectory(string Path, bool Exists, ImmutableArray<SnapshotEntry> Entries);

internal sealed record SnapshotEntry(string Name, bool IsDirectory, long Length, long Ticks);

internal sealed record SnapshotEnvironment(string Name, bool Present, string Hash);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 128
#if NET9_0_OR_GREATER
    , RespectRequiredConstructorParameters = true
#endif
    )]
[JsonSerializable(typeof(CompletionSnapshotData))]
[JsonSerializable(typeof(ParserOptions))]
[JsonSerializable(typeof(CommandDescriptor))]
internal sealed partial class CompletionSnapshotJson : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 8
#if NET9_0_OR_GREATER
    , RespectRequiredConstructorParameters = true
#endif
    )]
[JsonSerializable(typeof(SnapshotHeader))]
internal sealed partial class CompletionSnapshotHeaderJson : JsonSerializerContext;
