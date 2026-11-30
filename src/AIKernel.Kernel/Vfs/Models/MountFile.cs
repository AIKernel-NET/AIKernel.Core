using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace AIKernel.Vfs.Models;

/// <summary>A byte identity and an open backing. Readers do not re-resolve model paths.</summary>
internal sealed class MountFile : IDisposable
{
    private readonly FileStream source;
    internal string Digest { get; }
    internal long Length => source.Length;

    private MountFile(FileStream source, string digest) => (this.source, Digest) = (source, digest);

    internal static MountFile Acquire(string path, string root, string? blobRoot, long maximumCopyBytes, CancellationToken token)
    {
        using var input = File.OpenRead(path);
        MountPaths.CheckOpened(input.SafeFileHandle, root, blobRoot);
        var backing = MountPaths.OpenStable(input, maximumCopyBytes, token);
        try
        {
            string digest = Hash(backing, token);
            backing.Position = 0;
            return new(backing, digest);
        }
        catch { backing.Dispose(); throw; }
    }

    private static string Hash(FileStream stream, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal void AppendDigest(IncrementalHash hash, string name)
    {
        hash.AppendData(System.Text.Encoding.UTF8.GetBytes(name + "\0"));
        hash.AppendData(Convert.FromHexString(Digest));
    }

    internal FileStream Open() => MountPaths.Reopen(source.SafeFileHandle);
    internal int Read(long offset, Span<byte> destination) => RandomAccess.Read(source.SafeFileHandle, destination, offset);
    public void Dispose() => source.Dispose();
}
