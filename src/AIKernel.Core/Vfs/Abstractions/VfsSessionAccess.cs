using AIKernel.Vfs;

namespace AIKernel.Core.Vfs.Abstractions;

internal static class VfsSessionAccess
{
    internal static T Require<T>(this IVfsSessionHandle session) where T : class, IVfsSessionHandle
        => session as T ?? throw new NotSupportedException($"This VFS session does not support {typeof(T).Name}.");
}
