using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Kleidouchos;

/// <summary>
/// The <c>file</c> provider: one file per secret under a directory. The setting <c>dir</c> is required;
/// <c>fileFor</c>, given in code as a <c>Func&lt;string, string&gt;</c>, maps a name to its file and is
/// optional. Every call reads afresh, so a mounted Kubernetes Secret's updates are seen. A name, or a
/// mapped path, that leads outside <c>dir</c>, symlinks included, or that holds a NUL byte, is
/// <see cref="ErrorKind.NotFound"/>. A <c>dir</c> that cannot be opened as a directory is
/// <see cref="ErrorKind.Unavailable"/>; a file that may not be read is <see cref="ErrorKind.Denied"/>.
/// </summary>
/// <remarks>
/// A set writes a new file, <c>0600</c>, whose name begins with <c>..</c>, syncs it, then renames it into
/// place, and makes the folders it needs, <c>0700</c>. A delete removes the file, or the symlink at the name,
/// and leaves folders. A list gives every regular file under <c>dir</c>, and a symlink to one inside it,
/// leaving out entries whose name begins with <c>..</c>; with <c>fileFor</c>, it is unsupported. A file keeps
/// one value, so a read of the previous value is unsupported.
/// </remarks>
internal sealed class FileProvider : IProvider
{
    private const int MaxLinks = 40;
    private const int Enotdir = 20;
    private const int Erofs = 30;

    private readonly string _dir;
    private readonly Func<string, string>? _fileFor;

    private FileProvider(string dir, Func<string, string>? fileFor)
    {
        _dir = dir;
        _fileFor = fileFor;
    }

    internal static IProvider Create(Config config)
    {
        var dir = config.GetString("dir");
        if (string.IsNullOrEmpty(dir))
        {
            throw new KleidouchosException(ErrorKind.InvalidConfig, "missing setting \"dir\"");
        }

        return new FileProvider(dir, config.GetCode<Func<string, string>>("fileFor"));
    }

    public Task<Secret> GetAsync(string name, GetOptions options, CancellationToken cancellationToken) =>
        Task.Run(() => new Secret(Read(name)), cancellationToken);

    public Task SetAsync(string name, ReadOnlyMemory<byte> value, CallOptions options, CancellationToken cancellationToken)
    {
        var copy = value.ToArray();
        return Task.Run(() => Write(name, copy), cancellationToken);
    }

    public Task DeleteAsync(string name, CallOptions options, CancellationToken cancellationToken) =>
        Task.Run(() => Remove(name), cancellationToken);

    public Task<IReadOnlyList<string>> ListAsync(string prefix, CallOptions options, CancellationToken cancellationToken) =>
        _fileFor is not null
            ? Task.FromException<IReadOnlyList<string>>(new KleidouchosException(ErrorKind.Unsupported, "a store with fileFor cannot list, as a path cannot be turned back into a name"))
            : Task.Run<IReadOnlyList<string>>(Listing, cancellationToken);

    private static KleidouchosException NotFound(string name) => new(ErrorKind.NotFound, $"no secret \"{name}\"");

    /// <summary>The error of a read, write or delete of <paramref name="name"/> that failed.</summary>
    private static KleidouchosException Failed(string name, string doing, Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => NotFound(name),
        UnauthorizedAccessException => new(ErrorKind.Denied, $"no permission to {doing} \"{name}\"", error),
        IOException { HResult: Erofs } => new(ErrorKind.Denied, $"no permission to {doing} \"{name}\"", error),
        IOException { HResult: Enotdir } => NotFound(name),
        _ => new(ErrorKind.Unavailable, $"cannot {doing} \"{name}\"", error),
    };

    private static bool Absent(Exception error) =>
        error is FileNotFoundException or DirectoryNotFoundException or IOException { HResult: Enotdir };

    /// <summary>
    /// The path <paramref name="file"/> leads to beneath the directory, cleaned of <c>.</c> and <c>..</c> by name
    /// alone, as parts; null when it is absolute, leads outside, is the directory itself, or holds a NUL byte,
    /// which no path can.
    /// </summary>
    private static string[]? Beneath(string file)
    {
        if (file.Contains('\0', StringComparison.Ordinal) || file.StartsWith('/'))
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var part in file.Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    return null;
                }

