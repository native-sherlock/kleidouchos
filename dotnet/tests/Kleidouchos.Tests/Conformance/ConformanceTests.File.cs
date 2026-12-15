using System.Globalization;
using System.Text.Json.Nodes;

namespace Kleidouchos.Tests.Conformance;

public partial class ConformanceTests
{
    private const UnixFileMode Folders = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode ReadOnlyFolders = UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    public static IEnumerable<TheoryDataRow<string>> FileCases() => Cases.For("file");

    [Theory]
    [MemberData(nameof(FileCases))]
    public async Task File(string name)
    {
        var c = Cases.Named(name);
        var tmp = Directory.CreateTempSubdirectory("kleidouchos-file-").FullName;
        try
        {
            var root = Path.Join(tmp, "dir");
            Directory.CreateDirectory(root);
            Put(root, c["seed"]?.AsObject());
            Put(tmp, c["outside"]?.AsObject());
            foreach (var (link, target) in c["symlinks"]?.AsObject() ?? [])
            {
                System.IO.File.CreateSymbolicLink(Path.Join(root, link), (string)target!);
            }

            if (c["readOnly"] is not null)
            {
                Assert.SkipWhen(Environment.IsPrivilegedProcess, "permissions do not stop root");
                foreach (var folder in FoldersOf(root))
                {
                    System.IO.File.SetUnixFileMode(folder, ReadOnlyFolders);
                }
            }

            var fixture = new Fixture
            {
                Settings = new JsonObject { ["provider"] = "file", ["dir"] = root },
                OperatorSet = changed =>
                {
                    Put(root, changed);
                    return Task.CompletedTask;
                },
                FileMode = path => Convert.ToString((int)(System.IO.File.GetUnixFileMode(Path.Join(root, path)) & (UnixFileMode)0x1FF), 8).PadLeft(4, '0'),
            };
            if (c["fileFor"] is JsonObject mapped)
            {
                var map = mapped.ToDictionary(p => p.Key, p => (string)p.Value!);
                fixture.Code["fileFor"] = new Func<string, string>(n => map.GetValueOrDefault(n, n));
            }

            await Runner.Run(c, Runner.Merge(fixture.Settings, c["config"]?.AsObject() ?? []), fixture);

            // A set or delete that reached a file outside dir would show here.
            var want = (c["outside"]?.AsObject() ?? []).ToDictionary(p => p.Key, p => Convert.ToBase64String(Cases.BytesOf(p.Value!)));
            Assert.Equal(want.OrderBy(p => p.Key, StringComparer.Ordinal), FilesOutside(tmp).OrderBy(p => p.Key, StringComparer.Ordinal));
        }
        finally
        {
            foreach (var folder in FoldersOf(tmp))
            {
                System.IO.File.SetUnixFileMode(folder, Folders);
            }

            Directory.Delete(tmp, recursive: true);
        }
    }

    /// <summary>Writes each value as a new file renamed into place, as an operator or Kubernetes does, so a watch never reads it half-written.</summary>
    private static void Put(string baseFolder, JsonObject? values)
    {
        foreach (var (name, value) in values ?? [])
        {
            var path = Path.Join(baseFolder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = Path.Join(Path.GetDirectoryName(path), "..operator-" + Path.GetFileName(path));
            System.IO.File.WriteAllBytes(temp, Cases.BytesOf(value!));
            System.IO.File.Move(temp, path, overwrite: true);
        }
    }

    private static List<string> FoldersOf(string root)
    {
        var folders = new List<string> { root };
        foreach (var entry in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
        {
            if (new FileInfo(entry).LinkTarget is null)
            {
                folders.Add(entry);
            }
        }

        return folders;
    }

    /// <summary>The files under the fixture's root that are not in <c>dir</c>, by path from it, with their bytes in base64.</summary>
    private static Dictionary<string, string> FilesOutside(string tmp)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var path in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(tmp, path).Replace('\\', '/');
            if (!relative.StartsWith("dir/", StringComparison.Ordinal) && new FileInfo(path).LinkTarget is null)
            {
                files[relative] = Convert.ToBase64String(System.IO.File.ReadAllBytes(path));
            }
        }

        return files;
    }
}
