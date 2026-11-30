using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AIKernel.Vfs.Models;

internal static class MountPaths
{
    internal static string? BlobRoot(string snapshot)
    {
        var revisions = Directory.GetParent(snapshot);
        if (revisions?.Name != "snapshots" || revisions.Parent is null) return null;
        var name = Path.GetFileName(snapshot);
        if (name.Length != 40 || !name.All(Uri.IsHexDigit)) return null;
        return Path.Combine(revisions.Parent.FullName, "blobs");
    }

    internal static void CheckOpened(SafeFileHandle handle, string root, string? blobs)
    {
        var actual = FinalPath(handle);
        if (Within(root, actual)) return;
        if (blobs is not null && Path.GetDirectoryName(actual) == blobs && Path.GetFileName(actual).All(Uri.IsHexDigit)) return;
        throw new InvalidDataException("Model asset resolves outside its snapshot or blob store.");
    }

    internal static bool Within(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static string FinalPath(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux())
            return File.ResolveLinkTarget(ProcPath(handle), false)?.FullName ?? throw new IOException("Cannot resolve the opened model file.");
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Local model mounts require Windows or Linux.");
        return WindowsPath(handle);
    }

    private static string WindowsPath(SafeFileHandle handle)
    {
        var path = new StringBuilder(32768);
        uint size = GetFinalPathNameByHandle(handle, path, (uint)path.Capacity, 0);
        if (size == 0 || size >= path.Capacity) throw new IOException("Cannot resolve the opened model file.", new Win32Exception());
        string name = path.ToString();
        if (name.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + name[8..];
        return name.StartsWith(@"\\?\", StringComparison.Ordinal) ? name[4..] : name;
    }

    // On Windows the source sharing mode denies writes and deletion. Linux permits a writer
    // to modify an open inode; isolate the verified bytes in an unlinked file on that platform.
    internal static FileStream OpenStable(FileStream input, long maximumCopyBytes, CancellationToken token)
    {
        if (OperatingSystem.IsWindows()) return Reopen(input.SafeFileHandle);
        token.ThrowIfCancellationRequested();
        long length = input.Length;
        ValidateCopyLength(length, maximumCopyBytes);
        var backing = TemporaryFile();
        try
        {
            File.Delete(backing.Name);
            var buffer = new byte[128 * 1024];
            input.Position = 0;
            long remaining = length;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = input.Read(buffer.AsSpan(0, (int)Math.Min(remaining, buffer.Length)));
                if (read == 0) throw ChangedDuringCopy();
                backing.Write(buffer, 0, read);
                remaining -= read;
            }
            if (input.Length != length) throw ChangedDuringCopy();
            backing.Flush();
            backing.Position = 0;
            return backing;
        }
        catch { backing.Dispose(); throw; }
    }

    internal static void ValidateCopyLength(long length, long maximumCopyBytes)
    {
        if (length > maximumCopyBytes)
            throw ModelRejections.Reject("model_mount_copy_limit", "Model candidate exceeds the Linux temporary backing byte limit.");
    }

    private static InvalidDataException ChangedDuringCopy() =>
        ModelRejections.Reject("model_asset_size_changed", "Model asset length changed while pinning its backing.");

    private static FileStream TemporaryFile()
    {
        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.Read,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        return new FileStream(path, options);
    }

    private static string ProcPath(SafeFileHandle handle) => "/proc/self/fd/" + handle.DangerousGetHandle();

    internal static FileStream Reopen(SafeFileHandle handle)
    {
        if (OperatingSystem.IsLinux()) return File.OpenRead(ProcPath(handle));
        var duplicate = ReOpenFile(handle, 0x80000000, 1, 0);
        if (!duplicate.IsInvalid) return new FileStream(duplicate, FileAccess.Read);
        duplicate.Dispose();
        throw new IOException("Cannot reopen verified model asset.", new Win32Exception());
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle ReOpenFile(SafeFileHandle handle, uint access, uint share, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint size, uint flags);
}
