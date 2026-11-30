namespace AIKernel.Kernel.Inference;

internal static class PlacementBudget
{
    internal static long Resolve(long? explicitBytes)
    {
        long bytes = explicitBytes ?? ReadHostBudget();
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        return bytes;
    }

    private static long ReadHostBudget() => DenseDeviceBudget.Read(0);
}
