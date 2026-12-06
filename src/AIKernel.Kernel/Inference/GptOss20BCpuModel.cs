namespace AIKernel.Kernel.Inference;

/// <summary>Compatibility entry point for direct model construction through the 0.3 series.</summary>
[Obsolete("Use ModelRegistration.GptOss20B.OpenSession(...). This type will be removed in 0.4.", false)]
public sealed class GptOss20BCpuModel : MixtureModelSession
{
    /// <summary>Opens a GPT-OSS mixture-of-experts GGUF for CPU inference using the specified worker and context limits.</summary>
    /// <param name="modelPath">Path to the GGUF model file.</param>
    /// <param name="cpuThreads">CPU worker count for model operations.</param>
    /// <param name="contextTokens">Maximum token context for this session.</param>
    public GptOss20BCpuModel(string modelPath, int cpuThreads = 4, int contextTokens = 512)
        : base(modelPath, cpuThreads, contextTokens) { }

    /// <summary>Opens a GPT-OSS mixture-of-experts GGUF for CPU inference with optional weight paging and cache settings.</summary>
    /// <param name="modelPath">Path to the GGUF model file.</param>
    /// <param name="cpuThreads">CPU worker count for model operations.</param>
    /// <param name="contextTokens">Maximum token context for this session.</param>
    /// <param name="memory">GGUF memory options controlling the weight cache and paging.</param>
    public GptOss20BCpuModel(string modelPath, int cpuThreads, int contextTokens, GgufMemoryOptions? memory)
        : base(modelPath, cpuThreads, contextTokens, memory) { }
}
