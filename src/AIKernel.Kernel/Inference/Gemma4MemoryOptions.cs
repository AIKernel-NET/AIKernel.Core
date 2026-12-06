namespace AIKernel.Kernel.Inference;

/// <summary>CPU weight paging through AIKernel virtual memory. Budgets are decimal bytes.</summary>
public record GgufMemoryOptions
{
    internal bool SelectFastestSingle { get; init; }
    internal IReadOnlyDictionary<int, long>? CudaPageBudgets { get; init; }

    internal TensorPageStore OpenDense(IEnumerable<ModelTensor> tensors, GgufWeights file)
        => PagedWeightSetup.Open(tensors, this, file.BackingHandle);

    internal TensorPageStore OpenSnapshot(FileStream file, IEnumerable<ModelTensor> tensors)
        => PagedWeightSetup.Open(tensors, this, file.SafeFileHandle);

    internal GgufPagedWeights OpenExperts(IEnumerable<GgufWeights.Tensor> tensors, GgufWeights file)
        => PagedWeightSetup.OpenExperts(tensors, this, file.BackingHandle);

    internal GgufPagedWeights CreateExpertStore(IEnumerable<GgufWeights.Tensor> tensors,
        Microsoft.Win32.SafeHandles.SafeFileHandle handle) => ExpertFrequency.Enabled
        ? new FrequencyPagedWeights(handle, tensors, this)
        : new GgufPagedWeights(handle, tensors, this, 1 << 20);

    /// <summary>Opt-in retention for paged GPT-OSS experts. Its allowance is part of WeightCacheBytes.</summary>
    public ExpertFrequencyOptions ExpertFrequency
    {
        get;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            field = value;
        }
    } = new();

    /// <summary>Optional CPU weight read-ahead within the resident-memory budget.</summary>
    public WeightPrefetchOptions Prefetch { get; init; } = new();
    /// <summary>Process RSS ceiling checked at admission and page boundaries. Not an OS cgroup limit.</summary>
    public long MaximumResidentBytes{get;init;}=7_000_000_000;
    /// <summary>Bounded RAM cache for encoded weights; remaining pages use the original GGUF on disk.</summary>
    public long WeightCacheBytes{get;init;}=5_000_000_000;
    /// <summary>Requested buffer capacity to allocate before paging starts. Zero allocates on demand.
    /// The actual reservation is limited to whole pages that fit the model, cache, and process headroom.</summary>
    public long InitialWeightCacheBytes { get; init; }
    /// <summary>Headroom for tokenizer, shared KV, activations, runtime and transient buffers.</summary>
    public long RuntimeReserveBytes{get;init;}=1_000_000_000;
    /// <summary>Private directory for virtual-memory storage. Immutable weights need no duplicate swap copy.</summary>
    public required string SwapDirectory{get;init;}
}

/// <summary>Resident-memory limits for Gemma 4 CPU inference.</summary>
public sealed record Gemma4MemoryOptions : GgufMemoryOptions;
