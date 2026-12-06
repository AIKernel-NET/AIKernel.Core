using AIKernel.Kernel.Memory;

namespace AIKernel.Kernel.Inference;

/// <summary>A loaded text graph. Each request owns its generation state and observes the caller's cancellation.</summary>
public interface IModelSession : IDisposable
{
    /// <summary>The execution backend actually opened for this graph.</summary>
    string ExecutionBackend { get; }
    /// <summary>Generates a bounded greedy reply with the registered tokenizer and chat template.</summary>
    Task<CpuGeneration> GenerateAsync(string system, string user, int maxNewTokens = 128,
        CancellationToken cancellationToken = default);
}

/// <summary>A checked graph definition. Placement is resolved once when the session opens.</summary>
public interface IModelRegistration<out T> where T : IModelSession
{
    /// <summary>Opens the registered graph within the host and optional accelerator budgets.</summary>
    T OpenSession(string path, int threads = 4, int context = 1024,
        GgufMemoryOptions? memory = null, long? deviceBudgetBytes = null);
}

/// <summary>Built-in graph registrations validated against checkpoint metadata.</summary>
public static class ModelRegistration
{
    /// <summary>The tied-embedding E2B text graph with per-layer input and shared KV.</summary>
    public static IModelRegistration<GemmaTextSession> Gemma4E2B { get; } = new GemmaRegistration();

    /// <summary>The MXFP4 20B expert graph with Harmony final-channel generation.</summary>
    public static IModelRegistration<MixtureModelSession> GptOss20B { get; } = new ExpertRegistration();

    private sealed class GemmaRegistration : IModelRegistration<GemmaTextSession>
    {
        public GemmaTextSession OpenSession(string path, int threads, int context,
            GgufMemoryOptions? memory, long? deviceBudgetBytes) =>
            ModelPlacement.OpenGemma(path, threads, context, memory, PlacementBudget.Resolve(deviceBudgetBytes));
    }

    private sealed class ExpertRegistration : IModelRegistration<MixtureModelSession>
    {
        public MixtureModelSession OpenSession(string path, int threads, int context,
            GgufMemoryOptions? memory, long? deviceBudgetBytes)
        {
            _ = PlacementBudget.Resolve(deviceBudgetBytes);
            return new MixtureModelSession(path, threads, context, memory);
        }
    }
}

internal static class ModelPlacement
{
    internal static DenseModelSession OpenDense(DenseCheckpoint checkpoint, int threads, int context,
        GgufMemoryOptions? memory, long budget)
        => DenseDispatch.Open(checkpoint, threads, context, memory, budget);

    internal static GemmaTextSession OpenGemma(string path, int threads, int context,
        GgufMemoryOptions? memory, long budget)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget);
        long fileLimit = memory is null ? 4L << 30 : 6L << 30;
        if (memory is null && budget > 0 && new FileInfo(path).Length <= budget)
        {
            var count = CudaVirtualMemoryDevice.GetDeviceCount();
            if (count.IsSuccess && count.Value > 0)
            {
                var candidates = new List<(int Ordinal, long Ticks)>();
                for (int ordinal = 0; ordinal < count.Value; ordinal++)
                {
                    try { candidates.Add((ordinal, count.Value == 1 ? 0 : DenseDeviceSelection.MeasureCuda(ordinal))); }
                    catch (Exception error) when (DenseDevices.Unavailable(error))
                    {
                        DensePlacementEvents.Log.Device("CUDA", ordinal, error.GetType().Name);
                    }
                }
                foreach (var device in candidates.OrderBy(candidate => candidate.Ticks))
                {
                    try
                    {
                        return new(path, threads, context, fileLimit, new Gemma4ExecutionOptions
                        {
                            Backend = Gemma4Backend.CudaResident, CudaDeviceOrdinal = device.Ordinal,
                            MaximumResidentGpuBytes = budget
                        });
                    }
                    catch (Exception error) when (DenseDevices.IsAdmissionFailure(error))
                    {
                        DensePlacementEvents.Log.Device("CUDA", device.Ordinal, error.GetType().Name);
                    }
                }
            }
        }
        return new(path, threads, context, fileLimit, new Gemma4ExecutionOptions { Memory = HostMemory(memory) });
    }

    private static Gemma4MemoryOptions? HostMemory(GgufMemoryOptions? memory) =>
        memory is null ? null : new()
        {
            MaximumResidentBytes = memory.MaximumResidentBytes, WeightCacheBytes = memory.WeightCacheBytes,
            InitialWeightCacheBytes = memory.InitialWeightCacheBytes, RuntimeReserveBytes = memory.RuntimeReserveBytes,
            SwapDirectory = memory.SwapDirectory
        };
}
