using System.Diagnostics;
using Xunit;

namespace Respect.CommandLine.Tests;

public sealed class ConfinedFileTests : IDisposable
{
    private const UnixFileMode ReadWriteMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode ReadAllMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode PermissionMask =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("respect-confined-");

    private string Root => _directory.FullName;

    [Fact]
    public void WriteReadAndDeleteRoundTrip()
    {
        byte[] data = [1, 2, 3, 4];
        string path = Path.Combine(Root, "data.bin");

        Assert.True(ConfinedFile.WriteAtomic(Root, "data.bin", data, ReadWriteMode));

        using (FileStream? stream = ConfinedFile.TryOpenRead(Root, "data.bin", 1024, out long length))
        {
            Assert.NotNull(stream);
            Assert.Equal(data.Length, length);
            Assert.Equal(data.Length, stream.Length);

            byte[] read = new byte[length];
            stream.ReadExactly(read);
            Assert.Equal(data, read);
        }

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ReadWriteMode, File.GetUnixFileMode(path) & PermissionMask);
        }

        Assert.True(ConfinedFile.Delete(Root, "data.bin"));
        Assert.False(ConfinedFile.Delete(Root, "data.bin"));
        Assert.Null(ConfinedFile.TryOpenRead(Root, "data.bin", 1024, out long missingLength));
        Assert.Equal(0, missingLength);
    }

    [Fact]
    public void ReadAheadCanSeekBackToSnapshotBody()
    {
        byte[] snapshot = "header\nbody"u8.ToArray();
        File.WriteAllBytes(Path.Combine(Root, "snapshot"), snapshot);
        using var stream = ConfinedFile.TryOpenRead(Root, "snapshot", 1024, out _);
        Assert.NotNull(stream);

        Span<byte> buffer = stackalloc byte[snapshot.Length];
        stream.ReadExactly(buffer);
        stream.Position = "header\n"u8.Length;
        Span<byte> body = buffer[..4];
        stream.ReadExactly(body);
        Assert.True(body.SequenceEqual("body"u8));
    }

    [Fact]
    public void WriteAtomicReplacesOrRefusesExistingEntries()
    {
        byte[] first = [1, 2];
        byte[] second = [3, 4];
        byte[] replacement = [9];

        byte[] combined = [1, 2, 3, 4];

        Assert.True(ConfinedFile.WriteAtomic(Root, "data.bin", first, second, null));
        Assert.Equal(combined, ReadAll("data.bin"));

        Assert.False(ConfinedFile.WriteAtomic(Root, "data.bin", replacement, ReadWriteMode, replace: false));
        Assert.Equal(combined, ReadAll("data.bin"));

        Assert.True(ConfinedFile.WriteAtomic(Root, "data.bin", replacement, ReadWriteMode, replace: true));
        Assert.Equal(replacement, ReadAll("data.bin"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ReadWriteMode, File.GetUnixFileMode(Path.Combine(Root, "data.bin")) & PermissionMask);
        }

        Assert.Single(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void CreateParentsIsOptInAndStaysInsideTheRoot()
    {
        byte[] data = [5];

        Assert.False(ConfinedFile.WriteAtomic(Root, "a/b/file.bin", data, ReadWriteMode, createParents: false));
        Assert.True(ConfinedFile.WriteAtomic(Root, "a/b/file.bin", data, ReadAllMode, createParents: true));
        Assert.Equal(data, ReadAll("a/b/file.bin"));

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ReadAllMode, File.GetUnixFileMode(Path.Combine(Root, "a", "b", "file.bin")) & PermissionMask);
        }

        Assert.True(ConfinedFile.Delete(Root, "a/b/file.bin"));
        Assert.False(File.Exists(Path.Combine(Root, "a", "b", "file.bin")));
        Assert.False(ConfinedFile.Delete(Root, "a/b/file.bin"));
    }

    [Fact]
    public void BeforePublishCanAbortAndSeesTheOldEntry()
    {
        byte[] oldData = [1];
        byte[] newData = [2];
        string target = Path.Combine(Root, "target.bin");

        Assert.True(ConfinedFile.WriteAtomic(Root, "target.bin", oldData, ReadWriteMode));

        bool sawOld = false;
        Assert.True(ConfinedFile.WriteAtomic(
            Root,
            "target.bin",
            newData,
            ReadWriteMode,
            beforePublish: () =>
            {
                sawOld = File.ReadAllBytes(target).SequenceEqual(oldData);
                return true;
            }));

        Assert.True(sawOld);
        Assert.Equal(newData, ReadAll("target.bin"));

        Assert.False(ConfinedFile.WriteAtomic(
            Root,
            "target.bin",
            oldData,
            ReadWriteMode,
            beforePublish: () => false));

        Assert.Equal(newData, ReadAll("target.bin"));
        Assert.Single(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void BeforePublishFailureLeavesNoTemporaryFile()
    {
        byte[] oldData = [1];
        byte[] newData = [2];

        Assert.True(ConfinedFile.WriteAtomic(Root, "target.bin", oldData, ReadWriteMode));

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = ConfinedFile.WriteAtomic(
                Root,
                "target.bin",
                newData,
                ReadWriteMode,
                beforePublish: () => throw new InvalidOperationException("stop"));
        });

        Assert.Equal(oldData, ReadAll("target.bin"));
        Assert.Single(Directory.EnumerateFileSystemEntries(Root));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("/absolute")]
    [InlineData("a//b")]
    [InlineData("a/")]
    [InlineData("a\\b")]
    [InlineData("a\u0001b")]
    public void InvalidRelativePathsAreRejected(string relative)
    {
        byte[] data = [1];

        Assert.False(ConfinedFile.WriteAtomic(Root, relative, data, ReadWriteMode));
        Assert.Null(ConfinedFile.TryOpenRead(Root, relative, 1024, out _));
        Assert.False(ConfinedFile.Delete(Root, relative));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void NullAndControlCharactersAreRejected()
    {
        byte[] data = [1];
        string withNul = string.Concat("a", "\0", "b");

        Assert.False(ConfinedFile.WriteAtomic(Root, withNul, data, ReadWriteMode));
        Assert.Null(ConfinedFile.TryOpenRead(Root, withNul, 1024, out _));
        Assert.False(ConfinedFile.Delete(Root, withNul));
        Assert.False(ConfinedFile.WriteAtomic("relative-root", "a", data, ReadWriteMode));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    [Fact]
    public void OversizedMissingAndDirectoryReadsAreMisses()
    {
        Assert.Null(ConfinedFile.TryOpenRead(Root, "missing", 1024, out long missingLength));
        Assert.Equal(0, missingLength);

        byte[] large = new byte[65];
        File.WriteAllBytes(Path.Combine(Root, "large.bin"), large);

        Assert.Null(ConfinedFile.TryOpenRead(Root, "large.bin", 64, out _));
        using (FileStream? exact = ConfinedFile.TryOpenRead(Root, "large.bin", 65, out long exactLength))
        {
            Assert.NotNull(exact);
            Assert.Equal(65, exactLength);
        }

        Directory.CreateDirectory(Path.Combine(Root, "sub"));
        byte[] data = [1];
        Assert.Null(ConfinedFile.TryOpenRead(Root, "sub", 1024, out _));
        Assert.False(ConfinedFile.WriteAtomic(Root, "sub", data, ReadWriteMode));
        Assert.False(ConfinedFile.Delete(Root, "sub"));
        Assert.True(Directory.Exists(Path.Combine(Root, "sub")));
    }

    [Fact]
    public void SymlinkedFinalFileIsAMissAndWriteReplacesLink()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        byte[] original = [1, 2, 3];
        byte[] replacement = [4, 5];
        string target = Path.Combine(Root, "target.bin");
        string link = Path.Combine(Root, "link.bin");

        Assert.True(ConfinedFile.WriteAtomic(Root, "target.bin", original, ReadWriteMode));
        File.CreateSymbolicLink(link, target);

        Assert.Null(ConfinedFile.TryOpenRead(Root, "link.bin", 1024, out _));

        Assert.True(ConfinedFile.WriteAtomic(Root, "link.bin", replacement, ReadWriteMode));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.Equal(replacement, File.ReadAllBytes(link));
        Assert.Equal(original, File.ReadAllBytes(target));
    }

    [Fact]
    public void DeleteRemovesLinkNotTarget()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        byte[] data = [7];
        string target = Path.Combine(Root, "target.bin");
        string link = Path.Combine(Root, "link.bin");

        Assert.True(ConfinedFile.WriteAtomic(Root, "target.bin", data, ReadWriteMode));
        File.CreateSymbolicLink(link, target);

        Assert.True(ConfinedFile.Delete(Root, "link.bin"));
        Assert.True(File.Exists(target));
        Assert.False(File.Exists(link));
        Assert.False(ConfinedFile.Delete(Root, "link.bin"));
    }

    [Fact]
    public void SymlinkedParentIsRefusedForReadsWritesAndDeletes()
    {
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "Symbolic links need privileges on Windows.");

        byte[] data = [7];
        string real = Directory.CreateDirectory(Path.Combine(Root, "real")).FullName;
        string link = Path.Combine(Root, "link");
        Directory.CreateSymbolicLink(link, real);

        Assert.False(ConfinedFile.WriteAtomic(Root, "link/file.bin", data, ReadWriteMode));
        Assert.False(ConfinedFile.WriteAtomic(Root, "link/file.bin", data, ReadWriteMode, createParents: true));
        Assert.Null(ConfinedFile.TryOpenRead(Root, "link/file.bin", 1024, out _));
        Assert.False(ConfinedFile.Delete(Root, "link/file.bin"));

        File.WriteAllBytes(Path.Combine(real, "file.bin"), data);
        Assert.Null(ConfinedFile.TryOpenRead(Root, "link/file.bin", 1024, out _));
        Assert.False(ConfinedFile.WriteAtomic(Root, "link/file.bin", data, ReadWriteMode));
        Assert.False(ConfinedFile.Delete(Root, "link/file.bin"));
        Assert.True(File.Exists(Path.Combine(real, "file.bin")));
    }

    [Fact]
    public void SwappedParentDuringPublishStaysAnchored()
    {
        Assert.SkipUnless(
            OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(),
            "Directory replacement under an open descriptor is Unix-specific.");

        byte[] data = [9, 8];
        string leaf = Directory.CreateDirectory(Path.Combine(Root, "leaf")).FullName;
        string moved = Path.Combine(Root, "moved");
        string outside = Directory.CreateDirectory(Path.Combine(Root, "outside")).FullName;
        bool swapped = false;

        Assert.True(ConfinedFile.WriteAtomic(
            Root,
            "leaf/file.bin",
            data,
            ReadWriteMode,
            beforePublish: () =>
            {
                Directory.Move(leaf, moved);
                Directory.CreateSymbolicLink(leaf, outside);
                swapped = true;
                return true;
            }));

        Assert.True(swapped);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(moved, "file.bin")));
        Assert.False(File.Exists(Path.Combine(outside, "file.bin")));
    }

    [Fact]
    public async Task FifoReadIsAMissWithoutBlocking()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "FIFO files are Unix-specific.");

        string fifo = Path.Combine(Root, "pipe");
        using (Process? process = Process.Start("mkfifo", fifo))
        {
            Assert.NotNull(process);
            process!.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }

        Task<FileStream?> attempt = Task.Run(() => ConfinedFile.TryOpenRead(Root, "pipe", 1024, out _));
        Assert.Null(await attempt.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void WindowsReservedNamesAndAdsAreRejected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows-only path validation.");

        byte[] data = [1];
        string[] names = ["CON", "con.txt", "NUL", "COM1", "LPT9", "file:stream", "trailing.", "trailing "];

        foreach (string name in names)
        {
            Assert.False(ConfinedFile.WriteAtomic(Root, name, data, null));
            Assert.Null(ConfinedFile.TryOpenRead(Root, name, 1024, out _));
            Assert.False(ConfinedFile.Delete(Root, name));
        }

        Assert.Empty(Directory.EnumerateFileSystemEntries(Root));
    }

    private byte[] ReadAll(string relative)
    {
        using FileStream? stream = ConfinedFile.TryOpenRead(Root, relative, 1024 * 1024, out long length);
        Assert.NotNull(stream);
        byte[] buffer = new byte[length];
        stream.ReadExactly(buffer);
        return buffer;
    }

    void IDisposable.Dispose() => _directory.Delete(recursive: true);
}
