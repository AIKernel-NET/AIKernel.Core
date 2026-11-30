using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

/// <summary>Checks GGUF structure and binds template evidence before mapping or retaining a backing handle.</summary>
internal sealed record GgufAdmission(GgufDirectory Directory, ModelTemplateAdmission Templates)
{
    internal static GgufAdmission Read(Stream stream, ModelMount? mount, ModelTemplateAdmission? expected = null,
        GgufReadLimits? limits = null)
    {
        var directory = GgufDirectory.Read(stream, limits);
        directory.VerifyEndOfTensorData(stream);
        var templates = ModelTemplateAdmission.Inspect(mount, directory);
        expected?.Verify(templates);
        return new(directory, templates);
    }

    internal static (FileStream Stream, GgufAdmission Evidence) OpenStandalone(string path)
    {
        string fullPath = Path.GetFullPath(path);
        using var source = File.OpenRead(fullPath);
        using var sidecars = new ModelMount(Path.GetDirectoryName(fullPath)!);
        SnapshotDiscovery.AddTemplateFiles(sidecars, CancellationToken.None);
        var inspected = Read(source, sidecars);
        var stable = MountPaths.OpenStable(source, sidecars.RemainingCopyBytes, CancellationToken.None);
        try { return (stable, Read(stable, sidecars, inspected.Templates)); }
        catch { stable.Dispose(); throw; }
    }
}
