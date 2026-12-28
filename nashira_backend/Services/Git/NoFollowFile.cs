using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace nashira_backend.Services.Git;

// Writes a file under a root directory without following a symbolic link anywhere on the way, and without
// a gap between checking a path and using it.
//
// On Linux (x64 and arm64) every segment is opened relative to the descriptor of its parent with
// O_NOFOLLOW (directories also with O_DIRECTORY), missing directories are created with mkdirat relative to
// that same descriptor, and the file itself is opened with openat(O_NOFOLLOW | O_CREAT). Once a directory
// descriptor is open, replacing that directory's name with a link no longer changes what the next openat
// resolves against, so a link swapped in after the earlier inspection is refused (ELOOP / ENOTDIR) instead
// of followed. The root itself is opened normally: it is the deployment's directory.
//
// Elsewhere (no openat available) the caller's segment inspection is the only protection, and that leaves
// the check-to-use window open; Write reports that it is not race-resistant so the caller can say so.
//
// Residual: a hard link inside the tree to a file outside it is written through (O_NOFOLLOW does not apply
// to hard links). Git checkout never creates hard links and the API cannot, so only another writer with
// direct access to the working copy could plant one.
internal static class NoFollowFile
{
    public static bool RaceResistant =>
        OperatingSystem.IsLinux() && Flags.ForCurrentArchitecture() is not null;

    public enum Outcome { Written, Link, NotADirectory, Failed }

    /// <summary>
    /// Creates or truncates <paramref name="relative"/> (forward slashes, already normalized) under
    /// <paramref name="root"/> and writes <paramref name="content"/>.
    /// </summary>
    public static Outcome Write(string root, string relative, byte[] content)
    {
        if (!RaceResistant) return WriteUnprotected(root, relative, content);
        var f = Flags.ForCurrentArchitecture()!;
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return Outcome.Failed;

        var dir = Native.open(root, f.ReadOnly | f.Directory | f.CloseOnExec, 0);
        if (dir < 0) return Outcome.Failed;
        try
        {
            for (var i = 0; i < segments.Length - 1; i++)
            {
                var next = OpenDirectory(dir, segments[i], f, out var outcome);
                if (next < 0) return outcome;
                Native.close(dir);
                dir = next;
            }

            var fd = Native.openat(dir, segments[^1], f.WriteOnly | f.Create | f.Truncate | f.NoFollow | f.CloseOnExec, Convert.ToInt32("644", 8));
            if (fd < 0) return Classify(Marshal.GetLastPInvokeError());
            using var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            using var stream = new FileStream(handle, FileAccess.Write);
            stream.Write(content);
            stream.Flush();
            return Outcome.Written;
        }
        finally
        {
            if (dir >= 0) Native.close(dir);
        }
    }

    private static int OpenDirectory(int parent, string name, Flags f, out Outcome outcome)
    {
        outcome = Outcome.Failed;
        var dirFlags = f.ReadOnly | f.Directory | f.NoFollow | f.CloseOnExec;
        var fd = Native.openat(parent, name, dirFlags, 0);
        if (fd >= 0) return fd;
        var errno = Marshal.GetLastPInvokeError();
        if (errno != Errno.NoEntry)
        {
            outcome = ClassifyDirectory(parent, name, errno);
            return -1;
        }
        if (Native.mkdirat(parent, name, Convert.ToInt32("755", 8)) != 0 && Marshal.GetLastPInvokeError() != Errno.Exists)
            return -1;
        // Opened again with O_NOFOLLOW: if something else won the race and put a link there, it is refused.
        fd = Native.openat(parent, name, dirFlags, 0);
        if (fd < 0) outcome = ClassifyDirectory(parent, name, Marshal.GetLastPInvokeError());
        return fd;
    }

    // O_DIRECTORY | O_NOFOLLOW on a link to a directory fails with ENOTDIR on Linux, the same error a file
    // gives; readlinkat tells the two apart (both are refused either way).
    private static Outcome ClassifyDirectory(int parent, string name, int errno)
    {
        if (errno == Errno.NotDirectory)
        {
            var buffer = new byte[1];
            return Native.readlinkat(parent, name, buffer, (nuint)buffer.Length) >= 0 ? Outcome.Link : Outcome.NotADirectory;
        }
        return Classify(errno);
    }

    private static Outcome Classify(int errno) => errno switch
    {
        Errno.Loop => Outcome.Link,
        Errno.NotDirectory => Outcome.NotADirectory,
        _ => Outcome.Failed,
    };

    private static Outcome WriteUnprotected(string root, string relative, byte[] content)
    {
        try
        {
            var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
            var parent = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllBytes(absolute, content);
            return Outcome.Written;
        }
        catch (Exception)
        {
            return Outcome.Failed;
        }
    }

    private static class Errno
    {
        public const int NoEntry = 2;
        public const int Exists = 17;
        public const int NotDirectory = 20;
        public const int Loop = 40;
    }

    // open(2) flag values differ between architectures (O_DIRECTORY and O_NOFOLLOW in particular).
    private sealed record Flags(int ReadOnly, int WriteOnly, int Create, int Truncate, int Directory, int NoFollow, int CloseOnExec)
    {
        private static readonly Flags X64 = new(0, 1, 0x40, 0x200, 0x10000, 0x20000, 0x80000);
        private static readonly Flags Arm64 = new(0, 1, 0x40, 0x200, 0x4000, 0x8000, 0x80000);

        public static Flags? ForCurrentArchitecture() => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => X64,
            Architecture.Arm64 => Arm64,
            _ => null,
        };
    }

    private static class Native
    {
        [DllImport("libc", SetLastError = true)]
        public static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

        [DllImport("libc", SetLastError = true)]
        public static extern int openat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

        [DllImport("libc", SetLastError = true)]
        public static extern int mkdirat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

        [DllImport("libc", SetLastError = true)]
        public static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        public static extern nint readlinkat(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, byte[] buf, nuint bufsiz);
    }
}
