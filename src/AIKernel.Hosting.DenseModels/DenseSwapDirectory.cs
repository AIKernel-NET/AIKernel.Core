namespace AIKernel.Hosting;

internal static class DenseSwapDirectory
{
    internal static void Validate(string modelRoot, string path)
    {
        if (ModelAssetPaths.Contains(modelRoot, path) || ModelAssetPaths.Contains(path, modelRoot))
            throw new InvalidDataException("SwapDirectory must not overlap ModelRoot. Use a separate private directory.");

        try
        {
            ModelAssetPaths.RequirePhysicalDirectory(path, "Swap", allowMissing: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"SwapDirectory is not accessible: {error.Message}", error);
        }
    }

    internal static string Create(string modelRoot, string root)
    {
        string? catalogDirectory = null;
        try
        {
            Directory.CreateDirectory(root);
            Validate(modelRoot, root);
            var privatePath = Path.Combine(root, $"aikernel-dense-{Guid.NewGuid():N}");
            if (Path.Exists(privatePath)) throw new IOException("The catalog swap directory already exists.");
            Directory.CreateDirectory(privatePath);
            catalogDirectory = privatePath;

            using (var probe = new FileStream(Path.Combine(privatePath, "write-probe"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None, bufferSize: 4096, options: FileOptions.DeleteOnClose))
            {
                probe.WriteByte(0);
                probe.Flush(flushToDisk: true);
            }
            return privatePath;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (catalogDirectory is not null) RemoveIfEmpty(catalogDirectory);
            throw new InvalidDataException($"SwapDirectory is not writable: {error.Message}", error);
        }
    }

    internal static void RemoveIfEmpty(string path)
    {
        try
        {
            Directory.Delete(path, recursive: false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Retain nonempty or inaccessible directories for the operator to inspect.
        }
    }
}
