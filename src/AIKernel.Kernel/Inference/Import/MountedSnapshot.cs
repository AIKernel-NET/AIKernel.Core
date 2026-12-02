using System.Text.Json;
using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal static class MountedSnapshot
{
    internal static DenseRegistrationDocument Inspect(ModelMount mount,CancellationToken token)
    {
        var templates = ModelTemplateAdmission.Inspect(mount);
        var revision = SnapshotTrust.Verify(mount, token);
        templates = templates with { Revision = ModelRevisionEvidence.FromMount(mount, revision) };
        using var config = mount.Json("config.json");
        var c = config.RootElement;
        SnapshotFamily.CheckMetadata(c);
        var doc = Describe(mount, SnapshotFamily.ModelId(c), revision, ConfigShape(c), templates);
        VerifyLayout(doc, c);
        return doc;
    }

    private static MountedDocument Describe(ModelMount mount, string modelId, string revision, Qwen3ModelDefinition shape,
        ModelTemplateAdmission templates)
    {
        return new MountedDocument(new(modelId,revision,mount.Format,revision,mount.PrimaryFile.Digest,
            mount.Files["tokenizer.json"].Digest,new(shape.Width,shape.Hidden,shape.Heads,shape.KvHeads,shape.HeadSize,shape.LayerCount,shape.Epsilon)),
            mount, null, templates);
    }

    private static void VerifyLayout(MountedDocument doc, JsonElement config)
    {
        var mount = doc.Mount;
        using var files = MountedSnapshotFiles.Acquire(mount);
        CheckTensors(files, mount.Format, doc.Shape, config);
        _ = SnapshotFamily.Tokenizer(files);
    }

    private static void CheckTensors(SnapshotFiles files, string format, DenseRegistrationShape shape, JsonElement config)
    {
        var tensors = SnapshotSource.Tensors(files, format);
        DenseTensorChecks.Snapshot(tensors, shape, config.GetProperty("vocab_size").GetInt32(), SnapshotFamily.ModelId(config) != SnapshotFamily.SmolId);
    }

    internal static Qwen3ModelDefinition ConfigShape(JsonElement c) => SnapshotFamily.Shape(c);
}
