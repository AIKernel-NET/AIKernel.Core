using System.Collections.Immutable;

namespace AIKernel.Hosting;

internal sealed record AdmittedDenseModel(DenseModelSource Source, string Directory, string Checkpoint);

internal static class DenseModelAdmission
{
    private const long MiB = 1L << 20;

    internal static DenseModelConfiguration Normalize(DenseModelConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configuration.Budget);
        ArgumentNullException.ThrowIfNull(configuration.Models);
        var models = configuration.Models.Select(source => source is null ? null! : source with
        {
            CudaPageBudgets = source.CudaPageBudgets?.ToImmutableDictionary()
                ?? throw new InvalidDataException("CUDA page budgets cannot be null.")
        }).ToImmutableArray();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < models.Length; index++)
        {
            var source = models[index] ?? throw new InvalidDataException($"Model declaration at index {index} is null.");
            ArgumentException.ThrowIfNullOrWhiteSpace(source.ModelId);
            if (!ids.Add(source.ModelId)) throw new InvalidDataException($"Duplicate model ID '{source.ModelId}'.");
        }

        if (models.Length != 1)
            throw new InvalidDataException("Exactly one dense model registration is required. The published Kernel RAM limit measures process-wide RSS and cannot be split into model quotas.");

        return configuration with
        {
            ModelRoot = RequireAbsolute(configuration.ModelRoot, nameof(configuration.ModelRoot)),
            SwapDirectory = RequireAbsolute(configuration.SwapDirectory, nameof(configuration.SwapDirectory)),
            Models = models
        };
    }

    internal static (AdmittedDenseModel Model, long StorageBytes) Check(
        DenseModelConfiguration configuration, CancellationToken cancellationToken)
    {
        var budget = configuration.Budget;
        if (budget.SsdBytes <= 0 || budget.RamBytes < 256 * MiB || budget.VramBytes < 0 || budget.NpuBytes < 0)
            throw new InvalidDataException("A model catalog requires positive SSD bytes, at least 256 MiB of RAM, and nonnegative VRAM and NPU budgets.");
        if (budget.NpuBytes != 0)
            throw new InvalidDataException("NPU allocation is unavailable in the current dense runtime. Specify a zero NPU budget.");
        if (budget.VramBytes != 0 && configuration.Models[0].CudaPageBudgets.Count == 0)
            throw new InvalidDataException("VRAM allocation is unavailable in the CPU paging path. Specify a zero catalog VRAM budget.");

        ModelAssetPaths.RequirePhysicalDirectory(configuration.ModelRoot);
        DenseSwapDirectory.Validate(configuration.ModelRoot, configuration.SwapDirectory);
        cancellationToken.ThrowIfCancellationRequested();
        var source = configuration.Models[0];
        ValidateModelBudget(source, budget.RamBytes);
        if (source.Placement is not ("auto" or "cpu" or "pool"))
        {
            if (source.Placement is null || !source.Placement.StartsWith("cuda:", StringComparison.Ordinal) ||
                !int.TryParse(source.Placement.AsSpan(5), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int ordinal)
                || !source.CudaPageBudgets.ContainsKey(ordinal))
                throw new InvalidDataException("Unsupported or unauthorized dense device selection.");
        }
        if (source.Placement == "pool" && source.CudaPageBudgets.Count < 2)
            throw new InvalidDataException("A forced pool requires at least two GPU budgets.");
        if (source.CudaPageBudgets.Count != 0)
        {
            long remaining = source.VramBytes;
            if (source.VramBytes > budget.VramBytes || source.SnapshotRevision is not null)
                throw new InvalidDataException("Paged CUDA requires a GGUF model, authorized GPU budgets and sufficient catalog VRAM.");
            foreach (var entry in source.CudaPageBudgets)
            {
                if (entry.Key < 0 || entry.Value < 4 * MiB)
                    throw new InvalidDataException("Each CUDA ordinal requires at least one 4 MiB page.");
                Charge(ref remaining, entry.Value, "VRAM", source.ModelId);
            }
        }
        var model = Resolve(source, configuration.ModelRoot);

        long ssd = budget.SsdBytes;
        try
        {
            foreach (long bytes in ModelAssetPaths.ReadAssetLengths(model.Directory, configuration.ModelRoot, cancellationToken))
                Charge(ref ssd, bytes, "SSD", model.Source.ModelId);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Model '{model.Source.ModelId}' has unreadable download assets: {error.Message}", error);
        }

        return (model, budget.SsdBytes - ssd);
    }

    private static AdmittedDenseModel Resolve(DenseModelSource source, string root)
    {
        var directory = ModelAssetPaths.ResolveRelative(root, source.DownloadDirectory, "DownloadDirectory");
        var checkpoint = ModelAssetPaths.ResolveRelative(directory, source.ModelFile, "ModelFile");
        var relative = Path.GetRelativePath(directory, checkpoint).Replace(Path.DirectorySeparatorChar, '/');
        if (relative.Contains('/') && relative != "onnx/model.onnx")
            throw new InvalidDataException($"Model '{source.ModelId}' must select a checkpoint at the download directory root or onnx/model.onnx.");

        try
        {
            ModelAssetPaths.RequirePhysicalDirectory(directory);
            var actual = ModelAssetPaths.ResolveAsset(new FileInfo(checkpoint), root);
            using var checkpointStream = File.OpenRead(actual);
            var profile = RequireAbsolute(source.RegistrationFile, nameof(source.RegistrationFile));
            using var profileStream = File.OpenRead(profile);
            return new(source with { RegistrationFile = profile }, directory, checkpoint);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"Model '{source.ModelId}' has an unreadable checkpoint or registration profile: {error.Message} Check both paths. For original SafeTensors, run register_snapshot.py and select its profile.json and weights.gguf.", error);
        }
    }

    private static void ValidateModelBudget(DenseModelSource source, long ram)
    {
        if (source.WeightCacheBytes < MiB || source.RuntimeReserveBytes < 64 * MiB || source.VramBytes < 0)
            throw new InvalidDataException($"Model '{source.ModelId}' requires at least 1 MiB of cache, 64 MiB of runtime reserve, and a nonnegative VRAM allowance.");
        if (source.SnapshotRevision is not null && string.IsNullOrWhiteSpace(source.SnapshotRevision))
            throw new InvalidDataException($"Model '{source.ModelId}' needs an immutable SnapshotRevision for the import profile.");
        if (source.VramBytes != 0 && source.CudaPageBudgets.Count == 0)
            throw new InvalidDataException($"VRAM allocation is unavailable for model '{source.ModelId}' in the CPU paging path. Specify a zero model VRAM allowance.");
        if (source.CpuThreads is < 1 or > 6 || source.ContextTokens is < 64 or > 2048 ||
            source.MaxOutputTokens is < 1 or > 256 || source.MaxOutputTokens >= source.ContextTokens)
            throw new InvalidDataException($"Model '{source.ModelId}' has invalid CPU worker, context, or output limits.");

        Charge(ref ram, source.WeightCacheBytes, "RAM", source.ModelId);
        Charge(ref ram, source.RuntimeReserveBytes, "RAM", source.ModelId);
        Charge(ref ram, 3 * MiB, "RAM", source.ModelId);
    }

    private static void Charge(ref long remaining, long bytes, string tier, string modelId)
    {
        if (bytes > remaining)
            throw new InvalidDataException($"Model '{modelId}' would exceed the {tier} budget.");
        remaining -= bytes;
    }

    private static string RequireAbsolute(string path, string field)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path, field);
        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('/', '\\');
            // Resolve ordinary paths consistently even when the operator uses the long-path prefix.
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
                path = path[4..];
        }
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"{field} must be an absolute path.", field);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
