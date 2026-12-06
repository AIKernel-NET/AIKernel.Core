using AIKernel.Common.Results;
using AIKernel.Core.Memory;

namespace AIKernel.Kernel.Memory;

/// <summary>One operator-authorized device and its limit for resident page allocations.</summary>
public sealed record VirtualMemoryDeviceBudget(string Id, IZeroableVirtualMemoryDevice Device, long Bytes);

/// <summary>Current and peak bytes charged to one device by this pool, excluding driver scratch.</summary>
public sealed record VirtualMemoryDeviceUsage(string Id, long BudgetBytes, long ResidentBytes, long PeakBytes);

/// <summary>Maps pages in one logical VRAM tier to independently budgeted, caller-owned devices.</summary>
/// <remarks>Keep the devices alive until every space and fork using them has closed. Device addresses are context-local.</remarks>
public sealed class VirtualMemoryDevicePool : IZeroableVirtualMemoryDevice, ISharedVirtualMemoryDevice
{
    private sealed class Slot(VirtualMemoryDeviceBudget budget)
    {
        internal readonly VirtualMemoryDeviceBudget Budget = budget;
        internal long Used;
        internal long Peak;
    }

    private readonly Lock gate = new();
    private readonly Slot[] slots;
    private int next;

    /// <summary>Creates a pool over distinct devices in the operator's order. The kernel stripes pages across eligible devices.</summary>
    public VirtualMemoryDevicePool(IReadOnlyList<VirtualMemoryDeviceBudget> budgets)
        : this(budgets, allowSingle: false) { }

    internal VirtualMemoryDevicePool(IReadOnlyList<VirtualMemoryDeviceBudget> budgets, bool allowSingle)
    {
        ArgumentNullException.ThrowIfNull(budgets);
        if (budgets.Count < (allowSingle ? 1 : 2)) throw new ArgumentException("Use a single device directly for a one-device tier.", nameof(budgets));
        var identities = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var devices = new HashSet<IZeroableVirtualMemoryDevice>(ReferenceEqualityComparer.Instance);
        var cudaOrdinals = new HashSet<int>();
        slots = budgets.Select(b =>
        {
            if (b?.Device is null || string.IsNullOrWhiteSpace(b.Id) || b.Bytes <= 0 ||
                !identities.Add(b.Id) || !devices.Add(b.Device))
                throw new ArgumentException("Each device must have a unique identity and a positive budget.", nameof(budgets));
            int? cudaOrdinal = b.Device switch
            {
                CudaVirtualMemoryDevice cuda => cuda.DeviceOrdinal,
                CudaVirtualMemoryDevice.AllocationScope scope => scope.DeviceOrdinal,
                _ => null
            };
            if (cudaOrdinal is int ordinal && !cudaOrdinals.Add(ordinal))
                throw new ArgumentException("A CUDA device may appear only once, including scoped allocations.", nameof(budgets));
            return new Slot(b);
        }).ToArray();
    }

    /// <summary>Opens a normal pageable space. Per-device tails smaller than a whole page are excluded.</summary>
    public VirtualMemorySpace OpenSpace(long blockCount, int blockSize, int ramBlocks, string swapDirectory,
        IVirtualMemorySource? source = null, SwapEncryptionPolicy swapPolicy = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(blockSize);
        long capacity = 0;
        foreach (var slot in slots)
            capacity = Math.Min(int.MaxValue, capacity + Math.Min(int.MaxValue, slot.Budget.Bytes / blockSize));
        if (capacity == 0) throw new ArgumentException("No device can hold one complete page.", nameof(blockSize));
        return new VirtualMemorySpace(blockCount, blockSize, ramBlocks, swapDirectory,
            (int)Math.Min(blockCount, capacity), this, source, swapPolicy);
    }

    /// <summary>Returns an atomic snapshot of placement accounting for all spaces sharing this pool.</summary>
    public IReadOnlyList<VirtualMemoryDeviceUsage> GetUsage()
    {
        lock (gate) return slots.Select(s => new VirtualMemoryDeviceUsage(s.Budget.Id, s.Budget.Bytes, s.Used, s.Peak)).ToArray();
    }

    /// <inheritdoc/>
    public IVirtualMemoryDeviceBlock Upload(ReadOnlySpan<byte> source)
    {
        ArgumentOutOfRangeException.ThrowIfZero(source.Length);
        lock (gate)
        {
            for (var attempt = 0; attempt < slots.Length; attempt++)
            {
                var i = (next + attempt) % slots.Length;
                var slot = slots[i];
                if (source.Length > slot.Budget.Bytes - slot.Used) continue;
                var block = new PooledBlock(this, slot, source.Length);
                IVirtualMemoryDeviceBlock resident;
                try { resident = slot.Budget.Device.Upload(source); }
                catch (OutOfMemoryException) { continue; }
                return Commit(i, block, resident);
            }
        }
        throw new OutOfMemoryException("No permitted device can accommodate this page.");
    }

