namespace AIKernel.Kernel.Inference;

internal static class SnapshotRegistration
{
    internal static DenseModelSession OpenSession(DenseModelRegistration registration, string path, int threads, int context, GgufMemoryOptions? memory, long? budget)
        => ModelPlacement.OpenDense(new(path,registration),threads,context,memory,DeviceBudget(registration._document.ReaderId,budget));
    internal static void CheckDigest(string value) => SnapshotValidation.CheckDigest(value);
    internal static void Check(DenseRegistrationDocument document, string modelId)
    {
        if (document.ModelId != modelId || !Supported(document)) throw new InvalidDataException("Unknown registered model, reader or revision.");
    }
    private static bool Supported(DenseRegistrationDocument d) => d.ReaderId switch
    {
        "gguf" => d.Version == "Q1_0-1" && d.TokenizerVersion == "qwen2-bpe-1",
        "onnx" or "safetensors" => Matches(d, Revision(d)),
        _ => false
    };
    private static string Revision(DenseRegistrationDocument document) => SnapshotFamily.Revision(document);
    private static bool Matches(DenseRegistrationDocument d, string revision) =>
        revision.Length != 0 && d.Version == revision && d.TokenizerVersion == revision;

    internal static long DeviceBudget(string reader, long? requested)
        => DenseDeviceBudget.Resolve(reader, requested);
    internal static IDenseModelWeights Open(string path, int context, int? device, long budget, bool vulkan, bool q8,
        CudaQ8Kernel? kernel, GgufMemoryOptions? memory, DenseModelRegistration? registration,
        Action<FileStream, GgufDirectory>? verifyBacking = null)
    {
        if (registration is not null && verifyBacking is not null)
            throw new InvalidOperationException("A direct GGUF backing check cannot accompany a mounted registration.");
        var document = registration?._document;
        if (document is null || document.ReaderId == "gguf")
            return GgufDenseWeights.Open(path, context, device, budget, vulkan, q8, kernel, memory, registration, verifyBacking);
        if (q8 || device.HasValue) throw new NotSupportedException("Snapshot registration requires CPU FP32 activations.");
        return OpenHost(path, document, context, memory);
    }
    private static SnapshotWeights OpenHost(string path,DenseRegistrationDocument profile,int context,GgufMemoryOptions? memory)
        => SnapshotValidation.OpenValidated(path,profile,context,memory);
}
