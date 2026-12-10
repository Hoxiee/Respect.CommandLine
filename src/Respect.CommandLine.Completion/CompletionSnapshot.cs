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

        if (!UsablePath(path))
        {
            return false;
        }

        if (application.Options.InitialDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return Reject(path);
        }

        if (!TryBuildHeader(application, inputs, path, out var header, out var parsedHeader))
        {
            return false;
        }

        // The header was captured from the current inputs. A registry that already built its
        // catalog would otherwise answer from that older build even though a declared input
        // changed after it, publishing an old body under a fresh header. Reset providers and the
        // catalog, then build from the state the header describes.
        application.Registry.Invalidate();

        var catalog = await application.Registry.GetCatalogAsync(cancellationToken).ConfigureAwait(false);
        return await WriteAsync(application, catalog, path, header, parsedHeader, cancellationToken)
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

        if (!UsablePath(path))
        {
            return false;
        }

        if (application.Options.InitialDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return Reject(path);
        }

        if (!TryBuildHeader(application, inputs, path, out var header, out var parsedHeader))
        {
            return false;
        }

        return await WriteAsync(application, catalog, path, header, parsedHeader, cancellationToken)
            .ConfigureAwait(false);
    }

    private static bool TryBuildHeader(
        CommandLineApplication application,
        CompletionSnapshotInputs? inputs,
        string path,
        out byte[] header,
        out SnapshotHeader parsedHeader)
    {
        header = [];
        parsedHeader = null!;

        try
        {
            header = JsonSerializer.SerializeToUtf8Bytes(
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
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return Reject(path);
        }
    }

    private static async ValueTask<bool> WriteAsync(
        CommandLineApplication application,
        CommandCatalog catalog,
        string path,
        byte[] header,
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
        byte[] body;

        try
        {
            var parser = application.EffectiveParser;
            data = new CompletionSnapshotData(
                Math.Max(0, application.CompletionMaxItems ?? CompletionService.DefaultMaxItems),
                parser with { GlobalOptions = [.. parser.GlobalOptions.Select(Project)] },
                Capture(catalog.Roots, catalog.RootsByName));

            body = JsonSerializer.SerializeToUtf8Bytes(data, BodyType);

            if (header.Length + 1L + body.Length > MaxFileBytes)
            {
                return Reject(path);
            }

            var check = JsonSerializer.Deserialize(body, BodyType);
            if (check is null || !IsReadable(check) || !ValidOptions(check.Parser.GlobalOptions))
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
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return Reject(path);
        }

        string? temp = null;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            var candidate = Path.Combine(Path.GetDirectoryName(path)!, $".respect-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
            };

            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            await using (var stream = new FileStream(candidate, options))
            {
                temp = candidate;
                // The reader checks the header before touching the body, so a stale input costs
                // no catalog allocation.
                await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(NewLine, cancellationToken).ConfigureAwait(false);
                await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (application.Registry.Version != catalog.Version)
            {
                return Reject(path);
            }

            File.Move(temp, path, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    // A cache write must not mask the host's actual result or cancellation.
                }
            }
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

        if (!UsablePath(path) || line is null)
        {
            return false;
        }

        try
        {
            // Stat before open. A FIFO or device at this path reports zero length; opening it
            // without a writer would block the shell's keypress forever.
            var info = new FileInfo(path);
            if (!info.Exists || info.Length is <= 0 or > MaxFileBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096,
                FileOptions.SequentialScan);

            if (stream.Length is <= 0 or > MaxFileBytes
                || !TryReadHeader(stream, out var header))
            {
                return false;
            }
            if (header.Format != Format
                || (application is not null && !string.Equals(header.Application, application, StringComparison.Ordinal))
                || !Matches(header, path))
            {
                return false;
            }

            var bodyLength = checked((int)(stream.Length - stream.Position));
            if (bodyLength <= 0)
            {
                return false;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(bodyLength);

            try
            {
                stream.ReadExactly(buffer.AsSpan(0, bodyLength));
                using var document = JsonDocument.Parse(
                    buffer.AsMemory(0, bodyLength), new JsonDocumentOptions { MaxDepth = 128 });
                var body = document.RootElement;

                if (!body.TryGetProperty("parser", out var parserElement)
                    || !body.TryGetProperty("maxItems", out var maxElement)
                    || !body.TryGetProperty("root", out var rootScope))
                {
                    return false;
                }

                var parser = parserElement.Deserialize(CompletionSnapshotJson.Default.ParserOptions);
                if (parser is null || !ValidOptions(parser.GlobalOptions))
                {
                    return false;
                }

                var maxItems = Math.Max(0, maxElement.GetInt32());

                var (roots, names) = RestoreLazy(rootScope, []);
                var catalog = new CommandCatalog(
                    0, roots, names, ImmutableDictionary<CommandId, CatalogCommand>.Empty, []);

                var result = CompletionEngine.Complete(
                    CompletionRequest.ForLine(catalog, line) with { Parser = parser });

                if (result.PendingProvider is not null)
                {
                    return false;
                }

                if (maxItems > 0 && result.Items.Length > maxItems)
                {
                    result = result with { Items = result.Items[..maxItems] };
                }

                response = CompletionProtocol.Write(result);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return false;
        }
    }

    /// <summary>Removes a snapshot whose inputs cannot describe the host's current state.</summary>
    /// <param name="path">The absolute snapshot path.</param>
    /// <returns>Whether the snapshot no longer exists.</returns>
    /// <remarks>
    /// For snapshot paths only; this deletes whatever file is named, without checking its format.
    /// If deletion is denied, the file is truncated to zero bytes, which the reader treats as a
    /// miss. A file held without write access can remain; the reader's input check still applies.
    /// </remarks>
    public static bool Invalidate(string path)
    {
        if (!UsablePath(path))
        {
            return false;
        }

        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            File.Delete(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            try
            {
                // A reader treats an empty file as a miss. Truncating is a weaker tombstone than
                // deleting, but it still prevents the old body from being served.
                using var stream = new FileStream(
                    path, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                return true;
            }
            catch (Exception fallback) when (fallback is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    private static bool IsReadable(CompletionSnapshotData data)
    {
        if (data.Root is null || data.Parser is null)
        {
            return false;
        }

        try
        {
            _ = Restore(data.Root, []);
            return true;
        }
        catch (Exception exception) when (IsCacheFailure(exception))
        {
            return false;
        }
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
            [.. environment.Values.OrderBy(variable => variable.Name, StringComparer.Ordinal)]);

        void AddFile(string? path)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            RejectHomePath(path);
            var full = Path.GetFullPath(path);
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
            var full = Path.GetFullPath(path);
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

            var entries = info.EnumerateFileSystemInfos()
                .Where(entry => !IsSnapshotArtifact(entry.FullName, snapshotPath))
                .Select(FingerprintEntry)
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .ToImmutableArray();

            directories[full] = new SnapshotDirectory(full, Exists: true, entries);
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
        if (file.Path is null)
        {
            return false;
        }

        var info = new FileInfo(file.Path);

        return info.Exists == file.Exists
            && (!file.Exists || (info.Length == file.Length && info.LastWriteTimeUtc.Ticks == file.Ticks));
    }

    private static bool Matches(SnapshotDirectory directory, string snapshotPath)
    {
        if (directory.Path is null)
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

        var actual = info.EnumerateFileSystemInfos()
            .Where(entry => !IsSnapshotArtifact(entry.FullName, snapshotPath))
            .Select(FingerprintEntry)
            .OrderBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();

        if (directory.Entries.IsDefaultOrEmpty)
        {
            return actual.Length == 0;
        }

        if (actual.Length != directory.Entries.Length)
        {
            return false;
        }

        for (var index = 0; index < actual.Length; index++)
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
        if (variable.Name is null)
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
        ImmutableArray<CatalogCommand> children, ImmutableDictionary<string, CatalogCommand> byName)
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

    private static bool ValidOptions(ImmutableArray<OptionDescriptor> options)
        => !options.IsDefault && options.All(option => option is not null
            && !string.IsNullOrEmpty(option.Name)
            && option.Aliases.All(alias => !string.IsNullOrEmpty(alias))
            && ValidValues(option.AllowedValues, option.Completion));

    private static bool ValidValues(ImmutableArray<string> values, CompletionHint? hint)
        => !values.IsDefault
            && values.All(value => value is not null)
            && (hint is null || (!hint.Values.IsDefault && hint.Values.All(value => value is not null)));

    private static (
        ImmutableArray<CatalogCommand> Roots,
        ImmutableDictionary<string, CatalogCommand> Names) Restore(
            SnapshotScope scope, ImmutableArray<string> parent)
    {
        if (scope.Nodes.IsDefault)
        {
            throw new JsonException("Expected a completion scope.");
        }

        var nodes = ImmutableArray.CreateBuilder<CatalogCommand>(scope.Nodes.Length);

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
                throw new JsonException("Expected a completion command.");
            }

            var path = parent.Add(node.Shadowed ? $"{node.Source}:{descriptor.Name}" : descriptor.Name);
            var (children, childNames) = node.Children is null
                ? (ImmutableArray<CatalogCommand>.Empty, ImmutableDictionary<string, CatalogCommand>.Empty)
                : Restore(node.Children, path);

            nodes.Add(new CatalogCommand(
                descriptor, path, node.Source, 0, string.Empty, node.Shadowed, children, childNames));
        }

        var names = ImmutableDictionary.CreateBuilder<string, CatalogCommand>(StringComparer.Ordinal);

        if (scope.Names is { } map)
        {
            foreach (var (name, index) in map)
            {
                if (string.IsNullOrEmpty(name) || index < 0 || index >= nodes.Count)
                {
                    throw new JsonException("Invalid completion route.");
                }

                names.Add(name, nodes[index]);
            }
        }

        return (nodes.MoveToImmutable(), names.ToImmutable());
    }

    private static bool ValidDescriptorElement(JsonElement descriptor)
    {
        if (descriptor.ValueKind != JsonValueKind.Object
            || !descriptor.TryGetProperty("id", out var id)
            || id.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(id.GetString())
            || !descriptor.TryGetProperty("name", out var name)
            || name.ValueKind != JsonValueKind.String
            || string.IsNullOrEmpty(name.GetString()))
        {
            return false;
        }

        if (descriptor.TryGetProperty("subcommands", out var subcommands)
            && (subcommands.ValueKind != JsonValueKind.Array || subcommands.GetArrayLength() != 0))
        {
            return false;
        }

        return ValidParameterElements(descriptor, "options", aliases: true)
            && ValidParameterElements(descriptor, "arguments", aliases: false);
    }

    private static bool ValidParameterElements(JsonElement descriptor, string property, bool aliases)
    {
        if (!descriptor.TryGetProperty(property, out var elements))
        {
            return true;
        }

        if (elements.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (var element in elements.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object
                || !element.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || string.IsNullOrEmpty(name.GetString()))
            {
                return false;
            }

            if (aliases
                && element.TryGetProperty("aliases", out var names)
                && (names.ValueKind != JsonValueKind.Array
                    || names.EnumerateArray().Any(alias => alias.ValueKind != JsonValueKind.String
                        || string.IsNullOrEmpty(alias.GetString()))))
            {
                return false;
            }

            if (!ValidStringArray(element, "allowedValues")
                || !ValidHintElement(element))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidStringArray(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var values))
        {
            return true;
        }

        return values.ValueKind == JsonValueKind.Array
            && values.EnumerateArray().All(value => value.ValueKind == JsonValueKind.String);
    }

    private static bool ValidHintElement(JsonElement element)
    {
        if (!element.TryGetProperty("completion", out var hint))
        {
            return true;
        }

        return hint.ValueKind == JsonValueKind.Object && ValidStringArray(hint, "values");
    }

    private static (
        ImmutableArray<CatalogCommand> Roots,
        ImmutableDictionary<string, CatalogCommand> Names) RestoreLazy(
            JsonElement scope, ImmutableArray<string> parent)
    {
        if (!scope.TryGetProperty("nodes", out var nodesElement)
            || nodesElement.ValueKind != JsonValueKind.Array
            || nodesElement.GetArrayLength() == 0)
        {
            throw new JsonException("Expected a completion scope.");
        }

        var nodes = ImmutableArray.CreateBuilder<CatalogCommand>(nodesElement.GetArrayLength());

        foreach (var node in nodesElement.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object
                || !node.TryGetProperty("descriptor", out var descriptorElement)
                || descriptorElement.ValueKind != JsonValueKind.Object
                || !descriptorElement.TryGetProperty("id", out var idElement)
                || idElement.GetString() is not { Length: > 0 } id
                || !descriptorElement.TryGetProperty("name", out var nameElement)
                || nameElement.GetString() is not { Length: > 0 } name
                || !node.TryGetProperty("source", out var sourceElement)
                || sourceElement.GetString() is not { } source
                || !ValidDescriptorElement(descriptorElement))
            {
                throw new JsonException("Expected a completion command.");
            }

            var shadowed = node.TryGetProperty("shadowed", out var shadowedElement)
                && shadowedElement.GetBoolean();
            var path = parent.Add(shadowed ? $"{source}:{name}" : name);

            var minimal = new CommandDescriptor
            {
                Id = new CommandId(id),
                Name = name,
                Summary = descriptorElement.TryGetProperty("summary", out var summary) ? summary.GetString() : null,
                Visibility = descriptorElement.TryGetProperty("visibility", out var visibility)
                    ? (CommandVisibility)visibility.GetInt32()
                    : CommandVisibility.Normal,
                DeprecationMessage = descriptorElement.TryGetProperty("deprecationMessage", out var deprecation)
                    ? deprecation.GetString()
                    : null,
            };

            Func<(ImmutableArray<CatalogCommand>, ImmutableDictionary<string, CatalogCommand>)>? children =
                node.TryGetProperty("children", out var childScope)
                    ? () => RestoreLazy(childScope, path)
                    : null;

            nodes.Add(new CatalogCommand(
                minimal,
                path,
                source,
                shadowed,
                children,
                () =>
                {
                    var descriptor = descriptorElement.Deserialize(CompletionSnapshotJson.Default.CommandDescriptor)
                        ?? throw new JsonException("Expected a completion descriptor.");

                    if (!descriptor.Id.Equals(minimal.Id)
                        || !string.Equals(descriptor.Name, name, StringComparison.Ordinal)
                        || !descriptor.Subcommands.IsEmpty
                        || !ValidOptions(descriptor.Options)
                        || !ValidArguments(descriptor.Arguments))
                    {
                        throw new JsonException("Expected a completion descriptor.");
                    }

                    return descriptor;
                }));
        }

        var result = nodes.MoveToImmutable();
        var names = ImmutableDictionary.CreateBuilder<string, CatalogCommand>(StringComparer.Ordinal);

        if (!scope.TryGetProperty("names", out var namesElement)
            || namesElement.ValueKind != JsonValueKind.Object
            || !namesElement.EnumerateObject().Any())
        {
            throw new JsonException("Expected a completion route.");
        }

        foreach (var property in namesElement.EnumerateObject())
        {
            var index = property.Value.GetInt32();
            if (index < 0 || index >= result.Length)
            {
                throw new JsonException("Invalid completion route.");
            }

            names.Add(property.Name, result[index]);
        }

        return (result, names.ToImmutable());
    }

    private static bool ValidArguments(ImmutableArray<ArgumentDescriptor> arguments)
        => !arguments.IsDefault && arguments.All(argument => argument is not null
            && !string.IsNullOrEmpty(argument.Name)
            && ValidValues(argument.AllowedValues, argument.Completion));

    private static bool UsablePath(string path)
        => !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path);

    private static bool Reject(string path)
    {
        Invalidate(path);
        return false;
    }

    private static bool IsCacheFailure(Exception exception)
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
    ImmutableArray<SnapshotEnvironment> EnvironmentVariables);

internal sealed record SnapshotFile(string Path, bool Exists, long Length, long Ticks);

internal sealed record SnapshotDirectory(string Path, bool Exists, ImmutableArray<SnapshotEntry> Entries);

internal sealed record SnapshotEntry(string Name, bool IsDirectory, long Length, long Ticks);

internal sealed record SnapshotEnvironment(string Name, bool Present, string Hash);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 128,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(CompletionSnapshotData))]
[JsonSerializable(typeof(ParserOptions))]
[JsonSerializable(typeof(CommandDescriptor))]
internal sealed partial class CompletionSnapshotJson : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = 8,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(SnapshotHeader))]
internal sealed partial class CompletionSnapshotHeaderJson : JsonSerializerContext;