    /// <inheritdoc/>
    public Result<IVirtualMemoryDeviceBlock> UploadShared(IMemoryRegion region, long offset, int length)
    {
        if (region is null || !region.IsMapped || length <= 0 || offset < 0 || offset > region.Length - length)
            return SharedFailure("Invalid shared memory range.");
        lock (gate)
        {
            for (var attempt = 0; attempt < slots.Length; attempt++)
            {
                var i = (next + attempt) % slots.Length;
                var slot = slots[i];
                if (length > slot.Budget.Bytes - slot.Used || slot.Budget.Device is not ISharedVirtualMemoryDevice dma) continue;
                var block = new PooledBlock(this, slot, length);
                Result<IVirtualMemoryDeviceBlock> result;
                try
                {
                    result = dma is CudaVirtualMemoryDevice cuda
                        ? cuda.UploadShared(region, offset, length, reportCapacityFailure: true)
                        : dma.UploadShared(region, offset, length);
                }
                catch (OutOfMemoryException) { continue; }
                if (!result.IsSuccess && result.Error?.Code == "shared_upload_capacity") continue;
                if (!result.IsSuccess) return result;
                return Result<IVirtualMemoryDeviceBlock>.Success(Commit(i, block, result.Value!));
            }
        }
        return SharedFailure("No DMA-capable device has room for this page.");
    }

    private static Result<IVirtualMemoryDeviceBlock> SharedFailure(string message) =>
        Result<IVirtualMemoryDeviceBlock>.Fail(new ErrorContext(message, "shared_upload_unavailable", false)
            { FailureKind = FailureKind.FailClosed });

    private PooledBlock Commit(int index, PooledBlock block, IVirtualMemoryDeviceBlock resident)
    {
        if (resident is not IZeroableDeviceBlock zeroable)
        {
            resident.Dispose();
            throw new InvalidOperationException("The device did not return a wipeable block.");
        }
        block.Inner = zeroable;
        var slot = slots[index];
        slot.Used += block.Bytes;
        slot.Peak = Math.Max(slot.Peak, slot.Used);
        next = (index + 1) % slots.Length;
        return block;
    }

    /// <inheritdoc/>
    public void ZeroScratch()
    {
        List<Exception>? faults = null;
        lock (gate)
            foreach (var slot in slots)
            {
                try { slot.Budget.Device.ZeroScratch(); }
                catch (Exception e) { (faults ??= []).Add(e); }
            }
        if (faults is not null) throw new AggregateException("Device scratch wipe failed.", faults);
    }

    /// <summary>Returns the operator identity of the device currently owning this borrowed page.</summary>
    public string GetResidentDeviceId(IVirtualMemoryDeviceBlock page)
    {
        lock (gate)
        {
            if (page is not PooledBlock block || !ReferenceEquals(block.Pool, this))
                throw new ArgumentException("Expected a page from this pool.", nameof(page));
            return block.OwnerId;
        }
    }

    /// <summary>Executes a matrix-vector multiply on the CUDA context that owns the borrowed resident page.</summary>
    public void MultiplyRows(IVirtualMemoryDeviceBlock weights, ReadOnlySpan<float> input, Span<float> output)
    {
        lock (gate)
        {
            if (weights is not PooledBlock block || !ReferenceEquals(block.Pool, this) ||
                block.Live is not CudaVirtualMemoryDevice.DeviceBlock native)
                throw new ArgumentException("Expected a resident CUDA page from this pool.", nameof(weights));
            native.Owner.MultiplyRows(native, input, output);
        }
    }

    // Borrowed only while the virtual address space holds its page lease.
    internal void UseCudaPage(IVirtualMemoryDeviceBlock page, Action<CudaVirtualMemoryDevice.DeviceBlock> operation)
    {
        lock (gate)
        {
            if (page is not PooledBlock block || !ReferenceEquals(block.Pool, this) ||
                block.Live is not CudaVirtualMemoryDevice.DeviceBlock cuda)
                throw new ArgumentException("Expected a resident CUDA page from this pool.", nameof(page));
            operation(cuda);
        }
    }

    private sealed class PooledBlock(VirtualMemoryDevicePool pool, Slot owner, int bytes) : IZeroableDeviceBlock
    {
        internal VirtualMemoryDevicePool Pool => pool;
        internal int Bytes => bytes;
        internal string OwnerId
        {
            get
            {
                ObjectDisposedException.ThrowIf(Inner is null, this);
                return owner.Budget.Id;
            }
        }
        internal IZeroableDeviceBlock? Inner;
        internal IZeroableDeviceBlock Live => Inner ?? throw new ObjectDisposedException(nameof(PooledBlock));
        public void Download(Span<byte> destination) { lock (pool.gate) Live.Download(destination); }
        public void Zero() { lock (pool.gate) Live.Zero(); }
        public void Dispose()
        {
            lock (pool.gate)
            {
                if (Inner is null) return;
                Inner.Dispose();
                Inner = null;
                owner.Used -= bytes;
            }
        }
    }
}