                parts.RemoveAt(parts.Count - 1);
            }
            else
            {
                parts.Add(part);
            }
        }

        return parts.Count == 0 ? null : [.. parts];
    }

    private string[] Parts(string name)
    {
        var file = _fileFor is null ? name : _fileFor(name) ?? throw new KleidouchosException(ErrorKind.InvalidConfig, "fileFor gave no path");
        return Beneath(file) ?? throw NotFound(name);
    }

    /// <summary>dir's real path; <see cref="ErrorKind.Unavailable"/> when it cannot be opened as a directory.</summary>
    private string Root()
    {
        var real = RealPath(_dir);
        return real is not null && Directory.Exists(real)
            ? real
            : throw new KleidouchosException(ErrorKind.Unavailable, "cannot open the directory");
    }

    private byte[] Read(string name)
    {
        var parts = Parts(name);
        var root = Root();
        try
        {
            var path = Path.Join(root, string.Join('/', parts));
            // A loop of links ends in an error of the system's, as it does in the other languages, not in a missing file.
            var resolved = RealPath(path) ?? throw new IOException("too many levels of symbolic links");
            var real = System.IO.File.Exists(resolved) || Directory.Exists(resolved) ? resolved : throw new FileNotFoundException();
            if (!Inside(real, root) || Directory.Exists(real))
            {
                throw NotFound(name);
            }

            using var handle = System.IO.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // The check and the open are two steps, so on Linux the opened file is checked too: a directory
            // swapped for a link between them cannot lead the read outside dir.
            // shortcut: elsewhere a directory swapped for a link between them is followed; upgrade if dir may be written by an attacker there.
            if (OperatingSystem.IsLinux() && !Inside(OpenedAt(handle), root))
            {
                throw NotFound(name);
            }

            return ReadAll(handle);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Failed(name, "read", error);
        }
    }

    private void Write(string name, byte[] value)
    {
        var parts = Parts(name);
        var root = Root();
        try
        {
            using var folder = FolderOf(root, parts[..^1], make: true) ?? throw NotFound(name);
            var target = Path.Join(folder.Path, parts[^1]);
            if (LeadsOutside(target, root) || IsFolder(target))
            {
                throw NotFound(name);
            }

            // Its name begins with .., as names list leaves out do.
            var temp = Path.Join(folder.Path, "..kleidouchos-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)));
            var created = false;
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    BufferSize = 0,
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var stream = new FileStream(temp, options))
                {
                    created = true;

                    // Checked where it really is before a byte goes in: its folder may have moved since.
                    if (OperatingSystem.IsLinux() && !Inside(OpenedAt(stream.SafeFileHandle), root))
                    {
                        throw NotFound(name);
                    }

                    stream.Write(value);

                    // On disk before the rename, so a crash cannot lose a write reported done.
                    stream.Flush(flushToDisk: true);
                }

                System.IO.File.Move(temp, target, overwrite: true);
            }
            catch
            {
                if (created)
                {
                    TryDelete(temp);
                }

                throw;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Failed(name, "write", error);
        }
    }

    private void Remove(string name)
    {
        var parts = Parts(name);
        var root = Root();
        try
        {
            Folder? folder;
            try
            {
                folder = FolderOf(root, parts[..^1], make: false);
            }
            catch (Exception error) when (Absent(error))
            {
                // Nothing is there to delete.
                return;
            }

            if (folder is null)
            {
                throw NotFound(name);
            }

            using (folder)
            {
                var target = Path.Join(folder.Path, parts[^1]);
                if (LeadsOutside(target, root))
                {
                    throw NotFound(name);
                }

                // A folder is not a secret: nothing to delete, and it stays. A link, not followed, is unlinked like a file.
                if (!IsFolder(target))
                {
                    System.IO.File.Delete(target);
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!Absent(error))
            {
                throw Failed(name, "delete", error);
            }
        }
    }

    private List<string> Listing()
    {
        var root = Root();
        var names = new List<string>();
        try
        {
            using var top = OpenFolder(root, root) ?? throw new DirectoryNotFoundException();
            Walk(top, root, string.Empty, names);
        }
        catch (UnauthorizedAccessException error)
        {
            throw new KleidouchosException(ErrorKind.Denied, "no permission to list the directory", error);
        }
        catch (IOException error)
        {
            throw new KleidouchosException(ErrorKind.Unavailable, "cannot list the directory", error);
        }

        return names;
    }

    /// <summary>
    /// Adds to <paramref name="names"/> every regular file in <paramref name="folder"/> and the folders under it,
    /// and every symlink to one inside <paramref name="root"/>, as <paramref name="prefix"/> and its path from
    /// <paramref name="folder"/>.
    /// </summary>
    private static void Walk(Folder folder, string root, string prefix, List<string> names)
    {
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder.Path))
        {
            var part = Path.GetFileName(entry);

            // Kubernetes' own entries, and writes not yet in place, begin with ..
            if (part.StartsWith("..", StringComparison.Ordinal))
            {
                continue;
            }

            var name = prefix + part;
            if (LinkOf(entry) is not null)
            {
                // A link counts when it leads to a file inside dir; one to a folder is not followed.
                var real = ResolveStrict(entry);
                if (real is not null && Inside(real, root) && System.IO.File.Exists(real))
                {
                    names.Add(name);
                }
            }
            else if (Directory.Exists(entry))
            {
                using var sub = OpenFolder(entry, root);
                if (sub is not null)
                {
                    Walk(sub, root, name + "/", names);
                }
            }
            else
            {
                names.Add(name);
            }
        }
    }

    /// <summary>A folder inside dir, checked, and the path to reach what is in it.</summary>
    private sealed class Folder : IDisposable
    {
        private nint _open;

        /// <param name="path">
        /// On Linux the folder is held open and reached through <c>/proc/self/fd</c>, which names the opened folder
        /// itself, not a path looked up again: a folder on the way swapped for a link afterwards cannot move what
        /// is reached through it.
        /// </param>
        /// <param name="open">The folder held open, or 0.</param>
        internal Folder(string path, nint open)
        {
            Path = path;
            _open = open;
        }

        internal string Path { get; }

        public void Dispose()
        {
            if (_open != 0)
            {
                Native.Close(_open);
                _open = 0;
            }
        }
    }

    /// <summary>Opens <paramref name="path"/> as a folder; null when it leads outside <paramref name="root"/>.</summary>
    private static Folder? OpenFolder(string path, string root)
    {
        // Checked before it is opened too, as opening a device outside dir can act on it.
        var real = ResolveStrict(path) ?? throw new DirectoryNotFoundException();
        if (!Inside(real, root))
        {
            return null;
        }

        if (!Directory.Exists(real))
        {
            throw new IOException("not a directory", Enotdir);
        }

        // shortcut: elsewhere a folder swapped for a link after this check is followed; upgrade if dir may be written by an attacker there.
        if (!OperatingSystem.IsLinux())
        {
            return new Folder(real, 0);
        }

        var open = Native.Open(path);
        if (open == 0)
        {
            throw WhyNotOpened(path);
        }

        var at = $"/proc/self/fd/{Native.Descriptor(open)}";
        if (LinkOf(at) is { } now && Inside(now, root))
        {
            return new Folder(at, open);
        }

        Native.Close(open);
        return null;
    }

    // The folder could not be opened; the framework's own call says why, as an exception.
    private static IOException WhyNotOpened(string path)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator();
            _ = entries.MoveNext();
        }
        catch (UnauthorizedAccessException error)
        {
            return new IOException("no permission to open the folder", error);
        }
        catch (IOException error)
        {
            return error;
        }

        return new IOException("cannot open the folder");
    }

    /// <summary>
    /// The folder <paramref name="parts"/> lead to from <paramref name="root"/>, reached one part at a time, each
    /// checked to be inside it; null when one leads outside. With <paramref name="make"/>, a missing folder is made.
    /// </summary>
    private static Folder? FolderOf(string root, string[] parts, bool make)
    {
        var current = OpenFolder(root, root);
        try
        {
            foreach (var part in parts)
            {
                if (current is null)
                {
                    return null;
                }

                var path = Path.Join(current.Path, part);
                Folder? next;
                try
                {
                    next = OpenFolder(path, root);
                }
                catch (Exception error) when (make && error is FileNotFoundException or DirectoryNotFoundException)
                {
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            Directory.CreateDirectory(path);
                        }
                        else
                        {
                            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                        }
                    }
                    catch (IOException)
                    {
                        // A mkdir makes nothing through a link, even one that leads nowhere: opening it says what it is.
                    }

                    next = OpenFolder(path, root);
                }

                current.Dispose();
                current = next;
            }

            var reached = current;
            current = null;
            return reached;
        }
        finally
        {
            current?.Dispose();
        }
    }

    private static bool IsFolder(string path) => Directory.Exists(path) && LinkOf(path) is null;

    private static void TryDelete(string path)
    {
        try
        {
            System.IO.File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // The write's own error is the one to report.
        }
    }

    private static bool Inside(string path, string root) =>
        path == root || path.StartsWith(root == "/" ? root : root + "/", StringComparison.Ordinal);

    /// <summary>Where a symlink points, as written; null for anything else, a missing path included.</summary>
    private static string? LinkOf(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The path that names the file <paramref name="handle"/> has open, wherever it now is.</summary>
    private static string OpenedAt(SafeFileHandle handle) =>
        LinkOf($"/proc/self/fd/{(int)handle.DangerousGetHandle()}") ?? string.Empty;

    /// <summary>
    /// <paramref name="path"/> with every symlink on it followed, the way <c>realpath</c> does, up to 40 links;
    /// a part that is not there is kept as it is. Null for a loop.
    /// </summary>
    internal static string? RealPath(string path)
    {
        var pending = new Stack<string>(Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse());
        var resolved = new List<string>();
        var links = 0;
        while (pending.Count > 0)
        {
            var part = pending.Pop();
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (resolved.Count > 0)
                {
                    resolved.RemoveAt(resolved.Count - 1);
                }

                continue;
            }

            var target = LinkOf("/" + string.Join('/', [.. resolved, part]));
            if (target is null)
            {
                resolved.Add(part);
                continue;
            }

            if (++links > MaxLinks)
            {
                return null;
            }

            if (target.StartsWith('/'))
            {
                resolved.Clear();
            }

            foreach (var piece in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse())
            {
                pending.Push(piece);
            }
        }

        return "/" + string.Join('/', resolved);
    }

    /// <summary><see cref="RealPath"/> of something that is there; null when it is not, or for a loop.</summary>
    private static string? ResolveStrict(string path)
    {
        var real = RealPath(path);
        return real is not null && (System.IO.File.Exists(real) || Directory.Exists(real)) ? real : null;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a symlink that leads outside <paramref name="root"/>. Its targets, a
    /// dangling link's included, are followed by hand as far as they go, up to 40 links. A rename and an unlink act
    /// on a link itself, so this only refuses the name, as a read does.
    /// </summary>
    private static bool LeadsOutside(string path, string root)
    {
        var at = path;
        for (var hops = 0; hops < MaxLinks; hops++)
        {
            if (ResolveStrict(at) is { } real)
            {
                return !Inside(real, root);
            }

            if (LinkOf(at) is not { } target)
            {
                // Not there: a missing entry passes, a dangling link's target is checked where it would be.
                return hops > 0 && !Inside(at, root);
            }

            var folder = Path.GetDirectoryName(at) ?? "/";
            at = Path.GetFullPath(target, RealPath(folder) ?? folder);
        }

        return true;
    }

    private static byte[] ReadAll(SafeFileHandle handle)
    {
        using var value = new MemoryStream();
        var buffer = new byte[8192];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            value.Write(buffer, 0, read);
            offset += read;
        }

        return value.ToArray();
    }
}
