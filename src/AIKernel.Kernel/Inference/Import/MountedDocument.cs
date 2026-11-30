using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal sealed record MountedDocument : DenseRegistrationDocument
{
    internal MountedDocument(DenseRegistrationDocument source, ModelMount mount, RotarySupplement? rotary, ModelTemplateAdmission templates)
        : base(source) => (Mount, Rotary, Templates) = (mount, rotary, templates);

    internal GgufWeights OpenGguf(bool map)
    {
        var stream = Mount.PrimaryFile.Open();
        try
        {
            var admitted = GgufAdmission.Read(stream, Mount, Templates);
            return new GgufWeights(stream, map, admitted with { Directory = Rotary!.Normalize(admitted.Directory) });
        }
        catch { stream.Dispose(); throw; }
    }

    internal ModelMount Mount { get; }
    internal RotarySupplement? Rotary { get; }
    internal ModelTemplateAdmission Templates { get; }
}

/// <summary>Acquires independent handles to the files verified by a mounted registration.</summary>
internal sealed class MountedSnapshotFiles : SnapshotFiles
{
    private MountedSnapshotFiles(string primary) : base(primary) { }

    internal static MountedSnapshotFiles Acquire(ModelMount mount)
    {
        var snapshot = new MountedSnapshotFiles(mount.Primary);
        try
        {
            foreach (var item in mount.Files)
                snapshot.streams.Add(item.Key, item.Value.Open());
            return snapshot;
        }
        catch { snapshot.Dispose(); throw; }
    }
}

internal static class SnapshotSource
{
    internal static SnapshotFiles Open(DenseRegistrationDocument profile)
    {
        if (profile is not MountedDocument mounted)
            throw new InvalidDataException("Registered snapshots must pass VFS admission before opening weights.");
        mounted.Templates.Verify(mounted.Mount);
        return MountedSnapshotFiles.Acquire(mounted.Mount);
    }

    internal static Dictionary<string, TensorSlice> Tensors(SnapshotFiles files, string reader)
    {
        if (reader != "onnx") return SnapshotTensors.ReadSafe(files);
        return files is MountedSnapshotFiles ? MountedOnnx.Read(files) : PinnedOnnxTensors.ReadOnnx(files);
    }
}
