using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal sealed record MountedDocument : DenseRegistrationDocument
{
    internal MountedDocument(DenseRegistrationDocument source, ModelMount mount, RotarySupplement? rotary)
        : base(source) => (Mount, Rotary) = (mount, rotary);

    internal GgufWeights OpenGguf(bool map)
        => Rotary!.Open(Mount.PrimaryFile, map);

    internal ModelMount Mount { get; }
    internal RotarySupplement? Rotary { get; }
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
    internal static SnapshotFiles Open(string path, DenseRegistrationDocument profile)
        => profile is MountedDocument mounted ? MountedSnapshotFiles.Acquire(mounted.Mount) : SnapshotFiles.Open(path, profile);

    internal static Dictionary<string, TensorSlice> Tensors(SnapshotFiles files, string reader)
    {
        if (reader != "onnx") return SnapshotTensors.ReadSafe(files);
        return files is MountedSnapshotFiles ? MountedOnnx.Read(files) : PinnedOnnxTensors.ReadOnnx(files);
    }
}
