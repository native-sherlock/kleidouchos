using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests;

public sealed class FileTests : IDisposable
{
    private static readonly string[] Values = ["one", "two"];

    private readonly string _tmp = Directory.CreateTempSubdirectory("kleidouchos-file-").FullName;

    private string Dir => Path.Join(_tmp, "dir");

    public void Dispose() => Directory.Delete(_tmp, recursive: true);

    private SecretStore Open(Func<string, string>? fileFor = null)
    {
        Directory.CreateDirectory(Dir);
        var config = new Config(new JsonObject { ["provider"] = "file", ["dir"] = Dir });
        return SecretStore.Open(fileFor is null ? config : config.With("fileFor", fileFor));
    }

    private static string Text(Secret secret) => Encoding.UTF8.GetString(secret.Bytes.Span);

    /// <summary>A shell loop that changes a folder of the test's again and again, until it is disposed.</summary>
    private sealed class Flipper : IDisposable
    {
        private readonly Process _shell;

        internal Flipper(string folder, string loop)
        {
            var start = new ProcessStartInfo("sh") { ArgumentList = { "-c", $"cd \"$1\" && while :; do {loop}; done", "sh", folder }, RedirectStandardError = true };
            _shell = Process.Start(start)!;
        }

        public void Dispose()
        {
            _shell.Kill(entireProcessTree: true);
            _shell.WaitForExit();
            _shell.Dispose();
        }
    }

