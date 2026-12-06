namespace AIKernel.Kernel.Inference;

/// <summary>Compatibility entry point for direct model construction through the 0.3 series.</summary>
[Obsolete("Use ModelRegistration.Gemma4E2B.OpenSession(...). This type will be removed in 0.4.", false)]
public sealed class Gemma4E2BCpuModel : GemmaTextSession
{
    /// <summary>Opens a Gemma 4 E2B GGUF session after checking the file against the configured mapped-weight size limit.</summary>
    /// <param name="modelPath">Path to the GGUF model file.</param>
    /// <param name="cpuThreads">CPU worker count for model operations.</param>
    /// <param name="contextTokens">Maximum token context for this session.</param>
    /// <param name="maximumWeightBytes">Largest mapped GGUF file accepted, in bytes.</param>
    public Gemma4E2BCpuModel(string modelPath,int cpuThreads=4,int contextTokens=1024,long maximumWeightBytes=4L*1024*1024*1024)
        : base(modelPath, cpuThreads, contextTokens, maximumWeightBytes) { }

    /// <summary>Opens a Gemma 4 E2B GGUF session with an explicit execution backend and mapped-weight size limit.</summary>
    /// <param name="modelPath">Path to the GGUF model file.</param>
    /// <param name="cpuThreads">CPU worker count for model operations.</param>
    /// <param name="contextTokens">Maximum token context for this session.</param>
    /// <param name="maximumWeightBytes">Largest mapped GGUF file accepted, in bytes.</param>
    /// <param name="execution">Execution options selecting the backend and its runtime settings.</param>
    public Gemma4E2BCpuModel(string modelPath,int cpuThreads,int contextTokens,long maximumWeightBytes,Gemma4ExecutionOptions execution)
        : base(modelPath, cpuThreads, contextTokens, maximumWeightBytes, execution) { }
}
