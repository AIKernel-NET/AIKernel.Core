namespace AIKernel.Hosting;

/// <summary>Host-wide admission ceilings, expressed in bytes.</summary>
/// <param name="SsdBytes">Maximum total length of registered download-directory assets.</param>
/// <param name="RamBytes">Process resident-memory budget passed to Kernel paging.</param>
/// <param name="VramBytes">Maximum aggregate accelerator allowance declared by the models.</param>
/// <param name="NpuBytes">NPU memory allowance. The current dense runtime requires zero.</param>
public sealed record ModelTierBudget(long SsdBytes, long RamBytes, long VramBytes, long NpuBytes);

/// <summary>One dense model registered by its downloaded directory and pinned profile.</summary>
/// <param name="ModelId">Identifier in the registration profile.</param>
/// <param name="DownloadDirectory">Directory relative to the physical model root. A dot selects the root itself.</param>
/// <param name="ModelFile">Primary checkpoint relative to the download directory.</param>
/// <param name="RegistrationFile">Absolute path to the operator's trusted profile.</param>
/// <param name="WeightCacheBytes">RAM reserved for encoded weight pages.</param>
/// <param name="RuntimeReserveBytes">RAM allowance for workspaces and runtime state.</param>
/// <param name="VramBytes">Per-model accelerator allowance passed to Kernel.</param>
/// <param name="CpuThreads">Maximum count of CPU workers per inference.</param>
/// <param name="ContextTokens">Context length passed to Kernel.</param>
/// <param name="MaxOutputTokens">Maximum output tokens for the Hosting provider.</param>
public sealed record DenseModelSource(string ModelId, string DownloadDirectory, string ModelFile,
    string RegistrationFile, long WeightCacheBytes, long RuntimeReserveBytes, long VramBytes,
    int CpuThreads, int ContextTokens, int MaxOutputTokens);

/// <summary>The SDK input produced by an application binding its own configuration schema.</summary>
/// <param name="ModelRoot">Absolute physical root chosen by the operator.</param>
/// <param name="SwapDirectory">Absolute private directory supplied to Kernel paging.</param>
/// <param name="Budget">Tier ceilings for this catalog.</param>
/// <param name="Models">Models to verify and mount before exposing inference.</param>
public sealed record DenseModelConfiguration(string ModelRoot, string SwapDirectory, ModelTierBudget Budget,
    IReadOnlyList<DenseModelSource> Models);
