using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

internal static class MountedDense
{
    internal static ModelMountTable.Lease Register(string path,CancellationToken token)
    {
        string full = Path.GetFullPath(path);
        if (Directory.Exists(full))
            return ModelLibrary.IsRoot(full)
                ? ModelLibrary.Select(full, p => RegisterDirectory(p, null, token), token)
                : RegisterDirectory(full, null, token);
        return RegisterFile(full, token);
    }

    private static ModelMountTable.Lease RegisterFile(string full, CancellationToken token)
    {
        if (!File.Exists(full)) throw new FileNotFoundException("The registered model was not found.",full);
        string directory = Path.GetDirectoryName(full)!;
        string name = Path.GetFileName(full);
        if (name == "model.onnx" && Path.GetFileName(directory) == "onnx")
            return RegisterDirectory(Directory.GetParent(directory)!.FullName,"onnx/model.onnx",token);
        return RegisterDirectory(directory,name,token);
    }

    private static ModelMountTable.Lease RegisterDirectory(string root,string? primary,CancellationToken token) =>
        ModelMountTable.Shared.Register(root,primary,mount => Inspect(mount,token),token);

    private static DenseRegistrationDocument Inspect(ModelMount mount, CancellationToken token)
    {
        try { return mount.Format == "gguf" ? MountedGguf.Inspect(mount) : MountedSnapshot.Inspect(mount,token); }
        catch (Exception e) when (e is System.Text.Json.JsonException or KeyNotFoundException or FormatException or OverflowException or InvalidOperationException)
        { throw new InvalidDataException("Malformed dense model metadata.", e); }
    }

    internal static DenseModelSession Open(ModelMountTable.Lease lease,int threads,int context,GgufMemoryOptions? memory,
        DenseModelRegistration? pin = null, long? deviceBudget = null)
    {
        var doc=(DenseRegistrationDocument)lease.Descriptor;
        if (pin is not null) CheckPin(pin._document,doc);
        var registration = new DenseModelRegistration(doc);
        var session = SnapshotRegistration.OpenSession(registration,Path.Combine(lease.Mount.Root,lease.Mount.Primary),
            threads,context,memory,deviceBudget);
        session.RegisteredModelId = doc.ModelId;
        return session;
    }

    internal static DenseModelSession OpenPinned(DenseModelRegistration pin, string path, int threads, int context,
        GgufMemoryOptions? memory, long? deviceBudget)
    {
        using var lease = Register(path, CancellationToken.None);
        return Open(lease, threads, context, memory, pin, deviceBudget);
    }

    internal static Qwen3CpuModel OpenCompatibility(DenseModelRegistration pin, string path, int threads, int context,
        GgufMemoryOptions? memory)
    {
        using var lease = Register(path, CancellationToken.None);
        var admitted = (DenseRegistrationDocument)lease.Descriptor;
        CheckPin(pin._document, admitted);
        return new Qwen3CpuModel(new DenseModelRegistration(admitted), Path.Combine(lease.Mount.Root, lease.Mount.Primary),
            threads, context, memory);
    }

    internal static void CheckPin(DenseRegistrationDocument pin,DenseRegistrationDocument actual)
    {
        if (pin.ReaderId != actual.ReaderId || pin.Shape != actual.Shape || pin.TokenizerSha256 != actual.TokenizerSha256)
            throw new InvalidDataException("Explicit profile conflicts with the mounted model.");
        var model = ((MountedDocument)actual).Mount;
        if (model.Primary.EndsWith(".index.json", StringComparison.Ordinal)) CheckLock(model, pin.WeightsSha256);
        else if (!StringComparer.OrdinalIgnoreCase.Equals(pin.WeightsSha256, actual.WeightsSha256))
            throw new InvalidDataException("Explicit weights pin differs from the mount.");
    }

    private static void CheckLock(ModelMount model, string expected)
    {
        var path = Path.Combine(model.Root, model.Primary + ".lock.json");
        using var stream = File.OpenRead(path);
        MountPaths.CheckOpened(stream.SafeFileHandle, model.Root, MountPaths.BlobRoot(model.Root));
        const long maximumLockBytes = 1024 * 1024;
        if (stream.Length > maximumLockBytes) throw new InvalidDataException("Model lock exceeds limit.");
        using var backing = MountPaths.OpenStable(stream, maximumLockBytes, CancellationToken.None);
        VerifyLock(backing, expected, model);
    }

    private static void VerifyLock(FileStream stream, string expected, ModelMount model)
    {
        ProfileReader.VerifyWeights(stream, expected);
        using var document = System.Text.Json.JsonDocument.Parse(stream,
            new System.Text.Json.JsonDocumentOptions { AllowDuplicateProperties = false });
        CheckAssets(document.RootElement, model);
    }

    private static void CheckAssets(System.Text.Json.JsonElement document, ModelMount model)
    {
        int count = 0;
        foreach (var item in model.Files)
        {
            if (item.Key != model.Primary && !item.Key.EndsWith(".safetensors", StringComparison.Ordinal)) continue;
            if (document.GetProperty(item.Key).GetString() != item.Value.Digest)
                throw new InvalidDataException("Explicit shard pin differs from its mounted file.");
            ++count;
        }
        if (document.GetPropertyCount() != count) throw new InvalidDataException("Unexpected model lock entries.");
    }
}
