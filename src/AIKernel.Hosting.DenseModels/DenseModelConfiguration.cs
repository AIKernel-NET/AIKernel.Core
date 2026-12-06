namespace AIKernel.Hosting;

/// <summary>Host-wide admission ceilings, expressed in bytes.</summary>
public sealed record ModelTierBudget
{
    /// <summary>Maximum total length of the registered download-directory assets.</summary>
    public required long SsdBytes { get; init; }

    /// <summary>Process resident-memory budget passed to Kernel paging.</summary>
    public required long RamBytes { get; init; }

    /// <summary>Catalog-wide resident CUDA weight-page ceiling in bytes. Use zero for CPU paging.</summary>
    public required long VramBytes { get; init; }

    /// <summary>NPU memory allowance. The current dense runtime requires zero.</summary>
    public required long NpuBytes { get; init; }
}

/// <summary>One dense model registered by its downloaded directory and pinned profile.</summary>
public sealed record DenseModelSource
{
    /// <summary>Identifier in the registration profile.</summary>
    public required string ModelId { get; init; }

    /// <summary>Directory relative to the physical model root. A dot selects the root itself.</summary>
    public required string DownloadDirectory { get; init; }

    /// <summary>Primary checkpoint relative to the download directory.</summary>
    public required string ModelFile { get; init; }

    /// <summary>Absolute path to the operator's trusted registration profile.</summary>
    public required string RegistrationFile { get; init; }

    /// <summary>Immutable source revision for a profile created by register_snapshot.py.</summary>
    public string? SnapshotRevision { get; init; }

    /// <summary>RAM reserved for encoded weight pages, in bytes.</summary>
    public required long WeightCacheBytes { get; init; }

    /// <summary>RAM allowance for workspaces and runtime state, in bytes.</summary>
    public required long RuntimeReserveBytes { get; init; }

    /// <summary>Per-model resident CUDA weight-page allowance within the catalog ceiling.</summary>
    public required long VramBytes { get; init; }

    /// <summary>Optional CUDA ordinal to resident weight-page budget in bytes. Requires a registered F32/Q1_0 GGUF.</summary>
    public IReadOnlyDictionary<int, long> CudaPageBudgets { get; init; } = new Dictionary<int, long>();

    /// <summary>Use auto, cpu, pool, or cuda followed by a colon and an authorized device ordinal.</summary>
    public string Placement { get; init; } = "auto";

    /// <summary>Maximum count of CPU workers per inference.</summary>
    public required int CpuThreads { get; init; }

    /// <summary>Context length passed to Kernel.</summary>
    public required int ContextTokens { get; init; }

    /// <summary>Maximum output tokens for the Hosting provider.</summary>
    public required int MaxOutputTokens { get; init; }
}

/// <summary>The SDK input produced by an application binding its own configuration schema.</summary>
public sealed record DenseModelConfiguration
{
    /// <summary>Absolute physical root chosen by the operator.</summary>
    public required string ModelRoot { get; init; }

    /// <summary>Absolute private directory for a catalog-specific paging subdirectory.</summary>
    public required string SwapDirectory { get; init; }

    /// <summary>Tier ceilings for this catalog.</summary>
    public required ModelTierBudget Budget { get; init; }

    /// <summary>Models to verify and mount. The current CPU paging path requires exactly one model.</summary>
    public required IReadOnlyList<DenseModelSource> Models { get; init; }
}
