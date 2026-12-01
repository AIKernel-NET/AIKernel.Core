using System.Collections.Immutable;
using System.Text;
using AIKernel.Kernel.Inference;

namespace AIKernel.Hosting;

/// <summary>Owns the verified sessions opened from one configured model catalog.</summary>
public sealed class DenseModelCatalog : IDisposable
{
    private readonly ImmutableDictionary<string, DenseModelSession> _sessions;
    private int _disposed;

    private DenseModelCatalog(DenseModelConfiguration configuration, long storageBytes,
        ImmutableDictionary<string, DenseModelSession> sessions)
    {
        ModelRoot = configuration.ModelRoot;
        Budget = configuration.Budget;
        RegisteredStorageBytes = storageBytes;
        _sessions = sessions;
    }

    /// <summary>Gets the absolute physical root used at admission.</summary>
    public string ModelRoot { get; }

    /// <summary>Gets the configured tier ceilings.</summary>
    public ModelTierBudget Budget { get; }

    /// <summary>Gets the admitted download data size in bytes.</summary>
    public long RegisteredStorageBytes { get; }

    /// <summary>Validates all declarations and opens them through the Kernel registration path.</summary>
    /// <remarks>Failure disposes all sessions opened during admission. The caller owns the returned catalog.</remarks>
    public static DenseModelCatalog Open(DenseModelConfiguration configuration, CancellationToken cancellationToken = default)
    {
        configuration = DenseModelAdmission.Normalize(configuration);
        var admission = DenseModelAdmission.Check(configuration, cancellationToken);
        Directory.CreateDirectory(configuration.SwapDirectory);

        var sessions = ImmutableDictionary.CreateBuilder<string, DenseModelSession>(StringComparer.Ordinal);
        try
        {
            foreach (var model in admission.Models)
            {
                cancellationToken.ThrowIfCancellationRequested();
                sessions.Add(model.Source.ModelId, OpenSession(model, configuration));
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new DenseModelCatalog(configuration, admission.StorageBytes, sessions.ToImmutable());
        }
        catch
        {
            foreach (var session in sessions.Values)
                session.Dispose();
            throw;
        }
    }

    /// <summary>Gets a verified session by exact model ID. Its lifetime is owned by this catalog.</summary>
    public DenseModelSession GetSession(string modelId)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _sessions.TryGetValue(modelId, out var session)
            ? session
            : throw new KeyNotFoundException($"Model '{modelId}' has no configured registration.");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            foreach (var session in _sessions.Values)
                session.Dispose();
        }
    }

    private static DenseModelSession OpenSession(AdmittedDenseModel model, DenseModelConfiguration configuration)
    {
        var source = model.Source;
        try
        {
            using var profile = File.OpenRead(source.RegistrationFile);
            if (profile.Length > 1L << 20)
                throw new InvalidDataException("Registration profile exceeds 1 MiB.");

            using var reader = new StreamReader(profile, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var registration = DenseModelRegistration.Parse(reader.ReadToEnd(), source.ModelId);
            var memory = new GgufMemoryOptions
            {
                MaximumResidentBytes = configuration.Budget.RamBytes,
                WeightCacheBytes = source.WeightCacheBytes,
                RuntimeReserveBytes = source.RuntimeReserveBytes,
                SwapDirectory = configuration.SwapDirectory
            };
            return registration.OpenSession(model.Checkpoint, source.CpuThreads, source.ContextTokens, memory, source.VramBytes);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            System.Text.Json.JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            throw new InvalidDataException($"Model '{source.ModelId}' failed Kernel registration: {error.Message}", error);
        }
    }
}
