namespace AIKernel.Hosting;

internal static class ModelAssetPaths
{
    internal static string ResolveRelative(string root, string path, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, field);
        if (Path.IsPathRooted(path) || (OperatingSystem.IsWindows() && path.Contains(':')))
            throw new InvalidDataException($"{field} must be relative to its configured root.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, root));
        if (!Contains(root, full)) throw new InvalidDataException($"{field} resolves outside its configured root.");
        return full;
    }

    internal static bool Contains(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    internal static void RequirePhysicalDirectory(string path, string label = "Model", bool allowMissing = false)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(directory.FullName);
            }
            catch (Exception error) when (allowMissing && error is (FileNotFoundException or DirectoryNotFoundException))
            {
                continue;
            }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"{label} directory '{directory.FullName}' is a symbolic link or junction. Specify its physical path.");
            if ((attributes & FileAttributes.Directory) == 0)
                throw new DirectoryNotFoundException($"'{directory.FullName}' is not a directory.");
        }
    }

    internal static string ResolveAsset(FileInfo file, string physicalRoot)
    {
        var attributes = File.GetAttributes(file.FullName);
        if ((attributes & FileAttributes.Directory) != 0)
            throw new IOException($"'{file.FullName}' is not a model file.");

        var target = (attributes & FileAttributes.ReparsePoint) != 0
            ? file.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? throw new IOException($"Cannot resolve model asset '{file.FullName}'.")
            : file.FullName;
        if (!Contains(physicalRoot, target)) throw new InvalidDataException($"Model asset '{file.FullName}' resolves outside the physical model root.");
        RequirePhysicalDirectory(Path.GetDirectoryName(target)!);
        return target;
    }

    internal static IEnumerable<long> ReadAssetLengths(string directory, string physicalRoot, CancellationToken cancellationToken)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.TryPop(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in current.EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo subdirectory)
                {
                    RequirePhysicalDirectory(subdirectory.FullName);
                    pending.Push(subdirectory);
                    continue;
                }

                var path = ResolveAsset((FileInfo)entry, physicalRoot);
                using var file = File.OpenRead(path);
                yield return file.Length;
            }
        }
    }
}
