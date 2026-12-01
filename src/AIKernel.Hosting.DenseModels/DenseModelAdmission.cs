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
        return configuration with
        {
            ModelRoot = RequireAbsolute(configuration.ModelRoot, nameof(configuration.ModelRoot)),
            SwapDirectory = RequireAbsolute(configuration.SwapDirectory, nameof(configuration.SwapDirectory)),
            Models = configuration.Models.ToImmutableArray()
        };
    }

    internal static (ImmutableArray<AdmittedDenseModel> Models, long StorageBytes) Check(
        DenseModelConfiguration configuration, CancellationToken cancellationToken)
    {
        var budget = configuration.Budget;
        if (budget.SsdBytes <= 0 || budget.RamBytes < 256 * MiB || budget.VramBytes < 0 || budget.NpuBytes < 0)
            throw new InvalidDataException("A model catalog requires positive SSD bytes, at least 256 MiB of RAM, and nonnegative VRAM and NPU budgets.");
        if (budget.NpuBytes != 0)
            throw new InvalidDataException("NPU allocation is unavailable in the current dense runtime. Specify a zero NPU budget.");
        if (configuration.Models.Count == 0)
            throw new InvalidDataException("At least one dense model registration is required.");

        ModelAssetPaths.RequirePhysicalDirectory(configuration.ModelRoot);
        var models = ImmutableArray.CreateBuilder<AdmittedDenseModel>(configuration.Models.Count);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long ram = budget.RamBytes;
        long vram = budget.VramBytes;

        foreach (var source in configuration.Models)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(source);
            ArgumentException.ThrowIfNullOrWhiteSpace(source.ModelId);
            if (!ids.Add(source.ModelId))
                throw new InvalidDataException($"Duplicate model ID '{source.ModelId}'.");

            ValidateModelBudget(source, ref ram, ref vram);
            models.Add(Resolve(source, configuration.ModelRoot, models));
        }

        long ssd = budget.SsdBytes;
        foreach (var model in models)
        {
            try
            {
                foreach (long bytes in ModelAssetPaths.ReadAssetLengths(model.Directory, configuration.ModelRoot, cancellationToken))
                    Charge(ref ssd, bytes, "SSD", model.Source.ModelId);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"Model '{model.Source.ModelId}' has unreadable download assets: {error.Message}", error);
            }
        }

        return (models.MoveToImmutable(), budget.SsdBytes - ssd);
    }

    private static AdmittedDenseModel Resolve(DenseModelSource source, string root,
        ImmutableArray<AdmittedDenseModel>.Builder existing)
    {
        var directory = ModelAssetPaths.ResolveRelative(root, source.DownloadDirectory, "DownloadDirectory");
        if (existing.Any(model => ModelAssetPaths.Contains(model.Directory, directory) || ModelAssetPaths.Contains(directory, model.Directory)))
            throw new InvalidDataException($"Model '{source.ModelId}' has a duplicate or overlapping download directory.");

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
            throw new InvalidDataException($"Model '{source.ModelId}' has an unreadable checkpoint or registration profile: {error.Message}", error);
        }
    }

    private static void ValidateModelBudget(DenseModelSource source, ref long ram, ref long vram)
    {
        if (source.WeightCacheBytes < MiB || source.RuntimeReserveBytes < 64 * MiB || source.VramBytes < 0)
            throw new InvalidDataException($"Model '{source.ModelId}' requires at least 1 MiB of cache, 64 MiB of runtime reserve, and a nonnegative VRAM allowance.");
        if (source.CpuThreads is < 1 or > 6 || source.ContextTokens is < 64 or > 2048 ||
            source.MaxOutputTokens is < 1 or > 256 || source.MaxOutputTokens >= source.ContextTokens)
            throw new InvalidDataException($"Model '{source.ModelId}' has invalid CPU worker, context, or output limits.");

        Charge(ref ram, source.WeightCacheBytes, "RAM", source.ModelId);
        Charge(ref ram, source.RuntimeReserveBytes, "RAM", source.ModelId);
        Charge(ref ram, 3 * MiB, "RAM", source.ModelId);
        Charge(ref vram, source.VramBytes, "VRAM", source.ModelId);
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
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException($"{field} must be an absolute path.", field);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
