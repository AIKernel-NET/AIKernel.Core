using System.Diagnostics;
using AIKernel.Kernel.Memory;

namespace AIKernel.Kernel.Inference;

internal static class DenseDeviceSelection
{
    // Each tensor is split on row boundaries and each resident slot consumes a full page.
    internal static long ResidentPageBytes(IEnumerable<ModelTensor> tensors)
    {
        long pages = 0;
        foreach (var tensor in tensors.DistinctBy(t => t.Backing))
        {
            int rows = TensorPageStore.PageBytes / tensor.RowBytes;
            if (rows == 0) throw new NotSupportedException("A tensor row exceeds one CUDA weight page.");
            pages = checked(pages + (tensor.Rows + (long)rows - 1) / rows);
        }
        return checked(pages * TensorPageStore.PageBytes);
    }

    internal static IReadOnlyDictionary<int, long> Select(long required, IReadOnlyDictionary<int, long> budgets,
        Func<int, long> measure)
    {
        var fit = budgets.Where(pair => pair.Value >= required).OrderBy(pair => pair.Key).ToArray();
        if (fit.Length == 0) return budgets;
        var best = fit.Length == 1 ? fit[0] : fit.MinBy(pair => measure(pair.Key));
        return new Dictionary<int, long> { [best.Key] = best.Value };
    }

    internal static long MeasureCuda(int ordinal)
    {
        using var device = new CudaVirtualMemoryDevice(ordinal);
        const int side = 512;
        using var weights = device.Upload(new byte[side * side * sizeof(float)]);
        var input = new float[side];
        var output = new float[side];
        return MedianTicks(() => device.MultiplyRows(weights, input, output));
    }

    internal static long MedianTicks(Action projection)
    {
        projection();
        var samples = new long[3];
        for (int i = 0; i < samples.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            projection();
            samples[i] = Stopwatch.GetTimestamp() - start;
        }
        Array.Sort(samples);
        return samples[1];
    }
}
