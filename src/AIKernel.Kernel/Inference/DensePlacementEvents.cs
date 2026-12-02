using System.Diagnostics.Tracing;
using System.Runtime.Intrinsics.X86;

namespace AIKernel.Kernel.Inference;

[EventSource(Name = "AIKernel-DensePlacement")]
internal sealed class DensePlacementEvents : EventSource
{
    internal static readonly DensePlacementEvents Log = new();
    [NonEvent]
    internal static string Capabilities()
    {
        return $"AVX={Avx.IsSupported} AVX2={Avx2.IsSupported} FMA={Fma.IsSupported} " +
            $"AVX512F={Avx512F.IsSupported} BW={Avx512BW.IsSupported} VL={Avx512F.VL.IsSupported}; " +
            string.Join(",", CpuInt8Acceleration.AvailableBackends);
    }

    [Event(1)] public void Selected(string backend, string requested, string capabilities, string reason, int ordinal)
        => WriteEvent(1, backend, requested, capabilities, reason, ordinal);
    [Event(2)] public void Device(string api, int ordinal, string outcome) => WriteEvent(2, api, ordinal, outcome);
}

internal sealed class DenseKernelOptions : ParallelOptions
{
    private string? fallback;
    internal bool AllowDemotion { get; set; }
    internal string? Fallback => Volatile.Read(ref fallback);

    internal string Demote(string lower)
    {
        if (Interlocked.CompareExchange(ref fallback, lower, null) is string previous) return previous;
        DensePlacementEvents.Log.Device("AMX worker permission", -1, lower);
        return lower;
    }
}
