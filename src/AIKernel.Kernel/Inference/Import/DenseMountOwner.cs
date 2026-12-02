using AIKernel.Vfs.Models;

namespace AIKernel.Kernel.Inference;

/// <summary>Controls the host registration. Sessions opened through it own their execution handles.</summary>
internal interface IDenseRegistrationLease
{
    internal static IDenseRegistrationLease Create(string? path, string? profile, int threads, int context, GgufMemoryOptions? memory)
        => new DenseMountOwner(path, profile, threads, context, memory);
    bool Initialized { get; }
    Task<bool> IsAvailableAsync();
    void SetActive(bool active);
    DenseModelSession Open(CancellationToken token);
    Task<CpuGeneration> GenerateAsync(DenseModelSession session, string provider, string system, string prompt,
        int limit, CancellationToken token) => session.GenerateForProviderAsync(provider, system, prompt, limit, token);
}

internal sealed class DenseMountOwner(string? path, string? profile, int threads, int context, GgufMemoryOptions? memory)
    : IDenseRegistrationLease
{
    private readonly object gate = new();
    private ModelMountTable.Lease? registered;
    private bool stopped;
    private volatile bool _initialized;
    public bool Initialized => _initialized;
    public Task<bool> IsAvailableAsync() => Task.FromResult(_initialized);

    public void SetActive(bool active)
    {
        lock (gate)
        {
            if (active) Activate();
            else Release();
        }
    }

    private void Activate()
    {
        if (_initialized) return;
        registered = string.IsNullOrWhiteSpace(path) ? null : Register(path, CancellationToken.None);
        stopped = false;
        _initialized = true;
    }

    private void Release()
    {
        stopped = true;
        _initialized = false;
        registered?.Dispose();
        registered = null;
    }

    private ModelMountTable.Lease Register(string location, CancellationToken token)
    {
        var lease = MountedDense.Register(location, token);
        try
        {
            CheckProfile(lease);
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    private void CheckProfile(ModelMountTable.Lease lease)
    {
        if (profile is null) return;
        var doc = (MountedDocument)lease.Descriptor;
        var pin = DenseProfilePin.Read(profile, doc.ModelId);
        MountedDense.CheckPin(pin._document, doc);
    }

    private ModelMountTable.Lease Borrow(CancellationToken token)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(stopped, this);
            return registered?.Retain() ?? Register(path!, token);
        }
    }

    public DenseModelSession Open(CancellationToken token)
    {
        using var lease = Borrow(token);
        var session = MountedDense.Open(lease, threads, context, memory);
        if (!token.IsCancellationRequested) return session;
        session.Dispose();
        throw new OperationCanceledException(token);
    }
}

internal static class DenseProfilePin
{
    internal static DenseModelRegistration Read(string path, string modelId) =>
        ReadFile(path, modelId);

    internal static DenseModelRegistration ReadFile(string path, string modelId, string sizeError = "Registration exceeds 64 KiB.") =>
        Read(File.OpenRead(path), modelId, sizeError);

    internal static DenseModelRegistration Read(Stream source, string modelId, string sizeError)
    {
        using var reader = new StreamReader(source);
        if (reader.BaseStream.Length > 64 * 1024) throw new InvalidDataException(sizeError);
        return DenseModelRegistration.Parse(reader.ReadToEnd(), modelId);
    }
}
