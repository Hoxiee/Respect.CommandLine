using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Xunit;

namespace Respect.CommandLine.Completion.Tests;

public sealed class CompletionSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("respect-completion-");
    private string Cache => Path.Combine(_directory.FullName, "snapshot.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("app ")]
    [InlineData("app b ")]
    [InlineData("app old:build ")]
    [InlineData("app old:build wasm ")]
    [InlineData("app build wa")]
    [InlineData("app build --kind=fa")]
    [InlineData("app build --ou=src/")]
    [InlineData("app build -ks")]
    [InlineData("app build --mode=")]
    [InlineData("app build --files=")]
    [InlineData("app build --dir=")]
    [InlineData("app build --tool=")]
    [InlineData("app build --no-")]
    [InlineData("app build --tag one --")]
    [InlineData("app --quiet build --")]
    [InlineData("app build -- option")]
    [InlineData("app build -- secret")]
    [InlineData("app missing ")]
    [InlineData("app de")]
    [InlineData("app hid")]
    [InlineData("app build --sec")]
    [InlineData("app \"build ")]
    public async Task CachedStaticProtocolMatchesTheLiveHost(string line)
    {
        using var stdout = new StringWriter();
        var app = Build(stdout, maxItems: 2);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.Equal(0, await app.RunAsync(["completion", "complete", "--", line], Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", line, out var response));
        Assert.Equal(stdout.ToString(), response);
    }

    [Fact]
    public async Task PosixlyCorrectAndDisabledAbbreviationsAreCaptured()
    {
        foreach (var (posix, abbreviations) in new[] { (true, true), (false, false) })
        {
            using var stdout = new StringWriter();
            var app = Build(stdout, posix: posix, abbreviations: abbreviations);
            const string line = "app build --o";

            Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
            Assert.Equal(0, await app.RunAsync(["completion", "complete", "--", line], Token));
            Assert.True(CompletionSnapshot.TryComplete(Cache, "app", line, out var response));
            Assert.Equal(stdout.ToString(), response);
        }
    }

    [Fact]
    public async Task LiveProviderRequestsMissWithoutRunningTheProvider()
    {
        using var stdout = new StringWriter();
        var provider = new LiveProvider();
        var app = Build(stdout, provider: provider);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        const string line = "app build --profile ";
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", line, out var response));
        Assert.Null(response);
        Assert.Equal(0, provider.Calls);
        Assert.Equal(0, await app.RunAsync(["completion", "complete", "--", line], Token));
        Assert.Equal(1, provider.Calls);
        Assert.Contains("live-profile", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedDeclaredFileInvalidatesTheSnapshot()
    {
        var module = Path.Combine(_directory.FullName, "module.json");
        await File.WriteAllTextAsync(module, "one", Token);

        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs { Files = [module] };

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(module, "two-two", Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task AChangedDirectoryEntryInvalidatesTheSnapshot()
    {
        var modules = Directory.CreateDirectory(Path.Combine(_directory.FullName, "modules")).FullName;
        await File.WriteAllTextAsync(Path.Combine(modules, "one.dll"), "one", Token);

        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs { Directories = [new(modules)] };

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(Path.Combine(modules, "two.dll"), "two", Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task AChangedEnvironmentInputInvalidatesTheSnapshot()
    {
        var name = "RESPECT_SNAPSHOT_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, "one");

        try
        {
            using var stdout = new StringWriter();
            var app = Build(stdout);
            var inputs = new CompletionSnapshotInputs { EnvironmentVariables = [name] };

            Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
            Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

            Environment.SetEnvironmentVariable(name, "two");
            Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task AnApplicationMismatchIsAMiss()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.False(CompletionSnapshot.TryComplete(Cache, "other", "app ", out _));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task CorruptOrForeignFilesAreMisses()
    {
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];

        await File.WriteAllTextAsync(Cache, header.Replace("\"format\":2", "\"format\":999", StringComparison.Ordinal) + body, Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(Cache, header + body.Replace("\"fast\"", "null", StringComparison.Ordinal), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app build --kind=", out _));

        await File.WriteAllTextAsync(Cache, header, Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(Cache, "{\"format\":2}", Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ASymlinkedSnapshotIsAMiss()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        var real = Path.Combine(_directory.FullName, "real.json");
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, real, cancellationToken: Token));
        File.CreateSymbolicLink(Cache, real);

        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
        Assert.True(CompletionSnapshot.TryComplete(real, "app", "app ", out _));
    }

    [Fact]
    public async Task WritingToASymlinkedSnapshotReplacesTheLink()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        var real = Path.Combine(_directory.FullName, "real.json");
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, real, cancellationToken: Token));
        File.CreateSymbolicLink(Cache, real);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.Null(new FileInfo(Cache).LinkTarget);
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
        Assert.True(CompletionSnapshot.TryComplete(real, "app", "app ", out _));
        Assert.Equal(2, _directory.EnumerateFileSystemInfos().Count());
    }

    [Fact]
    public async Task InvalidatingASymlinkedSnapshotRemovesOnlyTheLink()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        var real = Path.Combine(_directory.FullName, "real.json");
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, real, cancellationToken: Token));
        File.CreateSymbolicLink(Cache, real);

        Assert.True(CompletionSnapshot.Invalidate(Cache));
        Assert.False(File.Exists(Cache));
        Assert.True(File.Exists(real));
        Assert.True(CompletionSnapshot.TryComplete(real, "app", "app ", out _));
    }

    [Fact]
    public async Task ACachePathWithDotDotIsNormalizedBeforeReading()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_directory.FullName, "nested")).FullName;
        var unstable = Path.Combine(nested, "..", "normalized.json");
        var stable = Path.GetFullPath(unstable);
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, unstable, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(stable, "app", "app ", out _));
        Assert.True(CompletionSnapshot.TryComplete(unstable, "app", "app ", out _));
    }

    [Fact]
    public async Task MutatedSnapshotsNeverThrowOrChangeAValidAnswer()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out var baseline));
        Assert.NotNull(baseline);

        var valid = await File.ReadAllBytesAsync(Cache, Token);
        var newline = Array.IndexOf(valid, (byte)'\n');
        Assert.True(newline > 0);

        var random = new Random(20261215);
        var probe = new byte[valid.Length + 32];

        for (var sample = 0; sample < 250; sample++)
        {
            Buffer.BlockCopy(valid, 0, probe, 0, valid.Length);
            var length = valid.Length;

            switch (random.Next(5))
            {
                case 0:
                    probe[random.Next(length)] ^= (byte)(1 << random.Next(8));
                    break;
                case 1:
                    length = random.Next(length);
                    break;
                case 2:
                    probe[length++] = (byte)random.Next(256);
                    break;
                case 3:
                    var insert = random.Next(length);
                    Buffer.BlockCopy(probe, insert, probe, insert + 1, length - insert);
                    probe[insert] = (byte)random.Next(256);
                    length++;
                    break;
                default:
                    probe[random.Next(newline)] = (byte)'x';
                    break;
            }

            await File.WriteAllBytesAsync(Cache, probe[..length], Token);

            var ok = CompletionSnapshot.TryComplete(Cache, "app", "app ", out var response);
            Assert.Equal(ok ? baseline : null, response);
        }
    }

    [Fact]
    public async Task ANullArgumentNameIsAMissRatherThanACrash()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];
        Assert.Contains("\"name\":\"target\"", body, StringComparison.Ordinal);

        await File.WriteAllTextAsync(
            Cache,
            header + body.Replace("\"name\":\"target\"", "\"name\":null", StringComparison.Ordinal),
            Token);

        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app build ", out _));
    }

    [Fact]
    public async Task AHeaderWithoutAHostFileIsAMiss()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];
        var node = JsonNode.Parse(header)!;

        node["files"] = new JsonArray();
        await File.WriteAllTextAsync(Cache, node.ToJsonString() + "\n" + body, Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        node["files"] = null;
        await File.WriteAllTextAsync(Cache, node.ToJsonString() + "\n" + body, Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task InvalidateRemovesTheSnapshot()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        Assert.True(CompletionSnapshot.Invalidate(Cache));
        Assert.False(CompletionSnapshot.Invalidate(Cache));
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ASemanticFailureClearsTheOldSnapshot()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        using var bad = app.Registry.Register(Entry("broken", CommandBuilder.Create("new.build", "build").Build()));
        Assert.False(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.False(File.Exists(Cache));
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
        Assert.Empty(_directory.EnumerateFiles());
    }

    [Fact]
    public async Task ARegeneratedSnapshotReplacesTheOldAnswer()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        using var registration = app.Registry.Register(Entry("new", CommandBuilder.Create("new.pack", "pack").Build()));
        CompletionSnapshot.Invalidate(Cache);

        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app pa", out _));
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app pa", out var response));
        Assert.Contains("pack", response, StringComparison.Ordinal);
        Assert.Single(_directory.EnumerateFiles());
    }

    [Fact]
    public async Task TheSnapshotRecordsTheHostBinaryAndLimit()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout, maxItems: 2);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var header = (await File.ReadAllLinesAsync(Cache, Token))[0];
        Assert.Contains("\"application\":\"app\"", header, StringComparison.Ordinal);

        if (Environment.ProcessPath is { } host)
        {
            Assert.Contains(host.Replace("\\", "\\\\", StringComparison.Ordinal), header, StringComparison.Ordinal);
        }

        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ConcurrentWritersLeaveAReadableSnapshot()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);

        var written = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
            await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token)));

        // Concurrent writers may each invalidate the catalog the others captured; a rejected
        // writer is correct. What must never happen is a corrupt final file.
        Assert.Contains(true, written);
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app build --kind=fa", out var response));
        Assert.Contains("fast", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStaleCatalogWriteLeavesThePublishedSnapshot()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);

        var stale = await app.Registry.GetCatalogAsync(Token);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.False(await CompletionSnapshot.TryWriteCatalogAsync(
            app, stale, Cache, inputs: null, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app build --kind=fa", out var response));
        Assert.Contains("fast", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ALargeCatalogRoundTrips()
    {
        const int count = 300;
        var registry = new CommandRegistry();

        for (var i = 0; i < count; i++)
        {
            _ = registry.Register(new CommandContribution
            {
                SourceId = "large",
                Descriptor = new CommandDescriptor
                {
                    Id = new($"large.cmd-{i}"),
                    Name = $"cmd-{i}",
                    Summary = $"Command {i}.",
                    Options =
                    [
                        new()
                        {
                            Name = "kind",
                            Arity = Arity.ExactlyOne,
                            AllowedValues = ["fast", "safe"],
                        },
                    ],
                    Arguments = [new() { Name = "target", Arity = Arity.ZeroOrOne }],
                },
            });
        }

        using var stdout = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "large",
            StandardOutput = stdout,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
        }).AddCompletion();

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        foreach (var line in new[] { "large ", $"large cmd-{count - 1} --kind=fa" })
        {
            stdout.GetStringBuilder().Clear();
            Assert.Equal(0, await app.RunAsync(["completion", "complete", "--", line], Token));
            Assert.True(CompletionSnapshot.TryComplete(Cache, "large", line, out var response));
            Assert.Equal(stdout.ToString(), response);
        }
    }

    [Fact]
    public async Task MissingLimitsAndTrailingBytesAreMisses()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];

        var node = JsonNode.Parse(body)!.AsObject();
        Assert.True(node.Remove("maxItems"));
        await File.WriteAllTextAsync(Cache, header + node.ToJsonString(), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(Cache, header + body + "{}", Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task FilesAboveTheSizeCapsAreMisses()
    {
        await File.WriteAllTextAsync(Cache, new string('x', 5 * 1024 * 1024), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];

        await File.WriteAllTextAsync(Cache, new string('h', 300 * 1024) + "\n" + body, Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        await File.WriteAllTextAsync(Cache, header + new string('b', 5 * 1024 * 1024), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ANegativeLimitMeansNoLimit()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout, maxItems: -1);

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out var response));
        Assert.NotEmpty(response);
    }

    [Fact]
    public async Task AnUnvisitedCorruptDescriptorIsAMiss()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];

        // `old-only` belongs to a command the completed line never routes through.
        Assert.Contains("\"name\":\"old-only\"", body, StringComparison.Ordinal);
        await File.WriteAllTextAsync(
            Cache,
            header + body.Replace("\"name\":\"old-only\"", "\"name\":null", StringComparison.Ordinal),
            Token);

        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task AnEmptyRootOrMissingRouteIsAMiss()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));

        var text = await File.ReadAllTextAsync(Cache, Token);
        var newline = text.IndexOf('\n');
        var header = text[..(newline + 1)];
        var body = text[(newline + 1)..];

        var root = JsonNode.Parse(body)!["root"]!.AsObject();
        root["nodes"] = new JsonArray();
        await File.WriteAllTextAsync(Cache, header + root.ToJsonString(), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        root = JsonNode.Parse(body)!["root"]!.AsObject();
        Assert.True(root.Remove("names"));
        await File.WriteAllTextAsync(Cache, header + root.ToJsonString(), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));

        root = JsonNode.Parse(body)!["root"]!.AsObject();
        root["names"] = new JsonObject();
        await File.WriteAllTextAsync(Cache, header + root.ToJsonString(), Token);
        Assert.False(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ADeclaredSnapshotDirectoryDoesNotInvalidateItself()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs
        {
            Directories = [new CompletionSnapshotDirectory(_directory.FullName)],
        };

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task ACatalogWriterDoesNotRebuildTheCatalogItWasGiven()
    {
        var provider = new MutableProvider();
        var registry = new CommandRegistry();
        using var registration = registry.RegisterSource(provider);
        using var stdout = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "app",
            StandardOutput = stdout,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
        }).AddCompletion();

        var catalog = await app.Registry.GetCatalogAsync(Token);
        provider.Name = "cmd-b";

        Assert.True(await CompletionSnapshot.TryWriteCatalogAsync(
            app, catalog, Cache, inputs: null, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out var response));
        Assert.Contains("cmd-a", response, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd-b", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AChangedProviderIsRebuiltBeforePublishing()
    {
        var provider = new MutableProvider();
        var registry = new CommandRegistry();
        using var registration = registry.RegisterSource(provider);
        using var stdout = new StringWriter();
        var app = new CommandLineApplication(registry, new ApplicationOptions
        {
            Name = "app",
            StandardOutput = stdout,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
        }).AddCompletion();

        // Prime the registry's cached catalog, then change what the provider would answer.
        _ = await app.Registry.GetCatalogAsync(Token);
        provider.Name = "cmd-b";

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, cancellationToken: Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out var response));
        Assert.Contains("cmd-b", response, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd-a", response, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADanglingSymlinkDoesNotBreakTheWriter()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var modules = Directory.CreateDirectory(Path.Combine(_directory.FullName, "modules")).FullName;
        _ = File.CreateSymbolicLink(Path.Combine(modules, "missing.dll"), Path.Combine(modules, "absent.dll"));

        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs { Directories = [new(modules)] };

        Assert.True(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
        Assert.True(CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
    }

    [Fact]
    public async Task AFifoSnapshotPathIsAMissWithoutBlocking()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using (var fifo = System.Diagnostics.Process.Start("mkfifo", Cache))
        {
            fifo!.WaitForExit();
            Assert.Equal(0, fifo.ExitCode);
        }

        var attempt = Task.Run(() => CompletionSnapshot.TryComplete(Cache, "app", "app ", out _));
        Assert.False(await attempt.WaitAsync(TimeSpan.FromSeconds(5), Token));
    }

    [Fact]
    public async Task TooManyInputsIsAMiss()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs
        {
            EnvironmentVariables = [.. Enumerable.Range(0, 4097).Select(index => $"RESPECT_INPUT_{index}")],
        };

        Assert.False(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
    }

    [Fact]
    public async Task UnsafeSnapshotInputPathsAndEnvironmentNamesAreRejected()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);

        Assert.False(await CompletionSnapshot.TryWriteAsync(
            app,
            Cache,
            new CompletionSnapshotInputs { Files = [@"\\server\share\file"] },
            Token));
        Assert.False(await CompletionSnapshot.TryWriteAsync(
            app,
            Cache,
            new CompletionSnapshotInputs { Files = ["//server/share/file"] },
            Token));
        Assert.False(await CompletionSnapshot.TryWriteAsync(
            app,
            Cache,
            new CompletionSnapshotInputs { EnvironmentVariables = ["BAD-NAME"] },
            Token));
    }

    [Fact]
    public async Task ADeclaredHomePathIsRejected()
    {
        using var stdout = new StringWriter();
        var app = Build(stdout);
        var inputs = new CompletionSnapshotInputs { Files = ["~/config.json"] };

        Assert.False(await CompletionSnapshot.TryWriteAsync(app, Cache, inputs, Token));
    }

    private static CommandLineApplication Build(
        TextWriter stdout,
        int? maxItems = null,
        LiveProvider? provider = null,
        bool posix = false,
        bool abbreviations = true)
    {
        var catalog = new CommandRegistry();
        var old = CommandBuilder.Create("old.build", "build")
            .Option("old-only", o => o.Summary("Old switch."))
            .Build();
        var current = new CommandDescriptor
        {
            Id = new("new.build"),
            Name = "build",
            Summary = "Build it.",
            Aliases = ["b"],
            Options =
            [
                new() { Name = "kind", Short = 'k', Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.String, AllowedValues = ["fast", "safe"] },
                new() { Name = "output", Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.Path, DefaultValue = "not-for-completion" },
                new() { Name = "profile", Arity = Arity.ExactlyOne, ValueType = ValueTypeRef.String, Completion = new CompletionHint { Kind = CompletionKind.Custom, Provider = "live" } },
                new() { Name = "mode", Arity = Arity.ExactlyOne, Completion = new CompletionHint { Kind = CompletionKind.Values, Values = ["alpha", "beta"] } },
                new() { Name = "files", Arity = Arity.ExactlyOne, Completion = new CompletionHint { Kind = CompletionKind.File, FilePattern = "*.cs" } },
                new() { Name = "dir", Arity = Arity.ExactlyOne, Completion = new CompletionHint { Kind = CompletionKind.Directory } },
                new() { Name = "tool", Arity = Arity.ExactlyOne, Completion = new CompletionHint { Kind = CompletionKind.Command } },
                new() { Name = "color", Summary = "Colorize output.", SupportsNegation = true },
                new() { Name = "tag", Arity = Arity.ExactlyOne, Repeatable = true },
                new() { Name = "secret", Hidden = true },
            ],
            Arguments = [new() { Name = "target", Arity = Arity.ZeroOrOne }],
        };
        _ = catalog.Register(Entry("old", old));
        _ = catalog.Register(Entry("new", current) with { Priority = 10 });
        _ = catalog.Register(Entry("tool", CommandBuilder.Create("tool.wasm", "wasm").Build()) with { ParentPath = ["build"] });
        _ = catalog.Register(Entry("old-tool", CommandBuilder.Create("old.wasm", "wasm").Build()) with { ParentPath = ["old:build"] });
        _ = catalog.Register(Entry("dep", new CommandDescriptor
        {
            Id = new("dep"),
            Name = "dep",
            Summary = "Deprecated.",
            Visibility = CommandVisibility.Deprecated,
            DeprecationMessage = "Use build.",
        }));
        _ = catalog.Register(Entry("hidden", new CommandDescriptor
        {
            Id = new("hidden"),
            Name = "hidden",
            Visibility = CommandVisibility.Hidden,
        }));
        var app = new CommandLineApplication(catalog, new ApplicationOptions
        {
            Name = "app",
            StandardOutput = stdout,
            StandardError = TextWriter.Null,
            HandleConsoleCancellation = false,
            Parser = ParserOptions.Default with
            {
                GlobalOptions = [new OptionDescriptor { Name = "quiet", Short = 'q' }],
                PosixlyCorrect = posix,
                AllowAbbreviations = abbreviations,
            },
        });
        return app.AddCompletion(provider is null ? [] : [provider], maxItems: maxItems);
    }

    private static CommandContribution Entry(string source, CommandDescriptor descriptor)
        => new() { SourceId = source, Descriptor = descriptor };

    void IDisposable.Dispose() => _directory.Delete(recursive: true);

    private sealed class MutableProvider : ICommandProvider
    {
        public string Name { get; set; } = "cmd-a";

        public string SourceId => "mutable";

        public ValueTask<IReadOnlyList<CommandContribution>> GetCommandsAsync(CancellationToken cancellationToken)
            => ValueTask.FromResult<IReadOnlyList<CommandContribution>>(
                [new CommandContribution
                {
                    SourceId = SourceId,
                    Descriptor = new CommandDescriptor
                    {
                        Id = new($"mutable.{Name}"),
                        Name = Name,
                    },
                }]);
    }

    private sealed class LiveProvider : ICompletionProvider
    {
        public string Name => "live";
        public int Calls { get; private set; }

        public ValueTask<ImmutableArray<CompletionItem>> GetItemsAsync(
            CompletionContext context, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.FromResult<ImmutableArray<CompletionItem>>([CompletionItem.For("live-profile")]);
        }
    }
}
