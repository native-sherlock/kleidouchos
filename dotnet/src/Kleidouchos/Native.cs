using System.Runtime.InteropServices;
using System.Text;

namespace Kleidouchos;

/// <summary>
/// The three calls of libc that hold a folder open on Linux: <c>opendir</c>, <c>dirfd</c> and
/// <c>closedir</c>. .NET opens no folder as a file, and <c>file</c> needs one open, to reach what is in it
/// through <c>/proc/self/fd</c> and not through a path that a link swapped in could lead elsewhere. They
/// are found in the process, which has libc, so no library name is guessed.
/// </summary>
internal static unsafe class Native
{
    private static readonly delegate* unmanaged<byte*, nint> OpenDir;
    private static readonly delegate* unmanaged<nint, int> DirFd;
    private static readonly delegate* unmanaged<nint, int> CloseDir;

    static Native()
    {
        if (OperatingSystem.IsLinux())
        {
            var libc = NativeLibrary.GetMainProgramHandle();
            OpenDir = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport(libc, "opendir");
            DirFd = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(libc, "dirfd");
            CloseDir = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport(libc, "closedir");
        }
    }

    /// <summary>Opens <paramref name="path"/> as a folder; 0 when it cannot be opened.</summary>
    internal static nint Open(string path)
    {
        var bytes = Encoding.UTF8.GetBytes(path + "\0");
        fixed (byte* text = bytes)
        {
            return OpenDir(text);
        }
    }

    /// <summary>The descriptor of an open folder.</summary>
    internal static int Descriptor(nint folder) => DirFd(folder);

    internal static void Close(nint folder) => _ = CloseDir(folder);
}