    [Fact]
    public void AFileWithoutDirIsInvalidConfig()
    {
        foreach (var settings in new[] { new JsonObject { ["provider"] = "file" }, new JsonObject { ["provider"] = "file", ["dir"] = string.Empty }, new JsonObject { ["provider"] = "file", ["dir"] = 3 } })
        {
            var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(new Config(settings)));
            Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
        }
    }

    [Fact]
    public void AFileForThatIsNotAFunctionIsInvalidConfig()
    {
        var asData = new Config(new JsonObject { ["provider"] = "file", ["dir"] = Dir, ["fileFor"] = "myapp.db" });
        var wrongType = new Config(new JsonObject { ["provider"] = "file", ["dir"] = Dir }).With("fileFor", new Dictionary<string, string>());

        foreach (var config in new[] { asData, wrongType })
        {
            var error = Assert.Throws<KleidouchosException>(() => SecretStore.Open(config));
            Assert.Equal(ErrorKind.InvalidConfig, error.Kind);
        }
    }

    [Fact]
    public async Task ANameThatIsAbsoluteIsNotFoundEvenWhenTheSamePathIsInsideDir()
    {
        var store = Open();
        Directory.CreateDirectory(Path.Join(Dir, "etc"));
        await File.WriteAllTextAsync(Path.Join(Dir, "etc", "passwd"), "inside");

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("/etc/passwd"));

        Assert.Equal(ErrorKind.NotFound, error.Kind);
    }

    [Fact]
    public async Task AFileThatMayNotBeReadIsDeniedAndAFolderNameIsNotFound()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "permissions do not stop root");
        var store = Open();
        var path = Path.Join(Dir, "locked");
        await File.WriteAllTextAsync(path, "x");
        File.SetUnixFileMode(path, UnixFileMode.None);
        Directory.CreateDirectory(Path.Join(Dir, "folder"));

        var denied = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("locked"));
        var folder = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("folder"));

        Assert.Equal(ErrorKind.Denied, denied.Kind);
        Assert.Equal(ErrorKind.NotFound, folder.Kind);
    }

    [Fact]
    public async Task ASetThatFailsLeavesNoUnfinishedFileBehind()
    {
        var store = Open();
        Directory.CreateDirectory(Path.Join(Dir, "folder"));
        await File.WriteAllTextAsync(Path.Join(Dir, "plain"), "x");

        var onAFolder = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("folder", "v"u8.ToArray()));
        var belowAFile = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("plain/below", "v"u8.ToArray()));

        Assert.Equal(ErrorKind.NotFound, onAFolder.Kind);
        Assert.Equal(ErrorKind.NotFound, belowAFile.Kind);
        Assert.Equal(["folder", "plain"], Directory.EnumerateFileSystemEntries(Dir).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Join(Dir, "plain")));
    }

    [Fact]
    public async Task ASetThatCannotBeWrittenIsDeniedAndLeavesTheOldValueAndNoNewFile()
    {
        Assert.SkipWhen(Environment.IsPrivilegedProcess, "permissions do not stop root");
        var store = Open();
        await store.SetAsync("a", "one"u8.ToArray());
        File.SetUnixFileMode(Dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", "two"u8.ToArray()));
            Assert.Equal(ErrorKind.Denied, error.Kind);
        }
        finally
        {
            File.SetUnixFileMode(Dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(["a"], Directory.EnumerateFileSystemEntries(Dir).Select(Path.GetFileName));
        Assert.Equal("one", Text(await store.GetAsync("a")));
    }

    [Fact]
    public async Task ASetMakesTheFoldersItNeedsAndTheFileIsOnlyTheOwners()
    {
        var store = Open();

        await store.SetAsync("a/b/c", "v"u8.ToArray());

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Join(Dir, "a", "b", "c")));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Join(Dir, "a", "b")));
    }

    [Fact]
    public async Task AReadWhileAFileIsRenamedOverNeverGivesNotFound()
    {
        var store = Open();
        await store.SetAsync("a", "one"u8.ToArray());
        using var stop = new CancellationTokenSource();
        var writer = Task.Run(
            async () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i++)
                {
                    await store.SetAsync("a", Encoding.UTF8.GetBytes(i % 2 == 0 ? "two" : "one"));
                }
            },
            CancellationToken.None);

        try
        {
            for (var i = 0; i < 2000; i++)
            {
                Assert.Contains(Text(await store.GetAsync("a")), Values);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }
    }

    // A directory swapped for a link between the check and the read must not lead the read outside dir.
    [Fact]
    public async Task ADirectoryThatIsSwappedForALinkWhileReadingNeverReadsOutsideDir()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the opened file is checked on Linux");
        var store = Open();
        Directory.CreateDirectory(Path.Join(Dir, "sub"));
        Directory.CreateDirectory(Path.Join(_tmp, "outside"));
        await File.WriteAllTextAsync(Path.Join(Dir, "sub", "x"), "in");
        await File.WriteAllTextAsync(Path.Join(_tmp, "outside", "x"), "out");
        File.CreateSymbolicLink(Path.Join(Dir, "link"), "../outside");
        var outside = 0;
        var inside = 0;

        // sub is a folder inside dir, then a link to a folder outside it, and so on.
        using (new Flipper(Dir, "mv sub held; mv link sub; mv sub link; mv held sub"))
        {
            for (var i = 0; i < 2000; i++)
            {
                try
                {
                    if (Text(await store.GetAsync("sub/x")) == "out")
                    {
                        outside++;
                    }
                    else
                    {
                        inside++;
                    }
                }
                catch (KleidouchosException error)
                {
                    Assert.Equal(ErrorKind.NotFound, error.Kind);
                }
            }
        }

        Assert.Equal(0, outside);
        Assert.True(inside > 0, "no read ever reached the file");
    }

    // sub is a link to a folder inside dir, then to one outside it, and so on: a check of the path followed by
    // an act on it would reach outside dir.
    [Theory]
    [InlineData("set")]
    [InlineData("delete")]
    public async Task ALinkSwappedInWhileWritingOrDeletingNeverReachesOutsideDir(string call)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the opened folder is checked on Linux");
        var store = Open();
        Directory.CreateDirectory(Path.Join(Dir, "in"));
        Directory.CreateDirectory(Path.Join(_tmp, "outside"));
        await File.WriteAllTextAsync(Path.Join(_tmp, "outside", "x"), "out");
        File.CreateSymbolicLink(Path.Join(Dir, "sub"), "in");

        using (new Flipper(Dir, "ln -s ../outside next; mv -T next sub; ln -s in next; mv -T next sub"))
        {
            for (var i = 0; i < 2000; i++)
            {
                try
                {
                    await (call == "set" ? store.SetAsync("sub/x", "in"u8.ToArray()) : store.DeleteAsync("sub/x"));
                }
                catch (KleidouchosException error)
                {
                    Assert.Equal(ErrorKind.NotFound, error.Kind);
                }
            }
        }

        Assert.Equal(["x"], Directory.EnumerateFileSystemEntries(Path.Join(_tmp, "outside")).Select(Path.GetFileName));
        Assert.Equal("out", await File.ReadAllTextAsync(Path.Join(_tmp, "outside", "x")));
    }

    [Fact]
    public async Task AReadThroughASymlinkLoopIsUnavailableAsInEveryOtherLanguage()
    {
        var store = Open();
        File.CreateSymbolicLink(Path.Join(Dir, "a"), "b");
        File.CreateSymbolicLink(Path.Join(Dir, "b"), "a");

        var error = await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a"));

        Assert.Equal(ErrorKind.Unavailable, error.Kind);
    }

    [Fact]
    public async Task APathFromFileForThatLeadsOutsideIsNotFoundForEveryCall()
    {
        var store = Open(_ => "../outside");

        var errors = new[]
        {
            await Assert.ThrowsAsync<KleidouchosException>(() => store.GetAsync("a")),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.SetAsync("a", "v"u8.ToArray())),
            await Assert.ThrowsAsync<KleidouchosException>(() => store.DeleteAsync("a")),
        };

        Assert.All(errors, e => Assert.Equal(ErrorKind.NotFound, e.Kind));
        Assert.False(File.Exists(Path.Join(_tmp, "outside")));
    }
}
