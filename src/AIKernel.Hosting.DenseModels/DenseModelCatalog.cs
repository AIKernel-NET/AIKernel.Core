using System.Text;
using AIKernel.Kernel.Inference;

namespace AIKernel.Hosting;

/// <summary>Owns the verified session for one configured dense model.</summary>
public sealed class DenseModelCatalog : IDisposable
{
    private readonly string _modelId;
    private readonly IModelSession _session;
    private readonly string _swapDirectory;
    private int _disposed;

    private DenseModelCatalog(DenseModelConfiguration configuration, long storageBytes, string modelId,
        IModelSession session, string swapDirectory)
    {
        ModelRoot = configuration.ModelRoot;
        Budget = configuration.Budget;
        RegisteredStorageBytes = storageBytes;
        _modelId = modelId;
        _session = session;
        _swapDirectory = swapDirectory;
    }

    /// <summary>Gets the absolute physical root used at admission.</summary>
    public string ModelRoot { get; }

    /// <summary>Gets the configured tier ceilings.</summary>
    public ModelTierBudget Budget { get; }

    /// <summary>Gets the admitted download data size in bytes.</summary>
    public long RegisteredStorageBytes { get; }

    /// <summary>Validates all declarations and opens them through the Kernel registration path.</summary>
    /// <remarks>The caller owns the returned catalog. Its empty private swap directory is removed on failure or disposal.</remarks>
    public static DenseModelCatalog Open(DenseModelConfiguration configuration, CancellationToken cancellationToken = default)
        => Open(configuration, (model, memory) => OpenVerifiedSession(model, memory, null, cancellationToken), cancellationToken);

    /// <summary>Opens a configured model with additional operator-supplied paged graph registrations.</summary>
    public static DenseModelCatalog Open(DenseModelConfiguration configuration,
        IReadOnlyDictionary<string, IModelRegistration<IModelSession>> architectures, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(architectures);
        return Open(configuration, (model, memory) => OpenVerifiedSession(model, memory, architectures, cancellationToken), cancellationToken);
    }

    internal static DenseModelCatalog Open(DenseModelConfiguration configuration,
        Func<AdmittedDenseModel, GgufMemoryOptions, IModelSession> openSession, CancellationToken cancellationToken)
    {
        configuration = DenseModelAdmission.Normalize(configuration);
        var (model, storageBytes) = DenseModelAdmission.Check(configuration, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        var swapDirectory = DenseSwapDirectory.Create(configuration.ModelRoot, configuration.SwapDirectory);
        IModelSession? session = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var memory = new GgufMemoryOptions
            {
                MaximumResidentBytes = configuration.Budget.RamBytes,
                WeightCacheBytes = model.Source.WeightCacheBytes,
                RuntimeReserveBytes = model.Source.RuntimeReserveBytes,
                SwapDirectory = swapDirectory
            };
            session = openSession(model, memory);
            cancellationToken.ThrowIfCancellationRequested();
            return new DenseModelCatalog(configuration, storageBytes, model.Source.ModelId, session, swapDirectory);
        }
        catch
        {
            try { session?.Dispose(); }
            finally { DenseSwapDirectory.RemoveIfEmpty(swapDirectory); }
            throw;
        }
    }

    /// <summary>Gets a verified session by exact model ID. Its lifetime is owned by this catalog.</summary>
    public DenseModelSession GetSession(string modelId) => SafeTensorProfile.DenseSession(GetModelSession(modelId)) ??
        throw new NotSupportedException("This architecture uses a specialized session. Call GetModelSession(modelId).");

    /// <summary>Gets a verified generation session for any configured graph.</summary>
    public IModelSession GetModelSession(string modelId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return string.Equals(modelId, _modelId, StringComparison.Ordinal)
            ? _session
            : throw new KeyNotFoundException($"Model '{modelId}' has no configured registration.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { _session.Dispose(); }
            finally { DenseSwapDirectory.RemoveIfEmpty(_swapDirectory); }
        }
    }

    private static IModelSession OpenVerifiedSession(AdmittedDenseModel model, GgufMemoryOptions memory,
        IReadOnlyDictionary<string, IModelRegistration<IModelSession>>? architectures, CancellationToken cancellationToken)
    {
        var source = model.Source;
        try
        {
            if (source.SnapshotRevision is not null)
            {
                string adjacent = Path.Combine(Path.GetDirectoryName(source.RegistrationFile)!, "weights.gguf");
                if (!string.Equals(adjacent, model.Checkpoint, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("Select the imported weights.gguf beside profile.json so the admitted SSD budget covers the opened weights.");
                return SafeTensorProfile.Open(source.RegistrationFile, source.ModelId, source.SnapshotRevision, memory,
                    source.CpuThreads, source.ContextTokens, architectures, cancellationToken);
            }
            using var profile = File.OpenRead(source.RegistrationFile);
            if (profile.Length > 1L << 20)
                throw new InvalidDataException("Registration profile exceeds 1 MiB.");

            using var reader = new StreamReader(profile, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var registration = DenseModelRegistration.Parse(reader.ReadToEnd(), source.ModelId);
            if (source.CudaPageBudgets.Count > 0 && source.Placement != "cpu")
            {
                if (source.Placement == "pool") return registration.OpenCudaPagedSession(model.Checkpoint,
                    source.CpuThreads, source.ContextTokens, memory, source.CudaPageBudgets);
                var allowed = source.CudaPageBudgets;
                if (source.Placement.StartsWith("cuda:", StringComparison.Ordinal))
                {
                    int ordinal = int.Parse(source.Placement.AsSpan(5), System.Globalization.CultureInfo.InvariantCulture);
                    allowed = new Dictionary<int, long> { [ordinal] = allowed[ordinal] };
                }
                return registration.OpenCudaAutoSession(model.Checkpoint, source.CpuThreads, source.ContextTokens, memory, allowed);
            }
            return registration.OpenSession(model.Checkpoint, source.CpuThreads, source.ContextTokens, memory, deviceBudgetBytes: 0);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException($"Model '{source.ModelId}' failed Kernel registration: {error.Message}", error);
        }
    }
}
