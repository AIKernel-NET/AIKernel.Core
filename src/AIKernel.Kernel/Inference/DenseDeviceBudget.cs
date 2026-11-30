using System.Globalization;

namespace AIKernel.Kernel.Inference;

internal static class DenseDeviceBudget
{
    internal static long Resolve(string reader, long? specified)
    {
        if (reader == "gguf") return PlacementBudget.Resolve(specified ?? Read(int.MaxValue));
        _ = PlacementBudget.Resolve(specified);
        return 0;
    }

    internal static long Read(long defaultBytes)
    {
        string? raw = Environment.GetEnvironmentVariable("AIKERNEL_DEVICE_BUDGET_BYTES");
        if (raw is null) return defaultBytes;
        return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
            ? bytes : throw new InvalidDataException("AIKERNEL_DEVICE_BUDGET_BYTES must be a nonnegative integer.");
    }
}
