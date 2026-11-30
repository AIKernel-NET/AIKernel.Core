using AIKernel.Kernel.Memory;

namespace AIKernel.Kernel.Inference;

internal static class DenseDispatch
{
    internal static DenseModelSession Open(DenseCheckpoint checkpoint, int threads, int context,
        GgufMemoryOptions? memory, long budget)
    {
        if (checkpoint.Registration?._document.ReaderId != "gguf")
            return new(checkpoint, threads, context, null, 0, instructionSet: "auto", memory: memory);

        string requested = QuantizedCpuMatrix.Requested(null);
        string reason = HostReason(new FileInfo(checkpoint.Path).Length, budget, memory is not null, requested);
        return Place(reason, requested, (ordinal, vulkan) => new DenseModelSession(
            checkpoint, threads, context, ordinal, budget, vulkan: vulkan, instructionSet: requested, memory: memory));
    }

    internal static string HostReason(long size, long budget, bool paged, string request)
    {
        if (paged) return "host-paged weights";
        if (request != "auto") return "requested CPU kernel";
        if (budget == 0) return "device budget zero";
        if (size > Math.Min(budget, int.MaxValue)) return "weights exceed device budget";
        return string.Empty;
    }

    private static DenseModelSession Place(string reason, string requested, Func<int?,bool,DenseModelSession> open)
    {
        if (reason.Length == 0)
        {
            foreach (var device in DenseDevices.Available())
            {
                try { return Report(open(device.Ordinal, device.Vulkan), requested, "accelerator admitted", device.Ordinal); }
                catch (Exception error) when (DenseDevices.IsAdmissionFailure(error))
                {
                    DensePlacementEvents.Log.Device(device.Vulkan ? "Vulkan" : "CUDA", device.Ordinal, error.GetType().Name);
                }
            }
            reason = "no eligible accelerator admitted";
        }
        return Report(open(null, false), requested, reason, -1);
    }

    private static DenseModelSession Report(DenseModelSession session, string requested, string reason, int ordinal)
    {
        if (DensePlacementEvents.Log.IsEnabled())
            DensePlacementEvents.Log.Selected(session.ExecutionBackend, requested, DensePlacementEvents.Capabilities(), reason, ordinal);
        return session;
    }
}

internal static class DenseDevices
{
    private const string Admission = "AIKernel.Dense.AcceleratorAdmission";
    internal static bool IsAdmissionFailure(Exception ex) => ex.Data.Contains(Admission);

    internal static IEnumerable<(int Ordinal,bool Vulkan)> Available()
    {
        for (int i = 0, count = CudaCount(); i < count; i++) yield return (i, false);
        foreach (var info in VulkanDevices())
            if (info.Integrated) yield return (info.Ordinal, true);
    }

    private static int CudaCount()
    {
        try
        {
            var count = CudaVirtualMemoryDevice.GetDeviceCount();
            return count.IsSuccess ? count.Value : 0;
        }
        catch (BadImageFormatException) { return 0; }
    }

    internal static IReadOnlyList<VulkanComputeDeviceInfo> VulkanDevices()
    {
        try { return VulkanQuantizedMatrix.Enumerate(); }
        catch (Exception error) when (Unavailable(error))
        {
            DensePlacementEvents.Log.Device("Vulkan discovery", -1, error.GetType().Name);
            return [];
        }
    }

    internal static IMatrixOffload Open(GgufWeights file, int ordinal, long bytes, bool vulkan, CudaQ8Kernel? kernel)
    {
        try { return vulkan ? new VulkanQuantizedMatrix(file, ordinal, bytes) : new CudaQuantizedMatrix(file, ordinal, bytes, kernel); }
        catch (Exception error) when (Unavailable(error))
        {
            // Mark only device initialization. Invalid checkpoints and subsequent inference failures must propagate.
            error.Data[Admission] = true;
            throw;
        }
    }

    private static bool Unavailable(Exception error) => error is DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or NotSupportedException or OutOfMemoryException or InvalidOperationException
        or FileNotFoundException;
}
