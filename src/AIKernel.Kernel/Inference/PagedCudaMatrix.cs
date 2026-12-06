using AIKernel.Kernel.Memory;

namespace AIKernel.Kernel.Inference;

/// <summary>Dispatches each encoded row range on the context that owns its current VM page.</summary>
internal sealed unsafe class PagedCudaMatrix : IMatrixOffload
{
    private readonly List<CudaVirtualMemoryDevice> devices = [];
    internal VirtualMemoryDevicePool Pool { get; }
    internal TensorPageStore Pages { get; }
    public long WeightBytes => Pool.GetUsage().Sum(slot => slot.ResidentBytes);
    internal int? SingleOrdinal => devices.Count == 1 ? devices[0].DeviceOrdinal : null;
    public string? PciBusId => devices.Count == 1 ? devices[0].GetPciBusId() : null;

    internal PagedCudaMatrix(GgufWeights file, IEnumerable<ModelTensor> tensors, GgufMemoryOptions memory,
        IReadOnlyDictionary<int, long> limits)
    {
        try
        {
            var budgets = new List<VirtualMemoryDeviceBudget>();
            foreach (var entry in limits.OrderBy(entry => entry.Key))
            {
                var device = new CudaVirtualMemoryDevice(entry.Key);
                devices.Add(device);
                budgets.Add(new(device.GetPciBusId() ?? throw new InvalidOperationException("No CUDA PCI identity."),
                    device, entry.Value));
            }
            Pool = new(budgets, allowSingle: true);
            Pages = new TensorPageStore(file.BackingHandle, tensors, GgufDenseWeights.PageBudget(memory),
                devicePool: Pool).Configure(memory);
        }
        catch { Dispose(); throw; }
    }

    public void Multiply(GgufWeights.Tensor tensor, float[] input, float[] output, CancellationToken token,
        InferenceProfiler? profile = null, PreparedQ8Activation? prepared = null) =>
        MultiplyView(GgufDenseWeights.Describe(tensor), input, output, token);

    internal void MultiplyView(ModelTensor tensor, float[] input, float[] output, CancellationToken token)
    {
        if (input.Length < tensor.Columns || output.Length < tensor.Rows || tensor.Encoding is not ("F32" or "Q1_0"))
            throw new ArgumentException("Invalid paged CUDA matrix shape or encoding.");
        Pages.VisitDeviceRows(tensor, token, (page, offset, first, rows) => Pool.UseCudaPage(page, block =>
        {
            if (offset < 0 || (long)offset + (long)rows * tensor.RowBytes > block.Length)
                throw new InvalidDataException("Projection exceeds its resident page.");
            lock (block.Owner.Gate)
            {
                ObjectDisposedException.ThrowIf(block.Address == 0, block);
                fixed (float* x = input, y = output)
                {
                    ulong address = block.Address + (uint)offset;
                    uint n = (uint)rows, k = (uint)tensor.Columns;
                    int result = tensor.UsesBinaryWeights
                        ? NativeCompute.GemvQ1(block.Owner.Context, address, x, y + first, n, k)
                        : NativeCompute.Gemv(block.Owner.Context, address, x, y + first, n, k);
                    NativeCompute.Check(result, "paged CUDA projection");
                }
            }
        }));
        token.ThrowIfCancellationRequested();
    }

    public void ZeroScratch() => Pool.ZeroScratch();

    // The owning weights release Pages before closing the CUDA contexts.
    public void Dispose()
    {
        foreach (var device in devices) device.Dispose();
    }
}
